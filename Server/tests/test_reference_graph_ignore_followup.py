"""Integration regressions for previously captured evidence and final delivery races."""

import json

import pytest

from services.reference_graph.analysis import Analysis
from services.reference_graph.queries import GraphQueries
from services.reference_graph.reconcile import Reconciler
from services.reference_graph.runtime import RuntimeObservations
from services.reference_graph.service import ReferenceGraphService
from services.reference_graph.store import Edge, GraphStore, RevisionConflict
from services.reference_graph.workspace import GraphWorkspace
from tests.test_reference_graph_reconcile import allowed, setup


@pytest.mark.asyncio
async def test_canonical_manual_endpoints_survive_exclusion_and_reopen(setup):
    from tests.test_reference_graph_queries import snapshot

    store, w, ed, engine = setup
    ed.ignore_files[".gitignore"] = b"Assets/Private/\n"
    owner = ed.add(0xADD, "Assets/Owner.asset")
    target = ed.add(0xABC, "Assets/Private/Item.asset")
    assert await engine.reconcile()
    upper = lambda value: "asset:" + value[6:].upper()
    q = w.queries()

    def declare(version):
        store.put_declaration(
            "proof",
            upper(owner),
            Edge(upper(target), "declared", evidence=str(version)),
            expected_version=version,
        )
        return snapshot(q, str(version))

    first = declare(0)
    current = declare(1)
    reopened = GraphWorkspace(GraphStore(store.path, store.scope))
    for mode in ("logical", "evidence"):
        assert not reopened.queries().diff(first, current, comparison=mode)["changes"]
    assert not reopened.store.query(owner)["edges"]
    assert not reopened.store.query(upper(target), direction="incoming")["edges"]
    assert reopened.diagnostics(upper(target))["excluded"]
    # Recreate the previous on-disk representation and upgrade before reading.
    with reopened.store._connect(write=True) as db:
        db.execute("DROP TABLE graph_manual_identity")
        db.execute(
            "UPDATE declarations SET owner=?,payload=json_set(payload,'$.target',?) WHERE id='proof'",
            (upper(owner), upper(target)),
        )
        db.execute(
            "UPDATE edges SET owner=?,target=?,payload=json_set(payload,'$.target',?) WHERE id='declared:proof'",
            (upper(owner), upper(target), upper(target)),
        )
    reopened = GraphWorkspace(GraphStore(store.path, store.scope))
    with pytest.raises(RevisionConflict):
        reopened.queries().diff(first, current, comparison="logical")
    assert not reopened.store.query(upper(owner))["edges"]
    ed.assets[target[6:]]["path"] = "Assets/Item.asset"
    ed.event("Assets/Private/Item.asset", deleted=True)
    ed.event("Assets/Item.asset")
    assert await engine.reconcile()
    assert reopened.store.query(upper(owner))["edges"][0]["target"] == target
    assert reopened.store.query(upper(target), direction="incoming")["edges"][0]["owner"] == owner
    reopened.store.put_declaration("opaque", "Opaque", Edge("Case", "declared"), expected_version=0)
    assert reopened.store.query("Opaque")["edges"][0]["target"] == "Case"
    assert not reopened.store.query("opaque")["edges"]


@pytest.mark.asyncio
async def test_identical_ignore_restoration_advances_revision_only_when_reopening_admission(setup):
    store, workspace, editor, engine = setup
    assert await engine.reconcile()
    initial = workspace.delivery_fence()
    workspace.block_admission()
    blocked = workspace.delivery_fence()
    assert blocked[0] > initial[0] and blocked[2] == 0
    assert workspace.acquire("restore")
    try:
        assert not workspace.set_ignore_rules("restore", [], workspace.ignore_status())
        restored = workspace.delivery_fence()
        assert restored[0] > blocked[0]
        assert restored[1:] == initial[1:]
        assert not workspace.set_ignore_rules("restore", [], workspace.ignore_status())
        assert workspace.delivery_fence() == restored
    finally:
        workspace.release("restore")


@pytest.mark.asyncio
@pytest.mark.parametrize("continuation", [False, True])
async def test_snapshot_refuses_unready_admission_without_writing_history(setup, continuation):
    store, workspace, editor, engine = setup
    assert await engine.reconcile()
    for number in range(2):
        store.put_declaration(str(number), "owner", Edge(str(number), "manual"), expected_version=0)
    queries = workspace.queries()
    cursor = queries.snapshot(limit=1)["next_cursor"] if continuation else None
    workspace.block_admission()
    with store._connect() as connection:
        before = connection.execute("SELECT count(*) FROM graph_snapshots").fetchone()[0]
    # Ordinary queries still hide inadmissible evidence; captures must refuse it.
    assert store.query("owner")["edges"] == []
    with pytest.raises(RevisionConflict):
        queries.snapshot(limit=1, cursor=cursor)
    with store._connect() as connection:
        assert connection.execute("SELECT count(*) FROM graph_snapshots").fetchone()[0] == before


@pytest.mark.asyncio
async def test_identical_ignore_restore_during_service_snapshot_preserves_disk_history(
    tmp_path, monkeypatch
):
    from core.config import config
    from services.reference_graph import snapshot_storage
    from tests.test_reference_graph_service import Context, Sender

    monkeypatch.setattr(config, "http_remote_hosted", False)
    sender = Sender()
    ignore_revision = 0

    async def native(instance, values):
        response = await sender(instance, values)
        response["ignore_revision"] = ignore_revision
        return response

    service = ReferenceGraphService(tmp_path, send=native)
    monkeypatch.setattr(service, "start", lambda *args, **kwargs: None)
    ctx = Context(service)
    try:
        entry, _ = await service.resolve(ctx, "status")
        assert await entry.engine.reconcile()
        workspace, store = entry.workspace, entry.workspace.store
        empty = (await service.execute(ctx, "snapshot", {"name": "empty"}))["data"]["snapshot"][
            "id"
        ]
        for number in range(3):
            store.put_declaration(
                str(number), "owner", Edge(str(number), "manual"), expected_version=0
            )
        snapshot = GraphQueries.snapshot
        raced = []

        def capture_while_blocked(queries, **options):
            nonlocal ignore_revision
            # This boundary follows the real service readiness check and precedes
            # the real SQLite capture; restoration precedes final delivery guards.
            workspace.block_admission()
            try:
                result = snapshot(queries, **options)
                raced.append(result)
                return result
            finally:
                ignore_revision += 1
                assert workspace.acquire("restore")
                try:
                    assert not workspace.set_ignore_rules(
                        "restore",
                        [],
                        {
                            "epoch": "epoch",
                            "ignore_revision": ignore_revision,
                            "snapshot": "ignore",
                        },
                    )
                finally:
                    workspace.release("restore")

        with monkeypatch.context() as race_patch:
            race_patch.setattr(GraphQueries, "snapshot", capture_while_blocked)
            try:
                accepted = (await service.execute(ctx, "snapshot", {"name": "raced"}))["data"]
            except RevisionConflict:
                accepted = None

        current = (await service.execute(ctx, "snapshot", {"name": "current"}))["data"]
        with store._connect() as connection:
            backing = snapshot_storage.backing(connection, current["snapshot"]["id"])
            persisted = [
                json.loads(row[0])
                for row in connection.execute(
                    "SELECT payload FROM graph_snapshot_edges WHERE snapshot=? ORDER BY id",
                    (backing,),
                )
            ]
            assert connection.execute("PRAGMA journal_mode").fetchone()[0] == "wal"
        assert len(current["edges"]) == current["snapshot"]["captured"] == 3
        assert persisted == current["edges"], (
            "Returned edges must equal the durable snapshot backing"
        )
        assert accepted is None or accepted["edges"] == current["edges"]
        if accepted is None and raced:
            with store._connect() as connection:
                assert connection.execute(
                    "SELECT abandoned FROM graph_queries WHERE id=?", (raced[0]["query_id"],)
                ).fetchone()[0]
        first = (await service.execute(ctx, "snapshot", {"name": "paged", "limit": 1}))["data"]
    finally:
        await service.aclose()

    # Reopen the on-disk service and continue both capture and historical diff.
    reopened = ReferenceGraphService(tmp_path, send=native)
    monkeypatch.setattr(reopened, "start", lambda *args, **kwargs: None)
    ctx = Context(reopened)
    try:
        page, edges = first, list(first["edges"])
        for _ in range(2):
            assert page["next_cursor"]
            page = (
                await reopened.execute(
                    ctx, "snapshot", {"name": "paged", "limit": 1, "cursor": page["next_cursor"]}
                )
            )["data"]
            edges.extend(page["edges"])
        assert page["next_cursor"] is None
        assert page["snapshot"]["captured"] == len(edges) == 3
        assert edges == current["edges"]
        cursor, changes = None, []
        for number in range(3):
            delta = (
                await reopened.execute(
                    ctx,
                    "diff",
                    {
                        "before": empty,
                        "after": page["snapshot"]["id"],
                        "limit": 1,
                        "cursor": cursor,
                    },
                )
            )["data"]
            assert delta["historical"]
            changes.extend(delta["changes"])
            cursor = delta["next_cursor"]
            assert bool(cursor) is (number < 2)
        assert [change["after"] for change in changes] == edges
        assert all(change["change"] == "added" for change in changes)
        unchanged = (
            await reopened.execute(
                ctx, "diff", {"before": current["snapshot"]["id"], "after": page["snapshot"]["id"]}
            )
        )["data"]
        assert unchanged["changes"] == [] and unchanged["compared"] == 0
    finally:
        await reopened.aclose()


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "scheme,upgrade", [("resources", False), ("addressables", False), ("resources", True)]
)
async def test_historical_key_only_runtime_and_handle_follow_current_policy_and_release(
    setup, scheme, upgrade
):
    # Given an admitted target and a captured acquisition with only its logical key.
    store, workspace, editor, engine = setup
    editor.add(1, "Assets/Resources/Private.prefab", keys=[{"scheme": scheme, "value": "Private"}])
    assert await engine.reconcile()
    runtime = RuntimeObservations(workspace)
    capture = runtime.begin()["id"]
    event = {
        "sequence": 1,
        "kind": "acquire",
        "scheme": scheme,
        "key": "Private",
        "handle": "h",
        "owner_path": "Assets/Caller.cs",
        "target_path": "",
        "target_guid": "",
    }
    runtime.ingest(capture, 0, {"events": [event], "next_offset": 1})
    owner = "runtime:" + capture + ":1"
    edge_id = store.query(owner)["edges"][0]["id"]
    assert runtime.handles(capture)["handles"][0]["balance"] == 1
    if upgrade:
        with store._connect(write=True) as db:
            db.execute("DROP TABLE graph_runtime_bindings")
            db.execute("UPDATE graph_runtime_schema SET version=1")
        workspace = GraphWorkspace(store)
        engine = Reconciler(workspace, editor, allowed)
        runtime = RuntimeObservations(workspace)
    # When the target becomes ignored, then every current representation rejects the old key.
    editor.ignore_files[".gitignore"] = b"Assets/Resources/Private.prefab\n"
    editor.ignore_revision += 1
    assert await engine.reconcile()
    assert not store.query(owner)["edges"]
    assert not workspace.queries().explain(edge_id)["edges"]
    assert not workspace.queries().snapshot()["edges"]
    with pytest.raises(RevisionConflict, match="excluded"):
        runtime.events(capture)
    with pytest.raises(RevisionConflict, match="excluded"):
        runtime.handles(capture)
    # When the real release happens while hidden, then raw history and pairing remain intact.
    runtime.ingest(
        capture,
        1,
        {"events": [{"sequence": 2, "kind": "release", "handle": "h"}], "next_offset": 2},
    )
    with pytest.raises(RevisionConflict, match="excluded"):
        runtime.events(capture, after=1)
    with store._connect() as db:
        assert (
            db.execute(
                "SELECT count(*) FROM graph_runtime_events WHERE session=?", (capture,)
            ).fetchone()[0]
            == 2
        )
        assert (
            db.execute(
                "SELECT released FROM graph_runtime_handles WHERE session=? AND handle='h'",
                (capture,),
            ).fetchone()[0]
            == 1
        )
    # When the exclusion is removed, then eligible history and the actual release return.
    editor.ignore_files.clear()
    editor.ignore_revision += 1
    assert await engine.reconcile()
    assert runtime.handles(capture)["handles"][0]["balance"] == 0
    assert store.query(owner)["edges"]
    assert store.query("runtime:" + capture + ":2")["edges"]


@pytest.mark.asyncio
async def test_policy_reset_preserves_external_identity_for_authored_endpoint_admission(
    setup, tmp_path
):
    # Given an external document with generated and authored references.
    store, workspace, editor, engine = setup
    target = editor.add(
        1, "Assets/Resources/One.prefab", keys=[{"scheme": "resources", "value": "One"}]
    )
    root = tmp_path / "external"
    root.mkdir()
    (root / "private.json").write_text('{"key":"One"}')
    workspace.set_source(
        "external:settings",
        {
            "root": str(root),
            "include": ["*.json"],
            "mappings": [{"field": "/key", "scheme": "resources"}],
        },
        expected_version=0,
    )
    assert await engine.reconcile()
    owner = store.query(target, direction="incoming")["edges"][0]["owner"]
    store.put_declaration("kept", owner, Edge(target, "manual"), expected_version=0)
    # When a policy reset clears materialization before scanning, then identity is still excluded.
    workspace.set_policy({"exclude": ["private.json"]}, expected_version=0)
    assert workspace.external_nodes([owner])[0]["path"] == "private.json"
    assert workspace.external_inputs("external:settings") == {}
    assert await engine.reconcile()
    excluded = store.query(owner)
    assert not excluded["edges"]
    assert excluded["excluded"]
    assert store.declarations()[0]["id"] == "kept"
    # When the exclusion is removed, then authored and generated references recover.
    workspace.set_policy({"exclude": []}, expected_version=1)
    assert await engine.reconcile()
    assert len(store.query(owner)["edges"]) == 2
    service = ReferenceGraphService(tmp_path / "service")
    try:
        with pytest.raises(RevisionConflict, match="admission is unavailable"):
            service._validate_manual_endpoints(workspace, ["external:settings:missing"])
    finally:
        await service.aclose()


@pytest.mark.asyncio
@pytest.mark.parametrize("action", ["query", "runtime_events", "runtime_handles"])
@pytest.mark.parametrize("change", ["native_rules", "policy"])
async def test_final_native_await_cannot_deliver_a_pre_policy_query(
    tmp_path, monkeypatch, action, change
):
    from core.config import config
    from tests.test_reference_graph_service import Context, Sender

    # Given a computed query and a native await that allows another reconciliation to finish.
    monkeypatch.setattr(config, "http_remote_hosted", False)
    sender = Sender()
    service = ReferenceGraphService(tmp_path, send=sender)
    monkeypatch.setattr(service, "start", lambda *args, **kwargs: None)
    ctx = Context(service)
    entry, _ = await service.resolve(ctx, "status")
    assert await entry.engine.reconcile()
    target, caller = "asset:" + "1" * 32, "asset:" + "2" * 32
    workspace = entry.workspace
    assert workspace.acquire("fixture")
    rows = [
        {
            "guid": target[6:],
            "path": "Assets/Private.prefab",
            "kind": "asset",
            "source_format": "none",
        },
        {"guid": caller[6:], "path": "Assets/Caller.cs", "kind": "script", "source_format": "none"},
    ]
    workspace.record_page("fixture", rows, workspace.progress(), "scan")
    generation = workspace.store.observe(caller, "unity", "initial", path="Assets/Caller.cs")
    workspace.publish(
        "fixture", caller, "unity", generation, Analysis([Edge(target, "dependency")])
    )
    workspace.release("fixture")
    options = {"node": caller}
    if action.startswith("runtime_"):
        runtime = RuntimeObservations(workspace)
        capture = runtime.begin()["id"]
        runtime.ingest(
            capture,
            0,
            {
                "events": [
                    {
                        "sequence": 1,
                        "kind": "acquire",
                        "scheme": "resources",
                        "key": "Private",
                        "handle": "h",
                        "owner_path": "Assets/Caller.cs",
                        "target_path": "Assets/Private.prefab",
                        "target_guid": target[6:],
                    }
                ],
                "next_offset": 1,
            },
        )
        options = {"id": capture}
    statuses = 0

    async def changed(instance, values):
        nonlocal statuses
        response = await sender(instance, values)
        if values["action"] == "status":
            statuses += 1
            if statuses == 2:
                if change == "policy":
                    workspace.set_policy({"exclude": ["Assets/Private.prefab"]}, expected_version=0)
                assert workspace.acquire("transition")
                if change == "native_rules":
                    workspace.set_ignore_rules(
                        "transition",
                        [(".gitignore", "Assets/Private.prefab\n")],
                        {"epoch": "epoch", "ignore_revision": 1, "snapshot": "replacement"},
                    )
                workspace.record_page("transition", rows, {}, "scan")
                workspace.finish_admission("transition")
                workspace.release("transition")
                if change == "native_rules":
                    response["ignore_revision"] = 1
        return response

    service.send = changed
    try:
        # When the final await returns a fresh policy, then the old page must fail without replay.
        with pytest.raises(RevisionConflict):
            await service.execute(ctx, action, options)
        assert not workspace.store.query(caller)["edges"]
    finally:
        await service.aclose()


@pytest.mark.asyncio
@pytest.mark.parametrize("restore", [False, "row", "both", "stop", "before_poll", "before_start"])
async def test_delivery_fence_accepts_own_mutation_and_runtime_ingestion_once(
    tmp_path, monkeypatch, restore
):
    from core.config import config
    from tests.test_reference_graph_service import Context, Sender

    # Given valid native runtime input and ordinary authored mutations.
    monkeypatch.setattr(config, "http_remote_hosted", False)
    sender = Sender()
    reads = 0
    workspace = None

    async def native(instance, values):
        nonlocal reads
        result = await sender(instance, values)
        if values["action"] == "runtime_start":
            result.update(events=[], next_offset=0, state="running")
        elif values["action"] == "runtime_read":
            reads += 1
            if restore in ("row", "both", "stop"):
                assert workspace is not None
                with workspace.store._connect(write=True) as db:
                    workspace._set(db, "policy", {"version": 1, "exclude": []})
                    if restore in ("both", "stop"):
                        workspace._set(db, "policy_expected", 1)
            result.update(
                events=[
                    {
                        "sequence": 1,
                        "kind": "load",
                        "scheme": "resources",
                        "key": "unknown",
                        "owner_path": "Assets/Caller.cs",
                    }
                ],
                next_offset=1,
                state="running",
            )
        return result

    service = ReferenceGraphService(tmp_path, send=native)
    monkeypatch.setattr(service, "start", lambda *args, **kwargs: None)
    ctx = Context(service)
    try:
        # When each operation advances its own revision, then its result is accepted without replay.
        capture = (await service.execute(ctx, "runtime_start", {}))["data"]["capture"]["id"]
        if restore:
            entry, _ = await service.resolve(ctx, "status")
            workspace = entry.workspace
            if restore in ("before_poll", "before_start"):
                from concurrent.futures import ThreadPoolExecutor

                check = workspace.ignore_current

                def close_after_check(*args, **kwargs):
                    current = check(*args, **kwargs)
                    if current:
                        monkeypatch.setattr(workspace, "ignore_current", check)
                        with ThreadPoolExecutor(max_workers=1) as peer:
                            peer.submit(workspace.block_admission).result(timeout=10)
                    return current

                monkeypatch.setattr(workspace, "ignore_current", close_after_check)
            else:
                with workspace.store._connect(write=True) as db:
                    workspace._record_policy(db, {"version": 2, "exclude": ["Assets/Caller.cs"]})

            def saved():
                with workspace.store._connect() as db:
                    return [
                        [
                            tuple(row)
                            for row in db.execute("SELECT * FROM " + table + " ORDER BY rowid")
                        ]
                        for table in (
                            "graph_runtime_sessions",
                            "graph_runtime_events",
                            "graph_runtime_handles",
                            "observations",
                            "edges",
                        )
                    ]

            before = saved()
            with pytest.raises(RevisionConflict):
                if restore == "before_start":
                    await service.execute(ctx, "runtime_start", {})
                elif restore == "stop":
                    await service.execute(ctx, "runtime_stop", {"id": capture})
                else:
                    await service.execute(ctx, "runtime_poll", {"id": capture})
            assert reads == (0 if restore in ("before_poll", "before_start") else 1)
            assert saved() == before
            return
        polled = await service.execute(ctx, "runtime_poll", {"id": capture})
        assert polled["data"]["capture"]["events"] == 1 and reads == 1
        declared = await service.execute(
            ctx,
            "declare",
            {
                "id": "one",
                "owner": "owner",
                "edge": {"target": "target", "kind": "manual"},
                "expected_version": 0,
            },
        )
        assert declared["data"]["version"] == 1
        policy = await service.execute(
            ctx, "set_policy", {"config": {"exclude": []}, "expected_version": 0}
        )
        assert policy["data"]["version"] == 1
    finally:
        await service.aclose()


@pytest.mark.asyncio
async def test_historical_key_only_runtime_keeps_an_allowed_alias_candidate(setup):
    # Given a key shared by an ignored and an admitted asset.
    store, workspace, editor, engine = setup
    for number, name in ((1, "Private"), (2, "Public")):
        editor.add(
            number,
            f"Assets/Resources/{name}.prefab",
            keys=[{"scheme": "resources", "value": "Shared"}],
        )
    assert await engine.reconcile()
    runtime = RuntimeObservations(workspace)
    capture = runtime.begin()["id"]
    runtime.ingest(
        capture,
        0,
        {
            "events": [
                {
                    "sequence": 1,
                    "kind": "acquire",
                    "scheme": "resources",
                    "key": "Shared",
                    "handle": "h",
                }
            ],
            "next_offset": 1,
        },
    )
    # When only one candidate is excluded, then unresolved runtime evidence is still eligible.
    editor.ignore_files[".gitignore"] = b"Assets/Resources/Private.prefab\n"
    editor.ignore_revision += 1
    assert await engine.reconcile()
    assert store.query("runtime:" + capture + ":1")["edges"]
    assert runtime.handles(capture)["handles"][0]["balance"] == 1


@pytest.mark.asyncio
@pytest.mark.parametrize("count", [1, 128])
async def test_runtime_binding_pages_and_refresh_are_batched(setup, monkeypatch, count):
    from contextlib import contextmanager

    # Given differently sized captures with the same target and policy.
    store, workspace, editor, engine = setup
    target = editor.add(
        1, "Assets/Resources/Private.prefab", keys=[{"scheme": "resources", "value": "Private"}]
    )
    assert await engine.reconcile()
    runtime = RuntimeObservations(workspace)
    capture = runtime.begin()["id"]
    runtime.ingest(
        capture,
        0,
        {
            "events": [
                {
                    "sequence": index + 1,
                    "kind": "acquire",
                    "scheme": "resources",
                    "key": "Private",
                    "handle": f"h{index}",
                }
                for index in range(count)
            ],
            "next_offset": count,
        },
    )
    connect = store._connect
    counts, queries = [], []

    @contextmanager
    def counted(**options):
        counts.append(options.get("write", False))
        with connect(**options) as connection:
            connection.set_trace_callback(queries.append)
            yield connection

    monkeypatch.setattr(store, "_connect", counted)
    # When reading either page size, then metadata uses one binding lookup on the same read connection.
    assert len(runtime.handles(capture, limit=1000)["handles"]) == count
    assert counts == [False]
    assert sum("FROM graph_runtime_bindings b" in query for query in queries) == 1
    monkeypatch.setattr(store, "_connect", connect)
    workspace.set_policy({"exclude": ["Assets/Resources/Private.prefab"]}, expected_version=0)
    assert workspace.acquire("refresh")
    workspace.record_page("refresh", [editor.assets[target[6:]]], {}, "scan")
    counts.clear()
    queries.clear()
    monkeypatch.setattr(store, "_connect", counted)
    try:
        # When publishing the changed admission, then history uses one transaction and one scan each.
        workspace.finish_admission("refresh")
        assert counts == [True]
        assert sum("FROM graph_runtime_bindings " in query for query in queries) == 1
        assert (
            sum(
                "SELECT e.owner,e.provider,coalesce(r.payload,e.payload)" in query
                for query in queries
            )
            == 1
        )
        query = next(
            sql
            for sql in queries
            if "SELECT e.owner,e.provider,coalesce(r.payload,e.payload)" in sql
        )
        with connect() as db:
            plan = [row[-1] for row in db.execute("EXPLAIN QUERY PLAN " + query)]
        assert any(line.startswith("SEARCH e ") and "provider" in line for line in plan), plan
    finally:
        workspace.release("refresh")


@pytest.mark.asyncio
@pytest.mark.parametrize("moved", ["owner", "target", "unknown"])
async def test_static_history_follows_newly_excluded_guid_without_runtime(setup, moved):
    from tests.test_reference_graph_queries import snapshot

    store, workspace, editor, _ = setup
    editor.ignore_files[".gitignore"] = b"Assets/Private/\n"
    owner = editor.add(1, "Assets/Owner.asset")
    target = (
        editor.add(2, "Assets/Target.asset") if moved != "unknown" else "asset:" + format(2, "032x")
    )

    async def collect(action, **params):
        page = await editor(action, **params)
        if action == "dependencies" and params["guid"] == owner[6:] and moved != "unknown":
            page["targets"] = [target[6:]]
        return page

    engine = Reconciler(workspace, collect, allowed)
    assert await engine.reconcile()
    store.put_declaration(
        "kept", "root", Edge(target, "manual", evidence="prior-note"), expected_version=0
    )
    q = workspace.queries()
    before = snapshot(q, "before")
    assert q.diff(before, before)["changes"] == []
    path = "Assets/Private/Moved.asset"
    if moved == "unknown":
        assert editor.add(2, path) == target
    else:
        editor.assets[(owner if moved == "owner" else target)[6:]]["path"] = path
    editor.event(path)
    assert await engine.reconcile()
    after = snapshot(q, "after")
    editor.event(path)
    assert await engine.reconcile()
    reopened = GraphWorkspace(GraphStore(store.path, store.scope)).queries()
    for mode in ("logical", "evidence"):
        with pytest.raises(RevisionConflict, match="policy changed"):
            reopened.diff(before, after, comparison=mode)
        assert reopened.diff(after, after, comparison=mode)["changes"] == []


@pytest.mark.asyncio
@pytest.mark.parametrize("split_move", [False, True])
async def test_target_readmission_restores_native_edges_without_owner_import(setup, split_move):
    store, workspace, editor, _ = setup
    hidden_path = "Assets/Private/Target.asset"
    editor.ignore_files[".gitignore"] = b"Assets/Private/\n"
    owner = editor.add(1, "Assets/Owner.asset")
    target = editor.add(2, hidden_path)

    async def collect(action, **params):
        page = await editor(action, **params)
        if action == "dependencies" and params["guid"] == owner[6:]:
            page["targets"] = [target[6:]]
        return page

    engine = Reconciler(workspace, collect, allowed)
    assert await engine.reconcile()
    assert store.query(owner)["edges"] == []
    assert store.query(target, direction="incoming")["excluded"]
    assert not any(
        action in {"source", "dependencies"} and params["guid"] == target[6:]
        for action, params in editor.calls
    )
    if split_move:
        del editor.assets[target[6:]]
        editor.event(hidden_path, deleted=True)
        assert await engine.reconcile()
        store = GraphStore(store.path, store.scope)
        workspace = GraphWorkspace(store)
        engine = Reconciler(workspace, collect, allowed)

    editor.add(2, "Assets/Public/Target.asset")
    assert await engine.reconcile()
    outgoing = store.query(owner)["edges"]
    assert [(edge["target"], edge["stale"]) for edge in outgoing] == [(target, False)]
    assert store.query(target, direction="incoming")["edges"] == outgoing


@pytest.mark.asyncio
async def test_ignored_import_move_and_delete_update_only_private_admission_metadata(setup):
    # Given an unchanged exclusion rule, an admitted asset and an initially unknown runtime key.
    store, workspace, editor, engine = setup
    editor.ignore_files[".gitignore"] = b"Assets/Resources/Private.prefab\n"
    target = editor.add(
        1, "Assets/Resources/Public.prefab", keys=[{"scheme": "resources", "value": "Public"}]
    )
    assert await engine.reconcile()
    runtime = RuntimeObservations(workspace)
    capture = runtime.begin()["id"]
    runtime.ingest(
        capture,
        0,
        {
            "events": [{"sequence": 1, "kind": "load", "scheme": "resources", "key": "Private"}],
            "next_offset": 1,
        },
    )
    owner = "runtime:" + capture + ":1"
    store.put_declaration("kept", "manual-owner", Edge(target, "manual"), expected_version=0)
    assert store.query(owner)["edges"]
    editor.calls.clear()
    # When the same GUID moves into an ignored path, then metadata masks runtime/manual references.
    editor.assets[target[6:]]["path"] = "Assets/Resources/Private.prefab"
    editor.assets[target[6:]]["keys"] = [{"scheme": "resources", "value": "Private"}]
    editor.event("Assets/Resources/Private.prefab")
    assert await engine.reconcile()
    assert not store.query(owner)["edges"]
    assert not store.query("manual-owner")["edges"]
    assert not any(action in {"inventory", "source", "dependencies"} for action, _ in editor.calls)
    with store._connect() as db:
        assert (
            db.execute("SELECT path FROM graph_asset_paths WHERE guid=?", (target[6:],)).fetchone()[
                0
            ]
            == "Assets/Resources/Private.prefab"
        )
        assert not db.execute("SELECT 1 FROM nodes WHERE id=?", (target,)).fetchone()
    # When it moves out, then collection and eligible declarations recover without a census.
    editor.assets[target[6:]]["path"] = "Assets/Resources/Public.prefab"
    editor.assets[target[6:]]["keys"] = [{"scheme": "resources", "value": "Public"}]
    editor.event("Assets/Resources/Public.prefab")
    assert await engine.reconcile()
    assert store.query(owner)["edges"] and store.query("manual-owner")["edges"]
    # When a new ignored asset is imported and deleted, then its key is learned and retired incrementally.
    hidden = editor.add(
        2, "Assets/Resources/Private.prefab", keys=[{"scheme": "resources", "value": "Private"}]
    )
    assert await engine.reconcile()
    assert not store.query(owner)["edges"]
    del editor.assets[hidden[6:]]
    editor.event("Assets/Resources/Private.prefab", deleted=True)
    assert await engine.reconcile()
    assert store.query(owner)["edges"]
    assert not any(action == "inventory" for action, _ in editor.calls)
    with store._connect() as db:
        assert not db.execute(
            "SELECT 1 FROM graph_asset_paths WHERE guid=?", (hidden[6:],)
        ).fetchone()
        assert not db.execute(
            "SELECT 1 FROM graph_blocked_keys WHERE guid=?", (hidden[6:],)
        ).fetchone()


@pytest.mark.asyncio
async def test_folder_only_move_retains_private_descendant_admission_without_census(setup):
    # Given known descendants and a folder move whose journal omits each child.
    store, workspace, editor, engine = setup
    editor.ignore_files[".gitignore"] = b"Assets/Hidden/\n"
    targets = [
        editor.add(
            number,
            f"Assets/Allowed/Resources/{number}.prefab",
            keys=[{"scheme": "resources", "value": str(number)}],
        )
        for number in (1, 2)
    ]
    assert await engine.reconcile()
    store.put_declaration("kept", "owner", Edge(targets[0], "manual"), expected_version=0)
    editor.calls.clear()
    for asset in editor.assets.values():
        asset["path"] = asset["path"].replace("Assets/Allowed/", "Assets/Hidden/")
    editor.event("Assets/Allowed", deleted=True)
    editor.event("Assets/Hidden")
    # When applying only those folder events, then known GUID metadata relocates before old-prefix retirement.
    assert await engine.reconcile()
    assert workspace.counts()["assets"] == 0
    assert not store.query("owner")["edges"]
    assert all(store.query(target)["excluded"] for target in targets)
    assert not any(action in {"inventory", "source", "dependencies"} for action, _ in editor.calls)
    assert sum(action == "asset" and "guid" in values for action, values in editor.calls) == 2


@pytest.mark.asyncio
async def test_census_removal_invalidates_private_only_catalog_keys(setup):
    # Given an excluded asset with no active graph_assets row and a cached key catalog.
    _, workspace, editor, engine = setup
    editor.ignore_files[".gitignore"] = b"Assets/Private.prefab\n"
    editor.add(1, "Assets/Private.prefab", keys=[{"scheme": "resources", "value": "Private"}])
    assert await engine.reconcile()
    assert workspace.key_admission().resolve_detail("resources", "Private")[1] == "excluded"
    assert workspace.acquire("census")
    try:
        # When a fresh census no longer sees it, then the private key cache is invalidated too.
        workspace.finish_census("census", "empty", {})
        workspace.finish_admission("census")
    finally:
        workspace.release("census")
    assert workspace.key_admission().resolve_detail("resources", "Private")[1] == "key_not_found"


@pytest.mark.asyncio
async def test_unknown_ignored_folder_import_coalesces_one_metadata_census(setup):
    # Given a warm graph and an unknown ignored folder with only folder-level journal events.
    store, workspace, editor, engine = setup
    editor.ignore_files[".gitignore"] = b"Assets/Hidden/\n"
    assert await engine.reconcile()
    hidden = "1".zfill(32)
    editor.assets[hidden] = {
        "guid": hidden,
        "path": "Assets/Hidden/Resources/Private.prefab",
        "kind": "asset",
        "source_format": "none",
        "keys": [{"scheme": "resources", "value": "Private"}],
    }
    editor.event("Assets/Hidden")
    editor.event("Assets/Hidden/Resources")
    editor.snapshot = None
    editor.calls.clear()
    # When journal metadata cannot enumerate unknown children, then one existing census discovers identities.
    assert await engine.reconcile()
    assert store.query("asset:" + hidden)["excluded"]
    assert workspace.counts()["assets"] == 0
    assert (
        sum(action == "inventory" and values["offset"] == 0 for action, values in editor.calls) == 1
    )
    assert not any(action in {"source", "dependencies"} for action, _ in editor.calls)


@pytest.mark.asyncio
async def test_large_ignored_import_page_batches_private_metadata_once(setup, monkeypatch):
    # Given a warm graph and one native page containing many excluded file imports.
    _, workspace, editor, engine = setup
    editor.ignore_files[".gitignore"] = b"Assets/Hidden/\n"
    assert await engine.reconcile()
    for number in range(128):
        editor.add(number + 1, f"Assets/Hidden/{number}.asset")
    native = engine._collector

    async def collect(action, **values):
        result = await native(action, **values)
        if action == "changes":
            result.update(
                changes=editor.events[values["after"] :],
                next_after=len(editor.events),
                has_more=False,
            )
        return result

    engine._collector = collect
    record = workspace.record_page
    batches = []

    def recorded(worker, assets, *args, **kwargs):
        batches.append(len(assets))
        return record(worker, assets, *args, **kwargs)

    monkeypatch.setattr(workspace, "record_page", recorded)
    editor.calls.clear()
    # When collecting the page, then only the required metadata RPC per file and one DB batch run.
    assert await engine.reconcile()
    assert batches == [128]
    assert sum(action == "asset" for action, _ in editor.calls) == 128
    assert not any(action in {"inventory", "source", "dependencies"} for action, _ in editor.calls)


@pytest.mark.asyncio
@pytest.mark.parametrize("upgrade", [False, True])
@pytest.mark.parametrize("deleted", [False, True])
async def test_resolved_capture_follows_target_into_exclusion_and_back(setup, upgrade, deleted):
    from tests.test_reference_graph_queries import snapshot
    from tests.test_reference_graph_runtime import event, page

    store, w, editor, engine = setup
    editor.ignore_files[".gitignore"] = b"Assets/Resources/Private.prefab\n"
    path = "Assets/Resources/Public.prefab"
    target = editor.add(1, path, keys=[dict(scheme="resources", value="Public")])
    assert await engine.reconcile()
    r = RuntimeObservations(w)
    sid = r.begin()["id"]
    owner = "runtime:" + sid + ":"
    ev = dict(event(handle="h"), key="Public", target_path=path, target_guid=target[6:])
    r.ingest(sid, 0, page([ev], 1))
    assert r.handles(sid)["handles"][0]["balance"] == 1

    async def move(name):
        changed = f"Assets/Resources/{name}.prefab"
        editor.assets[target[6:]].update(path=changed, keys=[dict(scheme="resources", value=name)])
        editor.event(changed)
        assert await engine.reconcile()

    queries = w.queries()
    before = snapshot(queries, "before")
    await move("Private")
    after = snapshot(queries, "after")
    with pytest.raises(RevisionConflict, match="policy changed"):
        queries.diff(before, after)
    if deleted:
        prior = editor.assets.pop(target[6:])
        editor.event(prior["path"], deleted=True)
        assert await engine.reconcile()
        with pytest.raises(RevisionConflict, match="excluded"):
            r.handles(sid)
        editor.assets[target[6:]] = prior
    release = dict(sequence=2, kind="release", handle="h")
    if upgrade:
        with store._connect(write=True) as db:
            db.execute("UPDATE graph_runtime_schema SET version=3")
            db.execute("DELETE FROM graph_runtime_bindings WHERE scheme='guid'")
    r.ingest(sid, 1, page([release], 2))
    for current in [RuntimeObservations(GraphWorkspace(GraphStore(store.path, store.scope))), r]:
        for call in [current.events, current.handles]:
            with pytest.raises(RevisionConflict, match="excluded"):
                call(sid)
        assert not store.query(owner + "1")["edges"]
        assert not store.query(owner + "2")["edges"]
    await move("Public")
    assert r.events(sid)["events"] == [ev, release]
    assert r.handles(sid)["handles"][0]["balance"] == 0
    assert all(store.query(owner + seq)["edges"] for seq in ("1", "2"))


@pytest.mark.asyncio
@pytest.mark.parametrize("state", ["active", "retired", "reclaimed"])
async def test_runtime_upgrade_only_fences_active_hidden_evidence(setup, state):
    from services.reference_graph.operations import cleanup
    from tests.test_reference_graph_queries import snapshot
    from tests.test_reference_graph_runtime import event, page

    store, w, editor, engine = setup
    editor.ignore_files[".gitignore"] = b"Assets/Resources/Private.prefab\n"
    names = ("Public", "Other")
    paths = [f"Assets/Resources/{name}.prefab" for name in names]
    targets = [
        editor.add(i, path, keys=[dict(scheme="resources", value=name)])
        for i, (name, path) in enumerate(zip(names, paths, strict=True), 1)
    ]
    assert await engine.reconcile()
    runtime = RuntimeObservations(w)
    sessions = []
    for name, path, target in zip(names, paths, targets, strict=True):
        sid = runtime.begin()["id"]
        sessions.append(sid)
        ev = dict(event(handle="h"), key=name, target_path=path, target_guid=target[6:])
        runtime.ingest(sid, 0, page([ev], 1))
    path = "Assets/Resources/Private.prefab"
    editor.assets[targets[0][6:]].update(
        path=path, keys=[dict(scheme="resources", value="Private")]
    )
    editor.event(path)
    assert await engine.reconcile()
    if state != "active":
        assert runtime.release(sessions[0])
    if state == "reclaimed":
        cleanup(w, before=0, limit=100)
    with store._connect(write=True) as db:
        hidden = db.execute(
            "SELECT 1 FROM graph_excluded_nodes WHERE id=?", (f"runtime:{sessions[0]}:1",)
        ).fetchone()
        assert bool(hidden) == (state != "reclaimed")
        db.execute("UPDATE graph_runtime_schema SET version=3")
        db.execute("DELETE FROM graph_runtime_bindings WHERE scheme='guid'")
    q = w.queries()
    a, b = snapshot(q, "A"), snapshot(q, "B")
    assert not q.diff(a, b)["changes"]
    migrated = GraphWorkspace(GraphStore(store.path, store.scope))
    assert RuntimeObservations(migrated).handles(sessions[1])["handles"][0]["balance"] == 1
    if state == "active":
        with pytest.raises(RevisionConflict, match="policy changed"):
            migrated.queries().diff(a, b)
    else:
        assert not migrated.queries().diff(a, b)["changes"]


@pytest.mark.asyncio
@pytest.mark.parametrize("uppercase", [False, True])
async def test_guid_only_capture_checks_deleted_private_targets_before_publishing(setup, uppercase):
    from tests.test_reference_graph_runtime import event, page

    store, w, editor, engine = setup
    path = "Assets/Private.asset"
    editor.ignore_files[".gitignore"] = b"Assets/Private.asset\n"
    target = editor.add(42, "Assets/Public.asset")
    assert await engine.reconcile()
    guid = target[6:]
    r = RuntimeObservations(w)
    sid = r.begin()["id"]
    ev = dict(
        event(handle="first"),
        scheme="guid",
        key=guid.upper() if uppercase else guid,
        target_path="",
        target_guid="",
    )
    loaded = dict(ev, handle="", kind="load", sequence=2)
    unresolved = dict(loaded, scheme="resources", key="Public", target_guid=guid, sequence=3)
    r.ingest(sid, 0, page([ev, loaded, unresolved], 3))
    asset = editor.assets[guid]
    asset["path"] = path
    editor.event(path)
    assert await engine.reconcile()
    editor.assets.pop(guid)
    editor.event(path, deleted=True)
    assert await engine.reconcile()
    # A v3 store could retain visible owners after deletion even when no
    # resolved acquisition is available for the v4 binding backfill.
    owners = [f"runtime:{sid}:{seq}" for seq in range(1, 4)]
    assert all(not store.query(owner)["edges"] for owner in owners)
    with store._connect(write=True) as db:
        db.execute("UPDATE graph_runtime_schema SET version=3")
        db.executemany(
            "DELETE FROM graph_excluded_nodes WHERE id=?", [(owner,) for owner in owners]
        )
        db.executemany(
            "INSERT OR IGNORE INTO nodes VALUES (?,'','runtime_observation',1)",
            [(owner,) for owner in owners],
        )
    assert all(store.query(owner)["edges"] for owner in owners)
    migrated = GraphWorkspace(GraphStore(store.path, store.scope))
    assert all(not migrated.store.query(owner)["edges"] for owner in owners)
    r.ingest(
        sid,
        3,
        page(
            [
                dict(ev, handle="second", sequence=4),
                dict(sequence=5, kind="release", handle="second"),
                dict(sequence=6, kind="release", handle="first"),
            ],
            6,
        ),
    )
    reopened = RuntimeObservations(GraphWorkspace(GraphStore(store.path, store.scope)))
    for method in (reopened.handles, reopened.events):
        with pytest.raises(RevisionConflict, match="excluded"):
            method(sid)
    for seq in range(1, 7):
        assert not store.query(f"runtime:{sid}:{seq}")["edges"]
    editor.add(42, "Assets/Public.asset")
    assert await engine.reconcile()
    assert [e["sequence"] for e in reopened.events(sid)["events"]] == [1, 2, 3, 6]
    for seq in (1, 2, 3, 6):
        assert store.query(f"runtime:{sid}:{seq}")["edges"]
    assert [h["balance"] for h in reopened.handles(sid)["handles"]] == [0]


@pytest.mark.asyncio
@pytest.mark.parametrize("phase", ["partial", "final", "status"])
async def test_late_ignore_failure_cannot_retire_a_replacement_worker(setup, phase):
    store, workspace, editor, engine = setup
    assert await engine.reconcile()
    if phase == "partial":
        workspace.block_admission()
    replacement = GraphWorkspace(store)
    expected = None
    statuses = 0

    async def change_owner(action, **kwargs):
        nonlocal expected, statuses
        statuses += action == "status"
        response = await editor(action, **kwargs)
        if expected is None and (
            (action == "ignore_rules" and kwargs.get("snapshot") and phase != "status")
            or (action == "status" and statuses == 2 and phase == "status")
        ):
            replacement.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
            assert replacement.acquire("replacement")
            replacement.set_ignore_rules(
                "replacement", [], {"epoch": "new", "ignore_revision": 10, "snapshot": "new"}
            )
            replacement.finish_admission("replacement")
            expected = (replacement.ignore_status(), replacement.delivery_fence())
            response["ignore_state"] = "missing"
        return response

    from services.reference_graph.reconcile import Reconciler

    late = Reconciler(workspace, change_owner, allowed)
    with pytest.raises(RevisionConflict):
        await late.reconcile()
    assert expected is not None
    assert replacement.renew("replacement")
    assert (replacement.ignore_status(), replacement.delivery_fence()) == expected


@pytest.mark.asyncio
async def test_policy_lost_after_resolution_blocks_diagnostics(tmp_path, monkeypatch):
    from tests.test_reference_graph_service import Context, Sender

    service = ReferenceGraphService(tmp_path, send=Sender())
    monkeypatch.setattr(service, "start", lambda *_args, **_kwargs: None)
    ctx = Context(service)
    try:
        entry, _ = await service.resolve(ctx, "status")
        assert await entry.engine.reconcile()
        options = {"node": "asset:" + "1" * 32}
        assert (await service.execute(ctx, "diagnostics", options))["success"]
        resolve = service.resolve

        async def interrupt(*args, **kwargs):
            result = await resolve(*args, **kwargs)
            with entry.workspace.store._connect(write=True) as db:
                entry.workspace._set(db, "policy_expected", 2)
            return result

        monkeypatch.setattr(service, "resolve", interrupt)
        with pytest.raises(RevisionConflict, match="set_policy"):
            await service.execute(ctx, "diagnostics", options)
    finally:
        await service.aclose()


@pytest.mark.asyncio
async def test_live_status_reports_policy_lost_during_request(tmp_path, monkeypatch):
    from tests.test_reference_graph_service import Context, Sender

    service = ReferenceGraphService(tmp_path, send=Sender())
    monkeypatch.setattr(service, "start", lambda *_args, **_kwargs: None)
    ctx = Context(service)
    try:
        entry, _ = await service.resolve(ctx, "status")
        assert await entry.engine.reconcile()
        workspace = entry.workspace
        original = workspace.policy_pending

        def lose():
            result = original()
            if not result:
                with workspace.store._connect(write=True) as db:
                    workspace._set(db, "policy_expected", 2)
            return result

        monkeypatch.setattr(workspace, "policy_pending", lose)
        status = (await service.execute(ctx, "status", {}))["data"]["graph_status"]
        assert status["policy_choice_required"] and not status["current"]
    finally:
        await service.aclose()


def test_reconciliation_and_runtime_write_sites_keep_their_admission_proof():
    """Classify direct calls and callables passed to the worker thread adapters."""
    import ast
    import inspect

    from services.reference_graph import reconcile, runtime_service

    for module, names, keyword in (
        (reconcile, {"block_admission", "invalidate_ignore"}, "worker"),
        (runtime_service, {"begin", "ingest"}, "expected"),
    ):
        tree = ast.parse(inspect.getsource(module))
        parents = {child: node for node in ast.walk(tree) for child in ast.iter_child_nodes(node)}
        covered = set()
        for ref in ast.walk(tree):
            if not isinstance(ref, ast.Attribute) or ref.attr not in names:
                continue
            covered.add(ref.attr)
            call = parents[ref]
            assert isinstance(call, ast.Call), (module, ref.lineno)
            if ref.attr == "invalidate_ignore" and len(call.args) == 3:
                # Request-time snapshot checks compare the exact prior proof,
                # without taking ownership of the reconciliation lease.
                assert [ast.unparse(a) for a in call.args[1:]] == ["known", "policy_version"]
                continue
            assert any(
                arg.arg == keyword and not isinstance(arg.value, ast.Constant)
                for arg in call.keywords
            ), (module, ref.lineno, keyword)
        assert covered == names

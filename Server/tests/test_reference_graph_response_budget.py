"""Large stored evidence stays bounded at the actual operations delivery boundary."""

from contextlib import closing, contextmanager
import json
import sqlite3
from types import SimpleNamespace

import pytest

from models.response_limits import MAX_RESPONSE_BYTES
from services.reference_graph.http import handle
from services.reference_graph import response_budget
from services.reference_graph.response_budget import GraphResponseTooLarge
from services.reference_graph.store import Edge
from tests.test_reference_graph_operations import setup  # noqa: F401
from transport.local_auth_middleware import AUTHENTICATED_LOCAL_STATE


def test_bounded_rows_scores_each_row_once_and_keeps_query_order():
    lengths = 0

    def length(value):
        nonlocal lengths
        lengths += 1
        return len(value) if value is not None else None

    with closing(sqlite3.connect(":memory:")) as db:
        db.row_factory = sqlite3.Row
        db.execute("CREATE TABLE evidence(ordinal INTEGER PRIMARY KEY, name TEXT,payload TEXT)")
        db.executemany(
            "INSERT INTO evidence VALUES (?,?,?)",
            [(i, f"n{i}", "한" * (32 if i == 98 else 1)) for i in range(90, 100)],
        )
        db.create_function("length", 1, length)
        with closing(
            response_budget.bounded_rows(
                db,
                "SELECT name,payload,NULL AS absent FROM evidence WHERE ordinal>? ORDER BY ordinal DESC",
                (89,),
                max_bytes=550,
            )
        ) as rows:
            assert tuple(rows.fetchone()) == ("n99", "한", None, 533)
            assert 0 < lengths <= 6  # sqlite3 may prefetch one more row.
            assert tuple(rows.fetchone()) == (None, None, None, 626)
            assert [row["name"] for row in rows] == [f"n{i}" for i in range(97, 89, -1)]
        assert lengths == 10 * 3


class OperationsRequest:
    def __init__(self, action, options):
        self.state = SimpleNamespace()
        setattr(self.state, AUTHENTICATED_LOCAL_STATE, True)
        self.body = {
            "action": action,
            "instance": "one",
            "editor_id": "one",
            "project_id": "project",
            "options": options,
        }

    async def json(self):
        return self.body


@pytest.mark.asyncio
async def test_accumulated_declarations_stay_below_real_wire_limit(setup):
    service, ctx = setup
    try:
        # Given individually accepted declarations whose aggregate exceeds 64 MiB.
        entry, _ = await service.resolve(ctx, "status")
        assert await entry.engine.reconcile()
        for index in range(65):
            await service.execute(
                ctx,
                "declare",
                {
                    "id": str(index),
                    "owner": "a",
                    "edge": {"target": f"b-{index}", "kind": "manual", "evidence": "x" * 2**20},
                    "expected_version": 0,
                },
            )
        request = OperationsRequest("query", {"node": "a", "limit": 100})
        seen = []
        # When the same query is continued through the real REST handler.
        for _ in range(66):
            response = await handle(request, service)
            # Then every wire page is bounded and every declaration appears once.
            assert response.status_code == 200
            assert len(response.body) <= MAX_RESPONSE_BYTES
            page = json.loads(response.body)["data"]
            seen.extend(edge["id"] for edge in page["edges"])
            if page["next_cursor"] is None:
                break
            request.body["options"]["cursor"] = page["next_cursor"]
        else:
            pytest.fail("Byte-bounded continuation failed to finish")
        assert len(seen) == 65
        assert len(set(seen)) == 65
    finally:
        await service.aclose()


@pytest.mark.asyncio
@pytest.mark.parametrize("action", ["query", "impact", "path", "snapshot"])
async def test_byte_pages_continue_without_lost_or_repeated_evidence(setup, monkeypatch, action):
    service, ctx = setup
    try:
        # Given multi-byte and escaped evidence, with one or two items per byte page.
        monkeypatch.setattr(response_budget, "MAX_PAGE_BYTES", 8192)
        entry, _ = await service.resolve(ctx, "status")
        assert await entry.engine.reconcile()
        store = entry.workspace.store
        evidence = '한\n"\\😀' * 300
        for index in range(7):
            owner = f"n{index}" if action == "path" else "n0"
            store.put_declaration(
                str(index),
                owner,
                Edge(f"n{index + 1}", "manual", evidence=evidence),
                expected_version=0,
            )
        options = {"limit": 100}
        if action != "snapshot":
            options.update(node="n0", direction="outgoing")
        if action == "path":
            options["target"] = "n7"
        seen, page_count = [], 0
        # When all byte-bound continuations and lost-response replays are consumed.
        for _ in range(15):
            page = (await service.execute(ctx, action, options))["data"]
            page_count += 1
            seen.extend(edge["id"] for edge in page["edges"])
            assert all(edge["evidence"] == evidence for edge in page["edges"])
            if options.get("cursor") and action != "query":
                replay = (await service.execute(ctx, action, options))["data"]
                assert replay["edges"] == page["edges"]
                assert replay["next_cursor"] == page["next_cursor"]
            if page["next_cursor"] is None:
                break
            options["cursor"] = page["next_cursor"]
        else:
            pytest.fail("Byte page continuation failed to finish")
        # Then complete authoritative payloads and cursor positions are preserved.
        assert page_count > 1
        assert len(seen) == 7
        assert set(seen) == {f"declared:{index}" for index in range(7)}
    finally:
        await service.aclose()


@pytest.mark.asyncio
@pytest.mark.parametrize("action", ["query", "impact", "path", "snapshot", "explain"])
async def test_impossible_item_never_commits_undeliverable_scratch(setup, monkeypatch, action):
    service, ctx = setup
    try:
        # Given one stored item which cannot fit even an otherwise empty page.
        entry, _ = await service.resolve(ctx, "status")
        assert await entry.engine.reconcile()
        store = entry.workspace.store
        store.put_declaration(
            "huge", "a", Edge("b", "manual", evidence="x" * 16384), expected_version=0
        )
        monkeypatch.setattr(response_budget, "MAX_PAGE_BYTES", 8192)
        options = {}
        if action in {"query", "impact", "path"}:
            options.update(node="a", direction="outgoing")
        if action == "path":
            options["target"] = "b"
        if action == "explain":
            options["id"] = "declared:huge"
        # When SQLite evidence would be decoded and a first-page job committed.
        with pytest.raises(GraphResponseTooLarge, match="individual item"):
            await service.execute(ctx, action, options)
        # Then failure leaves no undisclosed traversal or snapshot state.
        entry.workspace.queries()
        with store._connect() as db:
            assert db.execute("SELECT count(*) FROM graph_queries").fetchone()[0] == 0
            assert db.execute("SELECT count(*) FROM graph_snapshots").fetchone()[0] == 0
        if action != "snapshot":
            response = await handle(OperationsRequest(action, options), service)
            assert response.status_code == 413
            assert json.loads(response.body)["error"] == "reference_graph_response_too_large"
            assert len(response.body) < 512
    finally:
        await service.aclose()


@pytest.mark.asyncio
async def test_final_delivery_failure_abandons_first_page_and_preserves_continuation(
    setup, monkeypatch
):
    service, ctx = setup
    try:
        # Given a resumable traversal with a successfully delivered first page.
        entry, _ = await service.resolve(ctx, "status")
        assert await entry.engine.reconcile()
        store = entry.workspace.store
        for index in range(4):
            store.put_declaration(str(index), "a", Edge(str(index), "manual"), expected_version=0)
        options = {"node": "a", "direction": "outgoing", "limit": 1}
        first = (await service.execute(ctx, "impact", options))["data"]

        # When envelope admission fails after the SQLite producer has committed.
        def reject_envelope(value):
            if "graph_status" in value.get("data", {}):
                raise GraphResponseTooLarge()

        with monkeypatch.context() as patch:
            patch.setattr("services.reference_graph.service.require_response", reject_envelope)
            with pytest.raises(GraphResponseTooLarge):
                await service.execute(ctx, "impact", options)
            with pytest.raises(GraphResponseTooLarge):
                await service.execute(ctx, "impact", {**options, "cursor": first["next_cursor"]})
        # Then only the undisclosed new job is abandoned; continuation replays.
        with store._connect() as db:
            jobs = list(db.execute("SELECT id,abandoned FROM graph_queries"))
        assert len(jobs) == 2
        assert sum(row["abandoned"] for row in jobs) == 1
        assert next(row for row in jobs if row["id"] == first["query_id"])["abandoned"] == 0
        replay = (
            await service.execute(ctx, "impact", {**options, "cursor": first["next_cursor"]})
        )["data"]
        assert replay["edges"][0]["id"] != first["edges"][0]["id"]
    finally:
        await service.aclose()


@pytest.mark.asyncio
async def test_diff_and_configuration_export_preserve_byte_continuations(setup, monkeypatch):
    service, ctx = setup
    try:
        # Given seven changed edges and portable rules larger than one byte page.
        monkeypatch.setattr(response_budget, "MAX_PAGE_BYTES", 8192)
        entry, _ = await service.resolve(ctx, "status")
        assert await entry.engine.reconcile()
        store, queries = entry.workspace.store, entry.workspace.queries()

        def capture():
            options = {"limit": 100}
            for _ in range(10):
                page = queries.snapshot(**options)
                if page["next_cursor"] is None:
                    return page["snapshot"]["id"]
                options["cursor"] = page["next_cursor"]
            pytest.fail("Snapshot did not finish")

        for index in range(7):
            store.put_declaration(
                str(index), "a", Edge(str(index), "manual", evidence="x" * 1500), expected_version=0
            )
        before = capture()
        for index in range(7):
            store.put_declaration(
                str(index), "a", Edge(str(index), "manual", evidence="y" * 3000), expected_version=1
            )
            store.put_rule(
                str(index), {"enabled": False, "prefix": "한" * 1500}, expected_version=0
            )
        after = capture()
        # When diff candidate rows and configuration rows fill their byte budgets.
        options, changes, compared = {"before": before, "after": after, "limit": 100}, [], 0
        for _ in range(10):
            page = queries.diff(**options)
            changes.extend(page["changes"])
            compared += page["compared"]
            if page["next_cursor"] is None:
                break
            options["cursor"] = page["next_cursor"]
        else:
            pytest.fail("Diff did not finish")
        export_options, items = {"kind": "rule", "limit": 100}, []
        for _ in range(10):
            page = (await service.execute(ctx, "export_config", export_options))["data"]
            items.extend(page["items"])
            if page["next_after"] is None:
                break
            export_options["after"] = page["next_after"]
        else:
            pytest.fail("Configuration export did not finish")
        # Then candidates and authoritative fields survive every shortened page.
        assert compared == len(changes) == 7
        assert {item["id"] for item in changes} == {f"declared:{index}" for index in range(7)}
        assert all(
            item["change"] == "modified" and item["after"]["evidence"] == "y" * 3000
            for item in changes
        )
        assert [item["id"] for item in items] == [str(index) for index in range(7)]
        assert all(item["config"]["prefix"] == "한" * 1500 for item in items)
        with pytest.raises(GraphResponseTooLarge):
            await service.execute(ctx, "rules", {})
    finally:
        await service.aclose()


@pytest.mark.asyncio
async def test_sql_rejects_large_scalar_before_materializing_it(setup, monkeypatch):
    service, ctx = setup
    try:
        # Given a byte-oversized, multi-byte payload and a large scalar identity.
        entry, _ = await service.resolve(ctx, "status")
        assert await entry.engine.reconcile()
        store = entry.workspace.store
        store.put_declaration(
            "huge", "a", Edge("b", "manual", evidence="한" * 4096), expected_version=0
        )
        monkeypatch.setattr(response_budget, "MAX_PAGE_BYTES", 8192)
        # When the row crosses SQLite's response projection boundary.
        with store._connect() as db:
            row = response_budget.bounded_rows(db, "SELECT payload FROM edges").fetchone()
        # Then the Python row carries only a small rejection marker, no payload.
        assert row["payload"] is None
        assert row["_response_bytes"] > 8192
        with pytest.raises(GraphResponseTooLarge):
            store.query("a")
    finally:
        await service.aclose()


@pytest.mark.asyncio
async def test_rest_final_envelope_limit_returns_a_bounded_error(setup, monkeypatch):
    service, _ = setup
    try:
        # Given an unexpected oversized service envelope, independently of paging.
        async def oversized(*_):
            return {"success": True, "data": {"value": "한\n" * 4096}}

        monkeypatch.setattr(service, "execute", oversized)
        monkeypatch.setattr("services.reference_graph.http.MAX_RESPONSE_BYTES", 8192)
        # When the actual REST facade admits its final wire body.
        response = await handle(OperationsRequest("overview", {}), service)
        # Then no oversized success payload escapes the facade.
        assert response.status_code == 413
        assert len(response.body) < 512
        assert json.loads(response.body)["error"] == "reference_graph_response_too_large"
    finally:
        await service.aclose()


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "action,evidence_bytes", [("impact", 6800), ("path", 6800), ("snapshot", 7440)]
)
async def test_admitted_near_boundary_page_remains_replayable(
    setup, monkeypatch, action, evidence_bytes
):
    service, ctx = setup
    try:
        # Given persisted legacy evidence near the raw-row assembly boundary.
        entry, _ = await service.resolve(ctx, "status")
        assert await entry.engine.reconcile()
        store, queries = entry.workspace.store, entry.workspace.queries()
        monkeypatch.setattr(response_budget, "MAX_PAGE_BYTES", 8192)
        with store._connect(write=True) as db:
            for index in range(3):
                owner = str(index) if action == "path" else "a"
                target = str(index + 1)
                payload = json.dumps(
                    {"target": target, "kind": "manual", "evidence": "x" * evidence_bytes},
                    separators=(",", ":"),
                )
                db.execute(
                    "INSERT INTO edges VALUES (?,?,?,?,?,?)",
                    (f"declared:{index}", owner, "manual", target, "manual", payload),
                )
        options = {"limit": 1}
        if action != "snapshot":
            options.update(node="0" if action == "path" else "a", direction="outgoing")
        if action == "path":
            options["target"] = "3"
        # When a committed page is continued and that same continuation is retried.
        method = getattr(queries, action)
        first = method(**options)
        assert first["next_cursor"]
        second = method(**options, cursor=first["next_cursor"])
        replay = method(**options, cursor=first["next_cursor"])
        # Then enrichment and job-header charges cannot invalidate admitted cursors.
        assert second == replay
        seen = [edge["id"] for edge in first["edges"] + second["edges"]]
        page = second
        for _ in range(10):
            if page["next_cursor"] is None:
                break
            page = method(**options, cursor=page["next_cursor"])
            seen.extend(edge["id"] for edge in page["edges"])
        else:
            pytest.fail("Near-boundary continuation failed to finish")
        assert sorted(seen) == [f"declared:{index}" for index in range(3)]
    finally:
        await service.aclose()


@pytest.mark.asyncio
async def test_authorization_metadata_is_complete_or_byte_bounded_failure(setup, monkeypatch):
    service, ctx = setup
    try:
        # Given a compact evidence page whose joined source metadata is much larger.
        entry, _ = await service.resolve(ctx, "status")
        assert await entry.engine.reconcile()
        workspace, store = entry.workspace, entry.workspace.store
        with store._connect(write=True) as db:
            db.execute(
                "INSERT INTO sources VALUES ('external:test',1,1,?)",
                (json.dumps({"include": ["x" * 4000]}),),
            )
            for index in range(3):
                db.execute(
                    "INSERT INTO graph_external VALUES (?,?,?,?,?,?,?)",
                    (
                        "external:test",
                        f"external:{index}",
                        f"file{index}.json",
                        "fingerprint",
                        "{}",
                        "analysis",
                        "seen",
                    ),
                )
                db.execute(
                    "INSERT INTO graph_external_paths VALUES (?,?,?)",
                    ("external:test", f"external:{index}", f"file{index}.json"),
                )
        monkeypatch.setattr(response_budget, "MAX_PAGE_BYTES", 8192)
        # When complete authorization requires multiple copies of that metadata.
        with pytest.raises(GraphResponseTooLarge):
            workspace.external_validation(
                (("external:test", f"external:{index}") for index in range(3))
            )
        with pytest.raises(GraphResponseTooLarge):
            workspace.external_nodes((f"external:{index}" for index in range(3)))
        # Then a smaller request retains all requested admission evidence unchanged.
        rows = workspace.external_nodes(["external:0"])
        assert len(rows) == 1 and rows[0]["owner"] == "external:0"
        assert json.loads(rows[0]["config"])["include"] == ["x" * 4000]
    finally:
        await service.aclose()


@pytest.mark.asyncio
@pytest.mark.parametrize("continuation", ["offset", "cursor"])
async def test_diagnostics_byte_offsets_and_response_metadata_are_bounded(
    setup, monkeypatch, continuation
):
    service, ctx = setup
    try:
        # Given diagnostic payloads and response metadata backed by real SQLite rows.
        entry, _ = await service.resolve(ctx, "status")
        assert await entry.engine.reconcile()
        workspace, store = entry.workspace, entry.workspace.store
        monkeypatch.setattr(response_budget, "MAX_PAGE_BYTES", 8192)
        with store._connect(write=True) as db:
            for index in range(4):
                db.execute(
                    "INSERT INTO graph_issues VALUES (?,?,?,?)",
                    (
                        "a",
                        "manual",
                        index,
                        json.dumps({"detail": "한" * 1500, "ordinal": index}, ensure_ascii=False),
                    ),
                )
        # When shorter diagnostic pages advance the revision-bound offset.
        options, issues = {"node": "a", "limit": 100}, []
        for _ in range(5):
            page = (await service.execute(ctx, "diagnostics", options))["data"]
            issues.extend(page["issues"])
            if page["next_offset"] is None:
                break
            if continuation == "offset":
                options.update(offset=page["next_offset"], revision=page["revision"])
            else:
                options.update(cursor=page["next_cursor"])
        else:
            pytest.fail("Diagnostic byte pages did not finish")
        assert [item["ordinal"] for item in issues] == list(range(4))
        # Then oversized non-page metadata fails before decoding a response copy.
        with store._connect(write=True) as db:
            workspace._set(db, "progress", {"phase": "idle", "detail": "x" * 10000})
            workspace._set(db, "policy", {"version": 1, "exclude": ["x" * 10000]})
        with pytest.raises(GraphResponseTooLarge):
            workspace.progress(bounded=True)
        with pytest.raises(GraphResponseTooLarge):
            workspace.policy(bounded=True)
        # Internal collection can still read authored state to replace or recover it.
        assert workspace.policy()["version"] == 1
    finally:
        await service.aclose()


@pytest.mark.asyncio
async def test_exploration_does_not_materialize_disabled_grants(setup, monkeypatch):
    service, ctx = setup
    try:
        entry, _ = await service.resolve(ctx, "status")
        assert await entry.engine.reconcile()
        for index in range(3):
            entry.workspace.store.set_source(
                f"external:test{index}",
                {"include": ["x" * 4000]},
                expected_version=0,
                enabled=False,
            )
        monkeypatch.setattr(response_budget, "MAX_PAGE_BYTES", 8192)
        for name, args in [
            ("impact", {"node": "asset:" + "a" * 32, "limit": 1}),
            ("snapshot", {"name": "disabled"}),
        ]:
            assert (await service.execute(ctx, name, args))["success"]
    finally:
        await service.aclose()


@pytest.mark.asyncio
async def test_historical_grants_ignore_later_sources_but_require_original_version(
    setup, monkeypatch
):
    from services.reference_graph.store import RevisionConflict

    service, ctx = setup
    try:
        entry, _ = await service.resolve(ctx, "status")
        assert await entry.engine.reconcile()
        store = entry.workspace.store
        for index in range(3):
            store.set_source(
                f"external:test{index}", {"include": ["x" * 4000]}, expected_version=0, enabled=True
            )
        monkeypatch.setattr(response_budget, "MAX_PAGE_BYTES", 8192)
        original = store._connect
        active = set()

        @contextmanager
        def track_reads(*args, **kwargs):
            with original(*args, **kwargs) as db:
                active.add(db)
                try:
                    yield db
                finally:
                    active.remove(db)

        monkeypatch.setattr(store, "_connect", track_reads)
        wanted = {f"external:test{i}": 1 for i in range(3)}
        selected = []
        for name, config in store.exploration_grants(wanted):
            assert not active  # Filesystem authorization cannot pin a SQLite reader.
            assert config["include"] == ["x" * 4000]
            selected.append(name)
        assert selected == list(wanted)
        wanted = {"external:test0": 1}
        assert [name for name, _ in store.exploration_grants(wanted)] == ["external:test0"]
        store.set_source("external:test0", {}, expected_version=1, enabled=False)
        with pytest.raises(RevisionConflict):
            list(store.exploration_grants(wanted))
    finally:
        await service.aclose()


@pytest.mark.asyncio
@pytest.mark.parametrize("entrypoint", ["receipt_validation", "mutation_request"])
async def test_receipt_authorization_bounds_stored_source_configs(setup, monkeypatch, entrypoint):
    service, ctx = setup
    try:
        # Given individually small disabled configs whose aggregate exceeds a page.
        entry, _ = await service.resolve(ctx, "status")
        assert await entry.engine.reconcile()
        workspace, store = entry.workspace, entry.workspace.store
        for index in range(3):
            store.set_source(
                f"external:test{index}",
                {"include": ["x" * 4000]},
                expected_version=0,
                enabled=False,
            )
        monkeypatch.setattr(response_budget, "MAX_PAGE_BYTES", 8192)
        # When receipt authorization or the actual mutation service reads all grants.
        with pytest.raises(GraphResponseTooLarge):
            if entrypoint == "receipt_validation":
                service._validate_receipt_sources(workspace, {})
            else:
                await service.execute(ctx, "release_mutation", {"id": "missing"})
        # Then the request fails before mutation state exists, while collectors retain access.
        with store._connect() as db:
            assert (
                db.execute("SELECT 1 FROM sqlite_master WHERE name='graph_mutations'").fetchone()
                is None
            )
        assert (
            len(
                [source for source in store.sources() if source["provider"].startswith("external:")]
            )
            == 3
        )
    finally:
        await service.aclose()


@pytest.mark.asyncio
@pytest.mark.parametrize("entrypoint", ["external_validation", "query_request"])
async def test_response_admission_bounds_policy_before_decode(setup, monkeypatch, entrypoint):
    service, ctx = setup
    try:
        # Given an oversized persisted policy, including a warm collector admission cache.
        entry, _ = await service.resolve(ctx, "status")
        assert await entry.engine.reconcile()
        workspace, store = entry.workspace, entry.workspace.store
        with store._connect(write=True) as db:
            workspace._set(
                db, "policy", {"version": 1, "respect_gitignore": False, "exclude": ["x" * 10000]}
            )
        assert workspace.admission()("Assets/Other.prefab")
        monkeypatch.setattr(response_budget, "MAX_PAGE_BYTES", 8192)
        loads = json.loads

        def reject_oversized_decode(value, *args, **kwargs):
            if isinstance(value, str) and "x" * 10000 in value:
                pytest.fail("Response admission decoded an oversized stored policy")
            return loads(value, *args, **kwargs)

        # When the real response authorization path needs collection policy.
        with monkeypatch.context() as patch:
            patch.setattr(json, "loads", reject_oversized_decode)
            with pytest.raises(GraphResponseTooLarge):
                if entrypoint == "external_validation":
                    workspace.external_validation([], admission=True)
                else:
                    await service.execute(ctx, "query", {"node": "missing"})
        # Then response admission fails closed without disabling collector recovery.
        assert workspace.policy()["exclude"] == ["x" * 10000]
    finally:
        await service.aclose()


@pytest.mark.asyncio
async def test_declaration_pages_preserve_versions_and_tombstones(setup, monkeypatch):
    service, ctx = setup
    try:
        monkeypatch.setattr(response_budget, "MAX_PAGE_BYTES", 8192)
        entry, _ = await service.resolve(ctx, "status")
        assert await entry.engine.reconcile()
        store = entry.workspace.store
        for identity in "abcde":
            store.put_declaration(
                identity, "owner", Edge("target", "manual", evidence="x" * 3000), expected_version=0
            )
        store.remove_declaration("e", expected_version=1)
        options, rows = {"limit": 100}, []
        while True:
            page = (await service.execute(ctx, "declarations", options))["data"]
            rows.extend(page["declarations"])
            if page["next_after"] is None:
                break
            assert options.get("after", "") < page["next_after"] == rows[-1]["id"]
            options["after"] = page["next_after"]
        assert "after" in options
        assert [row["id"] for row in rows] == list("abcde")
        assert [row["version"] for row in rows] == [1, 1, 1, 1, 2]
        assert rows[-1]["deleted"]
        result = await service.execute(
            ctx,
            "declare",
            {
                "id": "e",
                "owner": "owner",
                "edge": {"target": "new", "kind": "manual"},
                "expected_version": rows[-1]["version"],
            },
        )
        assert result["data"]["version"] == 3
        single = (await service.execute(ctx, "declarations", {"limit": 1}))["data"]
        assert len(single["declarations"]) == 1 and single["next_after"] == "a"
    finally:
        await service.aclose()


@pytest.mark.asyncio
async def test_oversized_declaration_details_do_not_block_version_recovery(setup, monkeypatch):
    from services.tools.manage_reference_graph import manage_reference_graph

    monkeypatch.setenv("UNITY_MCP_REFERENCE_GRAPH_STORAGE_RESERVATION_BYTES", str(64 * 1024**2))
    service, ctx = setup

    async def call(action, **options):
        response = await manage_reference_graph(ctx, action, options)
        assert response["success"], response
        return response["data"]

    try:
        edge = {
            "target": "target",
            "kind": "manual",
            "evidence": "x" * response_budget.MAX_PAGE_BYTES,
        }
        for identity in ("a-live", "b-deleted"):
            await call("declare", id=identity, owner="owner", edge=edge, expected_version=0)
        await call("remove_declaration", id="b-deleted", expected_version=1)
        await call(
            "declare",
            id="c-small",
            owner="owner",
            edge={"target": "small", "kind": "manual"},
            expected_version=0,
        )

        first = await call("declarations", limit=100)
        assert first["declarations"] == [
            {
                "id": "a-live",
                "version": 1,
                "deleted": False,
                "details_omitted": "response_byte_limit",
            }
        ]
        second = await call("declarations", limit=100, after=first["next_after"])
        assert second["declarations"] == [
            {
                "id": "b-deleted",
                "version": 2,
                "deleted": True,
                "details_omitted": "response_byte_limit",
            }
        ]
        final = await call("declarations", limit=100, after=second["next_after"])
        assert final["next_after"] is None
        assert final["declarations"][0]["id"] == "c-small"
        assert final["declarations"][0]["edge"]["target"] == "small"
        restored = await call(
            "declare",
            id="b-deleted",
            owner="owner",
            edge={"target": "restored", "kind": "manual"},
            expected_version=second["declarations"][0]["version"],
        )
        assert restored["version"] == 3
    finally:
        await service.aclose()


@pytest.mark.asyncio
async def test_declaration_page_recovers_large_accepted_id_and_next_row(setup, monkeypatch):
    from services.tools.manage_reference_graph import manage_reference_graph

    monkeypatch.setenv("UNITY_MCP_REFERENCE_GRAPH_STORAGE_RESERVATION_BYTES", str(64 * 1024**2))
    service, ctx = setup
    identity = "a" * 1_400_000
    try:
        for value in (identity, "z"):
            result = await manage_reference_graph(
                ctx,
                "declare",
                {
                    "id": value,
                    "owner": "owner",
                    "edge": {"target": "target", "kind": "manual"},
                    "expected_version": 0,
                },
            )
            assert result["success"], result.get("message")
        first = await manage_reference_graph(ctx, "declarations", {"limit": 100})
        assert first["success"], first.get("message")
        data = first["data"]
        assert data["declarations"][0]["id"] == data["next_after"] == identity
        assert data["declarations"][0]["version"] == 1
        assert len(json.dumps(first).encode()) < 3_000_000
        final = await manage_reference_graph(ctx, "declarations", {"after": data["next_after"]})
        assert final["success"], final.get("message")
        assert final["data"]["next_after"] is None
        assert [row["id"] for row in final["data"]["declarations"]] == ["z"]
    finally:
        await service.aclose()


@pytest.mark.asyncio
async def test_compact_declaration_admission_counts_escaping_and_cursor_near_wire_limit(
    setup, monkeypatch
):
    monkeypatch.setenv("UNITY_MCP_REFERENCE_GRAPH_STORAGE_RESERVATION_BYTES", str(128 * 1024**2))
    service, ctx = setup
    try:
        entry, _ = await service.resolve(ctx, "status")
        assert await entry.engine.reconcile()
        store = entry.workspace.store
        ceiling = response_budget.MAX_GRAPH_RESPONSE_BYTES
        # Each quote occupies two wire bytes and occurs in both the ID and cursor.
        near = "a" + '"' * (ceiling // 4 - 2048)
        over = "b" + '"' * (ceiling // 4)
        for identity in (near, over, "z"):
            store.put_declaration(identity, "owner", Edge("target", "manual"), expected_version=0)
        first = await service.execute(ctx, "declarations", {"limit": 1})
        assert first["data"]["next_after"] == near
        assert ceiling - 8192 < len(json.dumps(first, ensure_ascii=False).encode()) <= ceiling
        with pytest.raises(GraphResponseTooLarge):
            await service.execute(ctx, "declarations", {"after": near})
        # The same formerly oversize ID is deliverable when it has no successor
        # and therefore needs no second wire occurrence.
        with store._connect(write=True) as db:
            db.execute("DELETE FROM declarations WHERE id='z'")
        last = (await service.execute(ctx, "declarations", {"after": near}))["data"]
        assert last["declarations"][0]["id"] == over and last["next_after"] is None
    finally:
        await service.aclose()


@pytest.mark.asyncio
@pytest.mark.parametrize("kind", ["rule", "source"])
@pytest.mark.parametrize("imported", [False, True])
async def test_direct_and_imported_config_must_fit_one_encoded_row(
    setup, monkeypatch, kind, imported
):
    service, ctx = setup
    try:
        entry, _ = await service.resolve(ctx, "status")
        assert await entry.engine.reconcile()
        store = entry.workspace.store
        data = {
            "id": "a" * 1024,
            "config": {"enabled": False} if kind == "rule" else {},
            "expected_version": 0,
        }
        if kind == "source":
            data["enabled"] = False
            if imported:
                data["reauthorize"] = True
        if imported:
            data["kind"] = kind
        method = "import_config" if imported else "set_" + kind
        cost = 512 + 6 * (1024 + 1) + (6 * 10 + 2 if kind == "source" else len('{"enabled":false}'))
        monkeypatch.setattr(response_budget, "MAX_PAGE_BYTES", cost - 1)
        with pytest.raises(GraphResponseTooLarge):
            await service.execute(ctx, method, data)
        monkeypatch.setattr(response_budget, "MAX_PAGE_BYTES", cost)
        result = await service.execute(ctx, method, data)
        assert result["data"]["version"] == 1
        items = (await service.execute(ctx, "export_config", dict(kind=kind, limit=1)))["data"][
            "items"
        ]
        assert items[0]["id"] == data["id"]
        if kind == "rule":
            with pytest.raises(GraphResponseTooLarge):
                store.put_rule(
                    data["id"], {"enabled": False, "prefix": '\\"\n'}, expected_version=1
                )
            assert store.rules()[0]["version"] == 1
    finally:
        await service.aclose()


@pytest.mark.parametrize("kind", ["rule", "source"])
def test_legacy_configuration_offline_quarantine_preserves_bytes_and_checks_receipt(
    tmp_path, monkeypatch, kind
):
    from services.reference_graph.store import GraphStore, GraphScope, RevisionConflict
    from services.reference_graph.workspace import GraphWorkspace
    from services.reference_graph.operations import export_config, oversized_configuration

    store = GraphStore.open(tmp_path, GraphScope("user", "editor", "project"))
    workspace = GraphWorkspace(store)
    source = kind == "source"
    key = ("external:" if source else "") + "a" * 130000
    payload = "{}" if source else '{"enabled":false}'
    with store._connect(write=True) as db:
        db.execute(
            "INSERT INTO sources VALUES (?,4,0,?)"
            if source
            else "INSERT INTO rules VALUES (?,4,?)",
            (key, payload),
        )
    monkeypatch.setattr(response_budget, "MAX_PAGE_BYTES", 8192)
    with pytest.raises(GraphResponseTooLarge):
        export_config(workspace, kind=kind)
    receipt = oversized_configuration(workspace, kind)
    assert receipt["id_bytes"] == len(key)
    with pytest.raises(RevisionConflict):
        oversized_configuration(workspace, kind, quarantine={**receipt, "version": 5})
    revision = store.rules_revision()
    with pytest.raises(RevisionConflict):
        oversized_configuration(
            workspace,
            kind,
            quarantine={**receipt, "scope": GraphScope("other", "editor", "project").key},
        )
    assert receipt == oversized_configuration(workspace, kind, quarantine=receipt)
    reopened = GraphWorkspace(GraphStore(store.path, store.scope))
    assert reopened.store.rules_revision() == revision
    assert not export_config(reopened, kind=kind)["items"]
    with reopened.store._connect() as db:
        assert tuple(
            db.execute(
                "SELECT identity,version,payload FROM graph_configuration_archive"
            ).fetchone()
        ) == (key, 4, payload)
    monkeypatch.setattr(response_budget, "MAX_PAGE_BYTES", 1024 * 1024)
    recreated = (
        reopened.set_source(key, {}, enabled=False, expected_version=0)
        if source
        else reopened.store.put_rule(key, {"enabled": False}, expected_version=0)
    )
    assert recreated == 5
    with pytest.raises(RevisionConflict):
        if source:
            reopened.set_source(key, {}, enabled=False, expected_version=1)
        else:
            reopened.store.put_rule(key, {"enabled": False}, expected_version=1)
    assert oversized_configuration(reopened, kind) is None


@pytest.mark.asyncio
@pytest.mark.parametrize("imported", [False, True])
async def test_disabled_source_rejects_wide_json_and_archives_legacy_grants(setup, imported):
    from services.reference_graph.operations import oversized_configuration
    from services.reference_graph.store import RevisionConflict
    from tests.test_reference_graph_queries import snapshot

    service, ctx = setup
    try:
        entry, _ = await service.resolve(ctx, "status")
        assert await entry.engine.reconcile()
        w = entry.workspace
        config = {"include": ["x"] * 250000}
        data = dict(id="wide", enabled=False, config=config, expected_version=0)
        if imported:
            data.update(kind="source", reauthorize=True)
        with pytest.raises(GraphResponseTooLarge):
            await service.execute(ctx, "import_config" if imported else "set_source", data)
        assert w.set_source("external:wide", {}, expected_version=0) == 1
        old = snapshot(w.queries(), "initial")
        with w.store._connect(write=True) as db:
            db.execute(
                "UPDATE sources SET version=2,config=?,enabled=0 WHERE provider='external:wide'",
                (json.dumps(config),),
            )
        receipt = oversized_configuration(w, "source")
        assert receipt["version"] == 2
        oversized_configuration(w, "source", quarantine=receipt)
        assert w.set_source("external:wide", {}, expected_version=0) == 3
        with pytest.raises(RevisionConflict):
            w.queries().diff(old, snapshot(w.queries(), "new"))
    finally:
        await service.aclose()


@pytest.mark.asyncio
async def test_diff_and_impact_charge_repeated_metadata(setup, monkeypatch):
    service, ctx = setup
    try:
        entry, _ = await service.resolve(ctx, "status")
        assert await entry.engine.reconcile()
        store = entry.workspace.store
        queries = entry.workspace.queries()
        monkeypatch.setattr(response_budget, "MAX_PAGE_BYTES", 8192)

        def capture(name):
            return queries.snapshot(name=name, limit=30)["snapshot"]["id"]

        a = capture("\x01" * 400)
        store.put_declaration("a" * 800, "root", Edge("mid", "manual"), expected_version=0)
        b = capture("\x01" * 400)
        for mode in ("evidence", "logical"):
            change = queries.diff(a, b, comparison=mode)
            assert len(change["changes"]) == 1
            assert all(change[side]["name_omitted"] for side in ("before", "after"))
        for i in range(12):
            store.put_declaration(f"x{i:02}", "mid", Edge("leaf", "manual"), expected_version=0)
        options = dict(node="root", direction="outgoing", limit=12)
        edges = []
        for _ in range(15):
            page = (await service.execute(ctx, "impact", options))["data"]
            edges.extend(page["edges"])
            if not page["next_cursor"]:
                break
            options["cursor"] = page["next_cursor"]
        assert not page["next_cursor"]
        assert len(edges) == len({e["id"] for e in edges}) == 13
        assert all(e["via"] == edges[0]["id"] for e in edges[1:])
    finally:
        await service.aclose()


@pytest.mark.asyncio
async def test_large_parent_and_child_can_share_a_single_impact_row(setup, monkeypatch):
    service, ctx = setup
    try:
        entry, _ = await service.resolve(ctx, "status")
        assert await entry.engine.reconcile()
        store = entry.workspace.store
        monkeypatch.setattr(response_budget, "MAX_PAGE_BYTES", 8192)
        store.put_declaration("a" * 1200, "root", Edge("mid", "manual"), expected_version=0)
        store.put_declaration("b" * 1200, "mid", Edge("leaf", "manual"), expected_version=0)
        options = dict(node="root", direction="outgoing", limit=1)
        edges = []
        for _ in range(6):
            page = (await service.execute(ctx, "impact", options))["data"]
            edges.extend(page["edges"])
            if not page["next_cursor"]:
                break
            options["cursor"] = page["next_cursor"]
        assert not page["next_cursor"] and len(edges) == 2
        assert edges[1]["via"] == edges[0]["id"]
    finally:
        await service.aclose()


@pytest.mark.asyncio
async def test_diff_can_resume_past_unchanged_large_declaration_id(setup, monkeypatch):
    service, ctx = setup
    try:
        entry, _ = await service.resolve(ctx, "status")
        assert await entry.engine.reconcile()
        store = entry.workspace.store
        queries = entry.workspace.queries()
        store.put_declaration("a" * 1200, "root", Edge("mid", "manual"), expected_version=0)
        store.put_declaration("z", "root", Edge("tail", "manual"), expected_version=0)
        before = queries.snapshot(name="before")["snapshot"]["id"]
        store.put_declaration("z", "root", Edge("other", "manual"), expected_version=1)
        after = queries.snapshot(name="after")["snapshot"]["id"]
        monkeypatch.setattr(response_budget, "MAX_PAGE_BYTES", 8192)
        for comparison in ("logical", "evidence"):
            options = dict(before=before, after=after, comparison=comparison, limit=1)
            page = (await service.execute(ctx, "diff", options))["data"]
            assert page["changes"] == [] and page["next_cursor"]
            tail = (await service.execute(ctx, "diff", dict(options, cursor=page["next_cursor"])))[
                "data"
            ]
            assert tail["changes"] and not tail["next_cursor"]
    finally:
        await service.aclose()


@pytest.mark.asyncio
async def test_provider_node_budget_preserves_authoritative_rule_receipt(
    setup, tmp_path, monkeypatch
):
    service, ctx = setup
    try:
        entry, _ = await service.resolve(ctx, "status")
        assert await entry.engine.reconcile()
        w = entry.workspace
        root = tmp_path / "external"
        root.mkdir()
        monkeypatch.setenv("UNITY_MCP_REFERENCE_GRAPH_LOCAL_ROOTS", json.dumps([str(root)]))
        with w.store._connect(write=True) as db:
            db.executemany(
                "INSERT INTO sources VALUES (?,1,1,?)",
                (
                    (f"external:{i:05}", json.dumps({"root": str(root), "include": ["*.json"]}))
                    for i in range(100)
                ),
            )
        monkeypatch.setattr(response_budget, "MAX_RESPONSE_NODES", 6000)
        reply = await service.execute(
            ctx, "set_rule", dict(id="test", config={"enabled": False}, expected_version=0)
        )
        assert reply["success"] and reply["data"]["version"] == 1
        assert reply["data"]["graph_status"]["providers"]["external_summary"]["details_omitted"]
        assert w.store.rules()[0]["version"] == 1
    finally:
        await service.aclose()


@pytest.mark.asyncio
async def test_active_source_reserves_its_later_scan_status(setup, tmp_path, monkeypatch):
    from services.reference_graph.operations import oversized_configuration
    from services.reference_graph.store import GraphStore
    from services.reference_graph.workspace import GraphWorkspace

    service, ctx = setup
    try:
        entry, _ = await service.resolve(ctx, "status")
        assert await entry.engine.reconcile()
        w = entry.workspace
        root = tmp_path / "external"
        root.mkdir()
        monkeypatch.setenv("UNITY_MCP_REFERENCE_GRAPH_LOCAL_ROOTS", json.dumps([str(root)]))
        conf = {"root": str(root), "include": ["*.json"]}
        monkeypatch.setattr(response_budget, "MAX_PAGE_BYTES", 8192)
        largest = (response_budget.source_identity_capacity() - 512) // 6 - 10
        too_long = "x" * (largest + 1)
        params = {"config": conf, "expected_version": 0}
        with pytest.raises(GraphResponseTooLarge):
            await service.execute(ctx, "set_source", dict(id=too_long, **params))
        with w.store._connect(write=True) as db:
            db.execute(
                "INSERT INTO sources VALUES (?,1,1,?)", ("external:" + too_long, json.dumps(conf))
            )
        receipt = oversized_configuration(w, "source")
        assert receipt["id_bytes"] == len(too_long) + 9
        oversized_configuration(w, "source", quarantine=receipt)
        accepted = "x" * largest
        await service.execute(ctx, "set_source", dict(id=accepted, **params))
        assert await entry.engine.reconcile()
        assert (await service.execute(ctx, "status", {}))["success"]
        exported = await service.execute(ctx, "export_config", {"kind": "source", "limit": 1})
        assert exported["data"]["items"][0]["id"] == accepted
        fresh = GraphWorkspace(GraphStore(w.store.path, w.store.scope))
        assert (
            fresh.provider_status(bounded=True)["external:" + accepted]["state"]
            == "verified_at_scan"
        )
        other = "y" * largest
        assert (await service.execute(ctx, "set_source", dict(id=other, **params)))["success"]
        assert await entry.engine.reconcile()
        status = (await service.execute(ctx, "status", {}))["data"]["graph_status"]
        assert not status["current"] and status["providers"]["external_summary"]["details_omitted"]
        assert (await service.execute(ctx, "export_config", dict(kind="source", limit=1)))["data"][
            "items"
        ][0]["id"] == accepted
        with w.store._connect(write=True) as db:
            progress = w.progress()
            failures = {"external:" + str(i) + accepted: "error" for i in range(15)}
            w._set(db, "progress", {**progress, "external_errors": failures})
        reduced = (await service.execute(ctx, "status", {}))["data"]["graph_status"]["progress"]
        assert reduced["external_errors_omitted"] and reduced["external_error_count"] == 15
        assert w.progress()["external_errors"] == failures
        result = await service.execute(
            ctx, "set_rule", dict(id="proof", config={"enabled": False}, expected_version=0)
        )
        assert result["success"]
        reopened = GraphWorkspace(GraphStore(w.store.path, w.store.scope))
        assert reopened.store.rules()[0]["version"] == 1
        assert reopened.provider_status(bounded=True)["external_summary"]["details_omitted"]
        response = await service.execute(
            ctx, "set_source", dict(id=other, config=conf, enabled=False, expected_version=1)
        )
        assert response["success"]
        assert "external_summary" not in reopened.provider_status(bounded=True)
        with w.store._connect(write=True) as db:
            w._set(db, "progress", progress)
        assert await entry.engine.reconcile()
        service._validate_checked_sources(w, w.provider_status(bounded=True), w.store.revision())
    finally:
        await service.aclose()


@pytest.mark.asyncio
async def test_old_diff_does_not_charge_unrelated_later_sources(setup, tmp_path, monkeypatch):
    service, ctx = setup
    try:
        entry, _ = await service.resolve(ctx, "status")
        assert await entry.engine.reconcile()
        shots = [
            (await service.execute(ctx, "snapshot", {"name": str(i)}))["data"]["snapshot"]["id"]
            for i in range(2)
        ]
        folder = tmp_path / "external"
        folder.mkdir()
        monkeypatch.setenv("UNITY_MCP_REFERENCE_GRAPH_LOCAL_ROOTS", json.dumps([str(folder)]))
        monkeypatch.setattr(response_budget, "MAX_PAGE_BYTES", 8192)
        for k in "xyz":
            result = await service.execute(
                ctx,
                "set_source",
                dict(
                    id=k * 587,
                    enabled=True,
                    expected_version=0,
                    config={"root": str(folder), "include": ["*.json"]},
                ),
            )
            assert result["success"] and await entry.engine.reconcile()
        result = await service.execute(ctx, "diff", dict(before=shots[0], after=shots[1], limit=1))
        assert (
            result["success"]
            and not result["data"]["changes"]
            and not result["data"]["next_cursor"]
        )
    finally:
        await service.aclose()

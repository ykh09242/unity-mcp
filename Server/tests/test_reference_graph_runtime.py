"""Runtime evidence stays scoped, replayable and distinct from static proof."""

from tests.lifecycle import FixtureProgress
from tests.timing import await_signal

import asyncio
import json
from types import SimpleNamespace

import pytest

from core.config import config
from services.reference_graph.service import ReferenceGraphService
from services.reference_graph.queries import GraphQueries
from services.reference_graph.operations import cleanup
from services.tools.manage_reference_graph import manage_reference_graph

from services.reference_graph.runtime import RuntimeObservations
from services.reference_graph.store import Edge, GraphScope, GraphStore, RevisionConflict
from services.reference_graph.workspace import GraphWorkspace


@pytest.fixture
def capture(tmp_path):
    workspace = GraphWorkspace(GraphStore.open(tmp_path, GraphScope("user", "editor", "project")))
    runtime = RuntimeObservations(workspace)
    identity = runtime.begin()["id"]
    return workspace, runtime, identity


def event(seq=1, kind="acquire", handle="handle"):
    return {
        "sequence": seq,
        "kind": kind,
        "scheme": "resources",
        "key": "dynamic/key",
        "handle": handle,
        "owner_path": "Assets/Scripts/Loader.cs",
        "target_guid": "a" * 32,
        "target_path": "Assets/Resources/Dynamic.asset",
        "utc_ticks": 123,
    }


def page(events, offset=100, state="active"):
    return {
        "events": events,
        "next_offset": offset,
        "state": state,
        "count": len(events),
        "error": None,
        "build": {"revision": "build"},
        "runtime_session": "play",
        "playing": True,
    }


def test_runtime_replay_is_idempotent_and_tokens_never_leave_status(capture):
    workspace, runtime, identity = capture
    token = runtime.native(identity)["token"]
    runtime.ingest(identity, 0, page([event()]))
    runtime.ingest(identity, 0, page([event()]))
    restored = RuntimeObservations(GraphWorkspace(workspace.store))
    assert restored.status(identity)["events"] == 1
    assert token not in str(restored.status(identity))
    result = workspace.store.query("asset:" + "a" * 32, direction="incoming")
    assert result["edges"][0]["confidence"] == "runtime_observed"
    assert result["edges"][0]["provider"] == "runtime:" + identity


def test_native_storage_stop_reason_and_limits_survive_without_credentials(capture):
    workspace, runtime, identity = capture
    token = runtime.native(identity)["token"]
    observed = page([event()], state="storage_limit")
    limits = {
        "stop_reason": "max_capture_bytes",
        "max_capture_bytes": 64 * 1024 * 1024,
        "max_total_bytes": 512 * 1024 * 1024,
        "max_record_bytes": 1024 * 1024,
        "max_capture_count": 256,
        "pending_count": 0,
        "pending_bytes": 0,
        "storage_waiting": False,
        "unwritten_count": 17,
    }
    observed.update(limits, capture_id=token, token=token)
    runtime.ingest(identity, 0, observed)
    restored = RuntimeObservations(GraphWorkspace(workspace.store)).status(identity)
    assert restored["state"] == "storage_limit"
    assert all(restored["metadata"][key] == value for key, value in limits.items())
    assert token not in json.dumps(restored)


def test_native_pending_backpressure_metrics_remain_visible_and_private(capture):
    _, runtime, identity = capture
    token = runtime.native(identity)["token"]
    observed = page([], offset=0)
    metrics = {
        "pending_count": 2,
        "pending_bytes": 501,
        "storage_waiting": True,
        "unwritten_count": 0,
    }
    observed.update(metrics, capture_id=token, token=token)
    runtime.ingest(identity, 0, observed)
    status = runtime.status(identity)
    assert status["state"] == "active"
    assert all(status["metadata"][key] == value for key, value in metrics.items())
    assert token not in json.dumps(status)


def test_runtime_handles_keep_pairing_and_unmatched_release(capture):
    _, runtime, identity = capture
    runtime.ingest(
        identity,
        0,
        page([event(), event(2, "release"), event(3, "release"), event(4, "acquire", "retained")]),
    )
    result = runtime.handles(identity)
    assert [row["balance"] for row in result["handles"]] == [-1, 1]
    assert result["not_a_leak_proof"] is True
    assert result["handles"][0]["unmatched_releases"] == 1


def test_runtime_pages_are_scope_bound_and_release_preserves_authored_edges(capture, tmp_path):
    workspace, runtime, identity = capture
    other = RuntimeObservations(
        GraphWorkspace(GraphStore.open(tmp_path, GraphScope("other", "editor", "project")))
    )
    with pytest.raises(ValueError):
        other.native(identity)
    workspace.store.put_declaration(
        "manual", "owner", Edge("target", "declared"), expected_version=0
    )
    runtime.ingest(identity, 0, page([event()], state="stopped"))
    assert runtime.release(identity)
    assert workspace.store.declarations()[0]["version"] == 1
    assert not workspace.store.query("asset:" + "a" * 32, direction="incoming")["edges"]


def test_runtime_policy_is_rechecked_for_historical_delivery(capture):
    workspace, runtime, identity = capture
    runtime.ingest(identity, 0, page([event()]))
    workspace.set_policy({"exclude": ["Assets/Resources/**"]}, expected_version=0)
    with pytest.raises(RevisionConflict):
        runtime.events(identity)
    with pytest.raises(RevisionConflict):
        runtime.handles(identity)


def test_runtime_release_removes_only_its_owner_exclusions_after_reopen(capture, tmp_path):
    workspace, runtime, identity = capture
    other = runtime.begin()["id"]
    for capture_id in (identity, other):
        runtime.ingest(capture_id, 0, page([event()]))
    workspace.store.put_declaration(
        "manual", "owner", Edge("target", "declared"), expected_version=0
    )
    workspace.set_policy({"exclude": ["Assets/Scripts/**"]}, expected_version=0)
    with workspace.store._connect(write=True) as db:
        db.execute(
            "INSERT INTO graph_excluded_nodes VALUES ('asset:excluded','Assets/Scripts/Data.asset')"
        )
        assert (
            db.execute(
                "SELECT path FROM graph_excluded_nodes WHERE id=?", (f"runtime:{identity}:1",)
            ).fetchone()[0]
            == "Assets/Scripts/Loader.cs"
        )
    assert runtime.release(identity)
    for _ in range(20):
        if not cleanup(workspace, before=0, limit=2)["more"]:
            break
    reopened = GraphWorkspace(GraphStore.open(tmp_path, workspace.store.scope))
    with reopened.store._connect() as db:
        excluded = {row[0] for row in db.execute("SELECT id FROM graph_excluded_nodes")}
    assert f"runtime:{identity}:1" not in excluded
    assert f"runtime:{other}:1" in excluded
    assert "asset:excluded" in excluded
    assert reopened.store.declarations()[0]["version"] == 1


def test_changed_runtime_session_cannot_be_silently_joined(capture):
    _, runtime, identity = capture
    runtime.ingest(identity, 0, page([event()]))
    changed = page([event(2)], offset=200)
    changed["runtime_session"] = "another-play"
    with pytest.raises(RevisionConflict):
        runtime.ingest(identity, 100, changed)


def test_runtime_continuations_preserve_large_sessions(capture):
    _, runtime, identity = capture
    for start in range(0, 3000, 100):
        runtime.ingest(
            identity,
            start,
            page([event(i + 1, "load", "") for i in range(start, start + 100)], offset=start + 100),
        )
    after, total = 0, 0
    progress = FixtureProgress(3000 + 32, "runtime events fixture")
    while True:
        progress.step(after)
        result = runtime.events(identity, after=after, limit=137)
        total += len(result["events"])
        if result["next_after"] is None:
            break
        assert result["next_after"] > after, "runtime continuation did not advance"
        after = result["next_after"]
    assert total == 3000


def test_runtime_large_record_pages_preserve_every_sequence(capture):
    from services.reference_graph.response_budget import require_response

    # Given individually native-deliverable records exceeding one response together.
    _, runtime, identity = capture
    from services.reference_graph.storage_budget import StorageBudgetError

    for i in range(1, 21):
        for attempt in range(20):
            try:
                runtime.ingest(
                    identity,
                    i - 1,
                    page([{**event(i, "load", ""), "key": "x" * (900 * 1024)}], offset=i),
                )
                break
            except StorageBudgetError:
                if attempt == 19:
                    raise
    # When traversing default pages, byte admission must shorten each page.
    sequences, after = [], 0
    for _ in range(21):
        result = runtime.events(identity, after=after)
        require_response(result)
        sequences.extend(row["sequence"] for row in result["events"])
        if result["next_after"] is None:
            break
        assert result["next_after"] > after
        after = result["next_after"]
    # Then no supported record disappears or repeats.
    assert sequences == list(range(1, 21))


def test_runtime_individually_undeliverable_record_is_explicit(capture, monkeypatch):
    from services.reference_graph import response_budget
    from services.reference_graph.response_budget import GraphResponseTooLarge

    _, runtime, identity = capture
    runtime.ingest(identity, 0, page([{**event(1, "load", ""), "key": "x" * 2000}]))
    monkeypatch.setattr(response_budget, "MAX_PAGE_BYTES", 1024)
    with pytest.raises(GraphResponseTooLarge, match="individual item"):
        runtime.events(identity)


@pytest.mark.parametrize("guid", ["invalid", "", "A" * 32])
def test_unresolved_runtime_target_does_not_claim_observed_asset(capture, guid):
    workspace, runtime, identity = capture
    runtime.ingest(identity, 0, page([{**event(), "target_guid": guid}]))
    result = workspace.store.query("runtime:" + identity + ":1")
    assert result["edges"][0]["confidence"] == "runtime_unresolved"


@pytest.mark.parametrize("path", ["Assets/../private", "Assets//file", "Assets/Hidden/file"])
def test_disallowed_observations_do_not_create_edges_or_handles(capture, path):
    workspace, runtime, identity = capture
    workspace.set_policy({"exclude": ["Assets/Hidden/**"]}, expected_version=0)
    runtime.ingest(identity, 0, page([{**event(), "owner_path": path}]))
    assert runtime.status(identity)["events"] == 0
    assert not runtime.handles(identity)["handles"]
    assert not workspace.store.query("asset:" + "a" * 32, direction="incoming")["edges"]
    runtime.ingest(identity, 100, page([event(2)], offset=200))
    assert runtime.status(identity)["events"] == 1


def test_out_of_order_runtime_page_is_atomic(capture):
    _, runtime, identity = capture
    with pytest.raises(ValueError):
        runtime.ingest(identity, 0, page([event(), event(3)]))
    assert runtime.status(identity)["events"] == 0
    assert runtime.native(identity)["offset"] == 0


def test_snapshot_history_rechecks_runtime_policy_and_source_release(capture, tmp_path):
    workspace, runtime, identity = capture
    runtime.ingest(identity, 0, page([event()]))
    queries = GraphQueries(workspace.store)
    before = queries.snapshot(name="before")["snapshot"]["id"]
    after = queries.snapshot(name="after")["snapshot"]["id"]
    delta = queries.diff(before, after)
    assert not delta["changes"] and delta["_history_access"]
    service = ReferenceGraphService(tmp_path)
    workspace.set_policy({"exclude": ["Assets/Resources/**"]}, expected_version=0)
    with pytest.raises(RevisionConflict, match="excluded"):
        service._validate_exploration(workspace, queries.diff(before, after))
    runtime.release(identity)
    with pytest.raises(RevisionConflict):
        queries.diff(before, after)


def test_rule_changes_and_static_rebuild_preserve_runtime_evidence(capture):
    workspace, runtime, identity = capture
    runtime.ingest(identity, 0, page([event()]))
    workspace.store.put_rule("custom", {"enabled": False}, expected_version=0)
    assert not workspace.store.query("runtime:" + identity + ":1")["edges"][0]["stale"]
    runtime.ingest(identity, 100, page([event(2, "release")], offset=200))
    workspace.store.rebuild()
    assert runtime.status(identity)["events"] == 2
    assert not workspace.store.query("runtime:" + identity + ":1")["edges"][0]["stale"]
    assert not workspace.store.pending()


class Native:
    def __init__(self):
        self.captures = {}
        self.block = False
        self.reading = asyncio.Event()
        self.identity = "editor"

    async def __call__(self, instance, params):
        result = {
            "instance_id": self.identity + instance,
            "project_id": "project",
            "epoch": "epoch",
            "revision": 0,
            "ignore_state": "available",
            "ignore_revision": 0,
        }
        action = params["action"]
        if action == "ignore_rules":
            result.update(snapshot="ignore", files=[], next_offset=None)
        elif action == "inventory":
            result.update(snapshot="inventory", assets=[], next_offset=None)
        elif action == "changes":
            result.update(requires_census=False, changes=[], next_after=0, has_more=False)
        elif action == "runtime_start":
            result.update(self.captures.setdefault(params["token"], page([], offset=0)))
        elif action == "runtime_stop":
            self.captures[params["token"]]["state"] = "stopped"
        elif action == "runtime_read":
            self.reading.set()
            if self.block:
                await asyncio.Future()
            capture = self.captures[params["token"]]
            result.update(capture)
            result["events"] = capture["events"][
                params["offset"] : params["offset"] + params["page_size"]
            ]
            result["next_offset"] = params["offset"] + len(result["events"])
            result["has_more"] = result["next_offset"] < len(capture["events"])
        elif action == "runtime_release":
            self.captures.pop(params["token"], None)
        return result


class Context:
    def __init__(self, service):
        self.instance = "one"
        self.fastmcp = SimpleNamespace(_reference_graph_service=service)

    async def get_state(self, name):
        return self.instance if name == "unity_instance" else None


@pytest.mark.asyncio
async def test_runtime_tool_pages_stop_and_scope_separation(tmp_path, monkeypatch):
    monkeypatch.setattr(config, "http_remote_hosted", False)
    native = Native()
    service = ReferenceGraphService(tmp_path, send=native)
    wakes = []
    monkeypatch.setattr(service, "start", lambda *_, **options: wakes.append(options["wake"]))
    ctx = Context(service)

    async def call(action, **options):
        result = await manage_reference_graph(ctx, action, options)
        assert result["success"], result
        assert result["data"]["historical"] and not result["data"]["graph_status"]["current"]
        assert all(token not in json.dumps(result) for token in native.captures)
        return result["data"]

    try:
        identity = (await call("runtime_start"))["capture"]["id"]
        token = next(iter(native.captures))
        native.captures[token] = page([event(), event(2, "release")], offset=2)
        first = await call("runtime_poll", id=identity, limit=1)
        assert first["has_more"] and first["capture"]["events"] == 1
        final = await call("runtime_stop", id=identity, limit=1)
        assert not final["has_more"] and final["capture"]["state"] == "stopped"
        assert (await call("runtime_handles", id=identity))["handles"][0]["balance"] == 0
        assert len((await call("runtime_events", id=identity))["events"]) == 2
        assert len((await call("runtime_sessions"))["captures"]) == 1
        assert not any(wakes)
        ctx.instance = "another"
        assert not (await manage_reference_graph(ctx, "runtime_status", {"id": identity}))[
            "success"
        ]
        ctx.instance = "one"
        assert (await call("runtime_release", id=identity))["released"]
        assert not native.captures
    finally:
        await service.aclose()


@pytest.mark.asyncio
async def test_cancelled_poll_keeps_durable_cursor_for_retry(tmp_path, monkeypatch):
    monkeypatch.setattr(config, "http_remote_hosted", False)
    native = Native()
    service = ReferenceGraphService(tmp_path, send=native)
    monkeypatch.setattr(service, "start", lambda *_, **__: None)
    ctx = Context(service)
    try:
        started = await service.execute(ctx, "runtime_start", {})
        identity = started["data"]["capture"]["id"]
        token = next(iter(native.captures))
        native.captures[token] = page([event()], offset=1)
        native.block = True
        pending = asyncio.create_task(service.execute(ctx, "runtime_poll", {"id": identity}))
        await await_signal(native.reading, "native.reading")
        pending.cancel()
        with pytest.raises(asyncio.CancelledError):
            await pending
        assert (await service.execute(ctx, "runtime_status", {"id": identity}))["data"]["capture"][
            "offset"
        ] == 0
        native.block = False
        resumed = await service.execute(ctx, "runtime_poll", {"id": identity})
        assert resumed["data"]["capture"]["events"] == 1
    finally:
        await service.aclose()


def test_lookahead_does_not_authorize_or_block_a_returned_handle(capture):
    workspace, runtime, identity = capture
    runtime.ingest(
        identity,
        0,
        page([event(1, handle="a"), {**event(2, handle="b"), "owner_path": "Assets/Hidden.cs"}]),
    )
    workspace.set_policy({"exclude": ["Assets/Hidden.cs"]}, expected_version=0)
    first = runtime.handles(identity, limit=1)
    assert [r["handle"] for r in first["handles"]] == ["a"]
    assert first["next_after"] == "a"
    with pytest.raises(RevisionConflict):
        runtime.handles(identity, after=first["next_after"], limit=1)


def test_empty_runtime_does_not_rebuild_the_key_catalog(capture, monkeypatch):
    workspace, runtime, identity = capture
    assert workspace.acquire("worker")
    workspace.finish_admission("worker")
    original = workspace._catalog_rows
    seen = []

    def rows(connection):
        seen.append(True)
        yield from original(connection)

    monkeypatch.setattr(GraphWorkspace, "_catalog_rows", staticmethod(rows))
    runtime.ingest(identity, 0, page([], offset=0))
    assert runtime.events(identity)["events"] == []
    assert runtime.handles(identity)["handles"] == []
    asset = dict(
        guid="a" * 32,
        path="Assets/Renamed.prefab",
        keys=[dict(scheme="resources", value="renamed")],
    )
    workspace.record_page("worker", [asset], {}, "scan")
    workspace.finish_admission("worker")
    assert not seen
    runtime.ingest(identity, 0, page([event()]))
    workspace.clear_caches()
    seen.clear()
    assert runtime.events(identity, after=1)["events"] == []
    assert runtime.handles(identity, after="handle")["handles"] == []
    assert not seen
    assert runtime.events(identity)["events"] == [event()]
    assert seen
    workspace.set_ignore_rules("worker", [], {})
    workspace.finish_admission("worker")
    seen.clear()
    workspace.record_page("worker", [{**asset, "path": "Assets/Moved.prefab"}], {}, "scan")
    assert not workspace.set_ignore_rules("worker", [], {})
    with workspace.store._connect() as db:
        assert not db.execute("SELECT ready FROM graph_admission").fetchone()[0]
    workspace.finish_admission("worker")
    assert seen


@pytest.mark.parametrize("state", ["stopped", "interrupted", "storage_backpressure"])
def test_final_runtime_state_survives_stale_page_and_accepts_queued_events(capture, state):
    workspace, runtime, identity = capture
    stopped = {**page([], 0, state), "stop_reason": "stopped_by_user", "has_more": True}
    runtime.ingest(identity, 0, stopped)
    runtime.ingest(identity, 0, page([], 0))
    runtime.ingest(identity, 0, page([event()], 100))
    actual = RuntimeObservations(GraphWorkspace(workspace.store)).status(identity)
    assert actual["state"] == state and actual["metadata"]["stop_reason"] == "stopped_by_user"
    assert (actual["events"], actual["offset"]) == (1, 100)


def test_terminal_page_can_arrive_after_identical_nonterminal_events(capture):
    workspace, runtime, identity = capture
    runtime.ingest(identity, 0, page([event()]))
    replay = RuntimeObservations(GraphWorkspace(workspace.store))
    replay.ingest(identity, 0, {**page([event()], state="stopped"), "stop_reason": "manual"})
    actual = runtime.status(identity)
    assert (
        actual["events"],
        actual["offset"],
        actual["state"],
        actual["metadata"]["stop_reason"],
    ) == (1, 100, "stopped", "manual")

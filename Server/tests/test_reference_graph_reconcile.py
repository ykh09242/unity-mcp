"""Exercise durable reconciliation against the native paging protocol."""

from tests.timing import await_signal, watchdog_timeout
from tests.test_reference_graph_service import setup as service_setup

import asyncio
from contextlib import contextmanager
import base64
import hashlib
import json
import threading
import time
import weakref

import pytest

from services.reference_graph.reconcile import Reconciler, drained_thread
from services.reference_graph.analysis import ANALYSIS_VERSION
from services.reference_graph.store import GraphScope, GraphStore, RevisionConflict, _hash
from services.reference_graph.workspace import GraphWorkspace


@pytest.mark.asyncio
@pytest.mark.parametrize("cancel", [False, True])
async def test_ignore_rule_cache_clear_keeps_loop_responsive_and_drains_owner(
    setup, monkeypatch, cancel
):
    _, workspace, editor, engine = setup
    assert workspace.acquire(engine.worker)
    reader_entered = threading.Event()
    release_reader = threading.Event()
    reader_expired = threading.Event()
    clear_entered = asyncio.Event()
    loop = asyncio.get_running_loop()
    original_clear = workspace.clear_caches

    def hold_catalog_reader():
        with workspace._key_cache_lock:
            reader_entered.set()
            if not release_reader.wait(watchdog_timeout(5)):
                reader_expired.set()

    def observe_clear():
        loop.call_soon_threadsafe(clear_entered.set)
        original_clear()

    monkeypatch.setattr(workspace, "clear_caches", observe_clear)
    reader = asyncio.create_task(drained_thread(hold_catalog_reader))
    clearing = None
    try:
        assert await asyncio.to_thread(reader_entered.wait, watchdog_timeout())
        clearing = asyncio.create_task(engine._ignore_rules(await editor("status")))
        await await_signal(clear_entered, "ignore cache clear", producers=(clearing,))
        assert not reader_expired.is_set(), "cache lock blocked the event loop"
        if cancel:
            clearing.cancel()
            await asyncio.sleep(0)
            assert not clearing.done(), "cancelled cleanup must retain its blocked worker"
        release_reader.set()
        await reader
        if cancel:
            with pytest.raises(asyncio.CancelledError):
                await clearing
        else:
            assert await clearing == "ignore-0"
    finally:
        release_reader.set()
        await asyncio.gather(reader, *([clearing] if clearing else []), return_exceptions=True)
        workspace.release(engine.worker)


@pytest.mark.asyncio
@pytest.mark.parametrize("reopen", [False, True])
async def test_catalog_key_changes_only_reanalyze_matching_lookups(setup, reopen):
    store, workspace, editor, engine = setup
    exact = editor.add(
        1, "Assets/Exact.cs", 'class E { void M() { UnityEngine.Resources.Load("Dir/Leaf"); } }'
    )
    subtree = editor.add(
        2, "Assets/Tree.cs", 'class T { void M() { UnityEngine.Resources.LoadAll("dir"); } }'
    )
    other = editor.add(
        3, "Assets/Other.cs", 'class U { void M() { UnityEngine.Resources.Load("Other"); } }'
    )
    assert await engine.reconcile()

    def generations():
        with store._connect() as db:
            return dict(
                db.execute("SELECT owner,generation FROM observations WHERE provider='code'")
            )

    initial = generations()
    if reopen:
        store = GraphStore(store.path, store.scope)
        workspace = GraphWorkspace(store)
        engine = Reconciler(workspace, editor, allowed)
    editor.add(4, "Assets/Icon.png")
    assert await engine.reconcile()
    assert generations() == initial

    path = "Assets/Resources/Dir/Leaf.prefab"
    target = editor.add(5, path, keys=[{"scheme": "resources", "value": "DIR/leaf"}])
    assert workspace.acquire("journal")
    workspace.record_page("journal", [editor.assets[target[6:]]], workspace.progress(), "journal")
    workspace.release("journal")
    states = workspace.document_manifest()
    assert [states[owner]["state"] for owner in (exact, subtree, other)] == [
        "pending",
        "pending",
        "ready",
    ]
    assert await engine.reconcile()
    assert generations()[other] == initial[other]
    assert all(
        {edge["target"] for edge in store.query(owner)["edges"]} == {target}
        for owner in (exact, subtree)
    )

    editor.add(5, path, keys=[{"scheme": "resources", "value": "Other"}])
    assert await engine.reconcile()
    assert all(store.query(owner)["edges"] == [] for owner in (exact, subtree))
    assert {edge["target"] for edge in store.query(other)["edges"]} == {target}
    before_removal = generations()
    del editor.assets[target[6:]]
    editor.event(path, deleted=True)
    assert await engine.reconcile()
    assert store.query(other)["edges"] == []
    assert all(generations()[owner] == before_removal[owner] for owner in (exact, subtree))


@pytest.mark.asyncio
@pytest.mark.parametrize("separate", [False, True])
async def test_inherited_receiver_rebinds_after_base_field_edit(setup, separate):
    store, workspace, editor, engine = setup
    for number, key in enumerate(("Spurious", "Actual"), 1):
        editor.add(
            number, f"Assets/Resources/{key}.prefab", keys=[{"scheme": "resources", "value": key}]
        )
    caller_code = """class Derived : Base { void Go() {
        Resources.Load("Spurious");
        UnityEngine.Resources.Load("Actual");
        global::UnityEngine.Resources.Load("Actual");
    } }"""
    caller = None
    for modifier, shadow in [("protected", True), ("private", False), ("protected", True)]:
        base_code = f"""class Provider {{ public void Load(string key) {{ }} }}
            class Base {{ {modifier} Provider Resources = new Provider(); }}"""
        if separate:
            editor.add(3, "Assets/Base.cs", base_code)
        if not separate or caller is None:
            caller = editor.add(
                4,
                "Assets/Derived.cs",
                "using UnityEngine;\n" + caller_code + ("" if separate else base_code),
            )
        assert await engine.reconcile()
        assert [
            edge["key"] for edge in sorted(store.query(caller)["edges"], key=lambda e: e["line"])
        ] == (["Actual", "Actual"] if shadow else ["Spurious", "Actual", "Actual"])
        assert [
            issue["reason"]
            for issue in workspace.diagnostics(caller)["issues"]
            if issue["reason"] == "unresolved_receiver"
        ] == (["unresolved_receiver"] if shadow else [])


@pytest.mark.asyncio
async def test_relative_namespace_import_rebinds_when_the_nearer_namespace_changes(setup):
    store, workspace, editor, engine = setup
    targets = {
        key: editor.add(
            i, f"Assets/Resources/{key}.prefab", keys=[{"scheme": "resources", "value": key}]
        )
        for i, key in enumerate(("Actual", "Spurious"), 1)
    }
    absolute = """namespace Util { public static class Assets {
        public static void Get(string k) { UnityEngine.Resources.Load("Spurious"); }
    } }"""
    relative = """namespace App.Util { public static class Assets {
        public static void Get(string k) { UnityEngine.Resources.Load(k); }
    } }"""
    editor.add(3, "Assets/Global.cs", absolute)
    editor.add(4, "Assets/Local.cs", relative)
    caller = editor.add(
        5,
        "Assets/Use.cs",
        """namespace App {
        using Util;
        class Use { void Go() {
            Assets.Get("Actual");
            App.Util.Assets.Get("Actual");
            global::Util.Assets.Get("Actual");
        } }
    }""",
    )
    for local, expected in [
        (relative, {4: "Actual", 5: "Actual", 6: "Spurious"}),
        ("namespace Other { }", {4: "Spurious", 6: "Spurious"}),
        ("namespace App.Util { }", {6: "Spurious"}),
        (relative, {4: "Actual", 5: "Actual", 6: "Spurious"}),
    ]:
        editor.add(4, "Assets/Local.cs", local)
        assert await engine.reconcile()
        edges = store.query(caller)["edges"]
        assert {edge["line"]: edge["target"] for edge in edges} == {
            line: targets[key] for line, key in expected.items()
        }


@pytest.mark.asyncio
async def test_load_all_reconciles_missing_excluded_and_mixed_folder_members(setup):
    store, workspace, editor, engine = setup
    workspace.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    owner = editor.add(
        1, "Assets/Loader.cs", 'class C { void M() { UnityEngine.Resources.LoadAll("Group"); } }'
    )
    assert await engine.reconcile()
    assert [issue["reason"] for issue in workspace.diagnostics(owner)["issues"]] == [
        "key_not_found"
    ]
    hidden = editor.add(
        2,
        "Assets/Private/Resources/Group/Leaf.prefab",
        keys=[{"scheme": "resources", "value": "Group/Leaf"}],
    )
    assert await engine.reconcile()
    assert not store.query(owner)["edges"] and not workspace.diagnostics(owner)["issues"]
    assert workspace.key_admission().resolve_detail("resources", "Group/", "all")[1] == "excluded"
    visible = editor.add(
        3,
        "Assets/Resources/Group/Visible.prefab",
        keys=[{"scheme": "resources", "value": "Group/Visible"}],
    )
    assert await engine.reconcile()
    assert [edge["target"] for edge in store.query(owner)["edges"]] == [visible]
    assert not workspace.diagnostics(owner)["issues"]
    workspace.set_policy({"exclude": []}, expected_version=1)
    assert await engine.reconcile()
    assert {edge["target"] for edge in store.query(owner)["edges"]} == {hidden, visible}


@pytest.mark.asyncio
async def test_excluded_catalog_key_replaces_missing_issue_until_removed(setup):
    _, workspace, editor, engine = setup
    workspace.set_policy({"exclude": ["Assets/Private/**"]}, expected_version=0)
    owner = editor.add(
        1, "Assets/Loader.cs", 'class C { void M() { UnityEngine.Resources.Load("Secret"); } }'
    )
    assert await engine.reconcile()
    assert workspace.diagnostics(owner)["issues"][0]["reason"] == "key_not_found"

    path = "Assets/Private/Secret.prefab"
    hidden = editor.add(2, path, keys=[{"scheme": "resources", "value": "secret"}])
    assert await engine.reconcile()
    assert workspace.diagnostics(owner)["issues"] == []
    del editor.assets[hidden[6:]]
    editor.event(path, deleted=True)
    assert await engine.reconcile()
    assert workspace.diagnostics(owner)["issues"][0]["reason"] == "key_not_found"


@pytest.mark.asyncio
async def test_addressables_lookup_follows_label_subobject_and_provider_changes(setup):
    store, workspace, editor, engine = setup
    owner = editor.add(
        1,
        "Assets/Loader.cs",
        'using UnityEngine.AddressableAssets; class C { void M() { Addressables.LoadAssetAsync<object>("Atlas[Hero]"); } }',
    )
    assert await engine.reconcile()
    assert workspace.diagnostics(owner)["issues"][0]["reason"] == "key_not_found"

    target = editor.add(2, "Assets/Target.asset")
    editor.assets[target[6:]]["addressables"] = "unavailable"
    assert not await engine.reconcile()
    assert workspace.diagnostics(owner)["issues"][0]["reason"] == "provider_unavailable"

    editor.add(2, "Assets/Target.asset", keys=[{"scheme": "addressables_label", "value": "Atlas"}])
    assert await engine.reconcile()
    assert [(edge["target"], edge["subobject"]) for edge in store.query(owner)["edges"]] == [
        (target, "Hero")
    ]
    exact = editor.add(
        3, "Assets/Exact.asset", keys=[{"scheme": "addressables", "value": "Atlas[Hero]"}]
    )
    assert await engine.reconcile()
    assert [(edge["target"], edge["subobject"]) for edge in store.query(owner)["edges"]] == [
        (exact, "")
    ]


@pytest.mark.asyncio
@pytest.mark.parametrize("cache_state", ["warm", "cleared", "reopened"])
async def test_partial_declaration_rebinding_refreshes_ready_callers(setup, cache_state):
    store, workspace, editor, engine = setup
    target = editor.add(
        1, "Assets/Resources/One.prefab", keys=[{"scheme": "resources", "value": "One"}]
    )
    caller = editor.add(
        2,
        "Assets/Caller.cs",
        'using static Lib; partial class C { void M() { Load("One"); } }',
    )
    library = editor.add(
        3,
        "Assets/Lib.cs",
        "class Lib { public static void Load(string key) { UnityEngine.Resources.Load(key); } }",
    )
    changed = editor.add(4, "Assets/Part.cs", "partial class C { }")
    assert await engine.reconcile()
    assert {edge["target"] for edge in store.query(caller)["edges"]} == {target}
    assert engine._analysis_cache[3].analyze(caller).dependencies == {library}
    assert workspace.diagnostics(caller)["issues"] == []

    if cache_state == "cleared":
        engine.clear_caches()
    elif cache_state == "reopened":
        store = GraphStore(store.path, store.scope)
        workspace = GraphWorkspace(store)
        engine = Reconciler(workspace, editor, allowed)
    # An inapplicable member shadows the imported method without binding the caller.
    editor.add(4, "Assets/Part.cs", "partial class C { void Load(int key) { } }")
    assert await engine.reconcile()

    assert store.query(caller)["edges"] == []
    diagnostics = workspace.diagnostics(caller)
    assert diagnostics["issues"] == [
        {"provider": "code", "call": "Load", "line": 1, "reason": "unsupported_call_binding"}
    ]
    assert [row["state"] for row in diagnostics["coverage"] if row["provider"] == "code"] == [
        "ready"
    ]
    assert workspace.document_manifest()[changed]["state"] == "ready"
    assert await engine.reconcile()
    assert store.query(caller)["edges"] == []
    assert workspace.diagnostics(caller)["issues"] == diagnostics["issues"]


@pytest.mark.asyncio
async def test_analysis_reuses_unchanged_facts_and_reloads_after_cache_eviction(setup, monkeypatch):
    store, workspace, editor, engine = setup
    # Keep every unrelated document while avoiding artificial census checkpoints;
    # continuation and interrupted-page recovery have dedicated tests below.
    editor.inventory_page_size = 256
    target = editor.add(
        1, "Assets/Resources/One.prefab", keys=[{"scheme": "resources", "value": "One"}]
    )
    caller = editor.add(
        2,
        "Assets/Caller.cs",
        "using UnityEngine; class C { void M() { Resources.Load(Keys.Value); } }",
    )
    keys = editor.add(3, "Assets/Keys.cs", 'class Keys { public const string Value = "One"; }')
    for number in range(4, 104):
        editor.add(
            number, f"Assets/T{number}.cs", f'class T{number} {{ const string Key = "unused"; }}'
        )
    assert await engine.reconcile()
    assert {edge["target"] for edge in store.query(caller)["edges"]} == {target}
    read = workspace.documents
    hydrated = []

    def capture(owners=None):
        result = read(owners)
        hydrated.extend(row["owner"] for row in result)
        return result

    monkeypatch.setattr(workspace, "documents", capture)
    editor.add(3, "Assets/Keys.cs", 'class Keys { public const string Value = "Missing"; }')
    editor.event("Assets/Keys.cs")
    assert await engine.reconcile()
    assert set(hydrated) <= {keys, caller}
    assert not store.query(caller)["edges"]
    engine.clear_caches()
    hydrated.clear()
    editor.add(3, "Assets/Keys.cs", 'class Keys { public const string Value = "One"; }')
    editor.event("Assets/Keys.cs")
    assert await engine.reconcile()
    assert len(set(hydrated)) == 102
    assert {edge["target"] for edge in store.query(caller)["edges"]} == {target}
    cached = weakref.ref(engine._analysis_cache[3])
    engine._analysis_used = time.monotonic() - 301
    assert await engine.reconcile()
    assert cached() is None


@pytest.mark.asyncio
@pytest.mark.parametrize("failed", [False, True])
async def test_tracked_poll_avoids_writes_until_native_work_is_due(setup, monkeypatch, failed):
    store, workspace, editor, engine = setup
    clock = [100.0]
    monkeypatch.setattr(time, "time", lambda: clock[0])
    guid = editor.add(1, "Assets/Retry.cs", "class Retry {}")[6:]
    if failed:
        editor.failed_sources.add(guid)
    assert await engine.reconcile(external_mode="tracked") is (not failed)
    before = workspace.progress()
    revision = store.status()["revision"]
    editor.failed_sources.clear()
    editor.calls.clear()
    connect = store._connect
    writes = []

    @contextmanager
    def counted(**kwargs):
        with connect(**kwargs) as connection:
            before_changes = connection.total_changes
            yield connection
            if kwargs.get("write"):
                writes.append(connection.total_changes - before_changes)

    clock[0] += 4
    with monkeypatch.context() as patch:
        patch.setattr(store, "_connect", counted)
        assert await engine.reconcile(external_mode="tracked") is (not failed)
    assert len(writes) <= 3, writes
    assert sum(writes) == 2  # Acquire and release the worker's durable lease.
    assert store.status()["revision"] == revision
    assert workspace.progress() == before
    assert workspace.state("retry_scan") is None
    actions = [action for action, _ in editor.calls]
    assert "changes" in actions and "ignore_rules" in actions
    assert "source" not in actions

    clock[0] += 1
    if failed:
        assert await engine.reconcile(external_mode="tracked")
        assert "source" in [action for action, _ in editor.calls]
        assert store.status()["queue_idle"]
        assert workspace.state("retry_scan") is None
    else:
        assert await engine.reconcile()  # Explicit full sync still publishes completion.
    assert workspace.progress()["completed_at"] == clock[0]


@pytest.mark.asyncio
async def test_idle_external_scan_batches_bookkeeping_and_reuses_catalog(
    setup, tmp_path, monkeypatch
):
    store, workspace, editor, engine = setup
    target = editor.add(
        1, "Assets/Resources/One.prefab", keys=[{"scheme": "resources", "value": "One"}]
    )
    root = tmp_path / "settings"
    root.mkdir()
    for index in range(16):
        (root / f"{index}.json").write_text('{"prefab":"One"}', encoding="utf-8")
    workspace.set_source(
        "external:fixture",
        {
            "root": str(root),
            "include": ["*.json"],
            "mappings": [{"field": "/prefab", "scheme": "resources"}],
        },
        expected_version=0,
    )
    assert await engine.reconcile()
    before = store.query(target, direction="incoming")
    writes = 0
    connect = store._connect

    @contextmanager
    def counted(**kwargs):
        nonlocal writes
        writes += int(kwargs.get("write", False))
        with connect(**kwargs) as connection:
            yield connection

    assert workspace.acquire(engine.worker)
    monkeypatch.setattr(store, "_connect", counted)
    monkeypatch.setattr(workspace, "catalog", lambda: pytest.fail("Unchanged catalog was reloaded"))
    try:
        await engine._external(force=False)
        assert writes <= 5
        assert store.query(target, direction="incoming") == before
    finally:
        workspace.release(engine.worker)


@pytest.mark.asyncio
async def test_external_repository_head_refreshes_provenance_without_reparsing(
    setup, tmp_path, monkeypatch
):
    from services.reference_graph.external import ExternalSource

    store, workspace, editor, engine = setup
    target = editor.add(
        1, "Assets/Resources/One.prefab", keys=[{"scheme": "resources", "value": "One"}]
    )
    root = tmp_path / "settings"
    (root / ".git").mkdir(parents=True)
    (root / ".git" / "HEAD").write_text("1" * 40)
    (root / "data.json").write_text('{"prefab":"One"}')
    workspace.set_source(
        "external:fixture",
        {
            "root": str(root),
            "include": ["*.json"],
            "git_revision": True,
            "mappings": [{"field": "/prefab", "scheme": "resources"}],
        },
        expected_version=0,
    )
    assert await engine.reconcile()
    before = store.query(target, direction="incoming")["edges"][0]
    assert before["provenance"]["repository"]["commit"] == "1" * 40
    (root / ".git" / "HEAD").write_text("2" * 40)
    monkeypatch.setattr(
        ExternalSource, "read", lambda *_: pytest.fail("Unchanged source was reread")
    )
    assert await engine.reconcile()
    after = store.query(target, direction="incoming")["edges"][0]
    assert before["id"] == after["id"]
    assert after["provenance"]["repository"]["commit"] == "2" * 40
    assert before["provenance"]["sha256"] == after["provenance"]["sha256"]


@pytest.mark.asyncio
async def test_addressables_collection_failure_is_durable_and_not_missing_key(setup):
    store, workspace, editor, engine = setup
    target = editor.add(1, "Assets/A.prefab")
    editor.assets[target[6:]].update(
        addressables="unavailable",
        addressables_error="MissingMethodException",
        addressables_version="2.7",
    )
    caller = editor.add(
        2,
        "Assets/Caller.cs",
        'using UnityEngine.AddressableAssets; class C { void M() { Addressables.LoadAssetAsync<object>("enemy"); } }',
    )
    assert not await engine.reconcile()
    coverage = workspace.diagnostics(target)["coverage"]
    assert any(
        row["provider"] == "addressables" and row["state"] == "unsupported" for row in coverage
    )
    assert workspace.provider_status()["addressables"]["errors"] == 1
    assert workspace.diagnostics(caller)["issues"][0]["reason"] == "provider_unavailable"
    restored = GraphWorkspace(store)
    assert restored.provider_status()["addressables"]["errors"] == 1
    editor.assets[target[6:]].update(
        addressables="available",
        addressables_error=None,
        keys=[{"scheme": "addressables", "value": "enemy"}],
    )
    editor.event("Assets/A.prefab")
    assert await engine.reconcile()
    assert workspace.provider_status()["addressables"]["errors"] == 0
    assert {edge["target"] for edge in store.query(caller)["edges"]} == {target}


@pytest.mark.asyncio
async def test_external_catalog_cache_is_invalidated_when_policy_empties_inventory(setup, tmp_path):
    store, workspace, editor, engine = setup
    target = editor.add(
        1, "Assets/Resources/One.prefab", keys=[{"scheme": "resources", "value": "One"}]
    )
    root = tmp_path / "settings"
    root.mkdir()
    (root / "a.json").write_text('{"prefab":"One"}', encoding="utf-8")
    workspace.set_source(
        "external:fixture",
        {
            "root": str(root),
            "include": ["*.json"],
            "mappings": [{"field": "/prefab", "scheme": "resources"}],
        },
        expected_version=0,
    )
    assert await engine.reconcile()
    assert store.query(target, direction="incoming")["edges"]
    workspace.set_policy({"exclude": ["Assets/**"]}, expected_version=0)
    assert await engine.reconcile()
    assert not workspace.catalog()
    assert not store.query(target, direction="incoming")["edges"]


@pytest.mark.asyncio
async def test_external_owner_survives_interrupted_enumeration_and_is_removed_after_deletion(
    setup, tmp_path, monkeypatch
):
    from services.reference_graph.external import ExternalSource

    store, workspace, editor, engine = setup
    target = editor.add(
        1, "Assets/Resources/One.prefab", keys=[{"scheme": "resources", "value": "One"}]
    )
    root = tmp_path / "settings"
    root.mkdir()
    path = root / "a.json"
    path.write_text('{"prefab":"One"}', encoding="utf-8")
    workspace.set_source(
        "external:fixture",
        {
            "root": str(root),
            "include": ["*.json"],
            "mappings": [{"field": "/prefab", "scheme": "resources"}],
        },
        expected_version=0,
    )
    files = ExternalSource.files

    def interrupted(_, *, check):
        check()
        yield "a.json"
        raise OSError("interrupted enumeration")

    monkeypatch.setattr(ExternalSource, "files", interrupted)
    assert not await engine.reconcile()
    assert store.query(target, direction="incoming")["edges"]
    monkeypatch.setattr(ExternalSource, "files", files)
    path.unlink()
    assert await engine.reconcile()
    assert not store.query(target, direction="incoming")["edges"]
    assert store.status()["queue_idle"]


async def allowed():
    pass


class Editor:
    def __init__(self):
        self.assets = {}
        self.sources = {}
        self.failed_sources = set()
        self.events = []
        self.epoch = "epoch"
        self.calls = []
        self.compiling = False
        self.snapshot = None
        self.fail_offset = None
        self.inventory_page_size = 2
        self.ignore_files = {}
        self.ignore_revision = 0

    def add(self, number, path, text=None, keys=None):
        guid = f"{number:032x}"
        self.assets[guid] = {
            "guid": guid,
            "present": True,
            "path": path,
            "kind": "script" if path.endswith(".cs") else "asset",
            "source_format": "csharp" if path.endswith(".cs") else "none",
            "keys": keys or [],
        }
        if text is not None:
            self.sources[guid] = text.encode()
        self.event(path)
        return "asset:" + guid

    def event(self, path, deleted=False):
        self.events.append({"revision": len(self.events) + 1, "path": path, "deleted": deleted})

    async def __call__(self, action, **params):
        self.calls.append((action, params))
        if action == "status":
            return {
                "instance_id": "editor",
                "project_id": "project",
                "epoch": self.epoch,
                "revision": len(self.events),
                "compiling": self.compiling,
                "ignore_state": "available",
                "ignore_revision": self.ignore_revision,
            }
        if action == "ignore_rules":
            entries = [
                {
                    "path": path,
                    "fingerprint": hashlib.sha256(content).hexdigest(),
                    "size_bytes": len(content),
                }
                for path, content in sorted(
                    self.ignore_files.items(), key=lambda item: item[0].encode("utf-16-be")
                )
            ]
            offset = params.get("offset", 0)
            end = min(offset + params.get("page_size", 256), len(entries))
            return {
                "files": entries[offset:end],
                "snapshot": "ignore-" + str(self.ignore_revision),
                "epoch": self.epoch,
                "revision": len(self.events),
                "ignore_revision": self.ignore_revision,
                "ignore_state": "available",
                "next_offset": end if end < len(entries) else None,
            }
        if action == "ignore_source":
            content = self.ignore_files[params["path"]]
            offset = params["offset"]
            end = min(offset + 11, len(content))
            return {
                "path": params["path"],
                "fingerprint": hashlib.sha256(content).hexdigest(),
                "bytes_base64": base64.b64encode(content[offset:end]).decode(),
                "next_offset": end if end < len(content) else None,
                "snapshot": "ignore-" + str(self.ignore_revision),
                "epoch": self.epoch,
                "ignore_revision": self.ignore_revision,
            }
        if action == "inventory":
            if self.snapshot is None:
                self.snapshot = (sorted(self.assets), len(self.events))
            offset = params["offset"]
            if offset == self.fail_offset:
                raise OSError("interrupted page")
            ids, revision = self.snapshot
            # Small pages exercise continuation without a production workload cap.
            end = min(offset + min(self.inventory_page_size, params["page_size"]), len(ids))
            return {
                "snapshot": "snapshot",
                "epoch": self.epoch,
                "revision": revision,
                "assets": [self.assets[guid] for guid in ids[offset:end] if guid in self.assets],
                "next_offset": end if end < len(ids) else None,
            }
        if action == "changes":
            rows = self.events[params["after"] : params["after"] + 2]
            after = rows[-1]["revision"] if rows else len(self.events)
            return {
                "requires_census": params["epoch"] != self.epoch,
                "epoch": self.epoch,
                "revision": len(self.events),
                "changes": rows,
                "next_after": after,
                "has_more": after < len(self.events),
            }
        if action == "asset":
            if "guid" in params:
                return self.assets.get(params["guid"], {"present": False}).copy()
            return next(
                (row.copy() for row in self.assets.values() if row["path"] == params["path"]),
                {"present": False},
            )
        guid = params["guid"]
        if action == "dependencies":
            if guid not in self.assets:
                return {"present": False}
            return {
                **self.assets[guid],
                "snapshot": "dependencies",
                "fingerprint": hashlib.sha256(self.sources.get(guid, b"")).hexdigest(),
                "targets": [],
                "next_offset": None,
            }
        if action == "source":
            if guid in self.failed_sources:
                raise OSError("Synthetic source collection failure")
            content = self.sources[guid]
            offset = params["offset"]
            end = min(offset + 37, len(content))
            return {
                "source_format": "csharp",
                "fingerprint": hashlib.sha256(content).hexdigest(),
                "bytes_base64": base64.b64encode(content[offset:end]).decode(),
                "next_offset": end if end < len(content) else None,
            }
        raise AssertionError(action)


@pytest.fixture
def setup(tmp_path):
    store = GraphStore.open(tmp_path / "state", GraphScope("user", "editor", "project"))
    workspace = GraphWorkspace(store)
    editor = Editor()
    return store, workspace, editor, Reconciler(workspace, editor, allowed)


@pytest.mark.asyncio
async def test_folder_readmission_fences_owners_once_per_move(setup):
    store, w, ed, engine = setup
    n, m = 8, 8
    ed.ignore_files[".gitignore"] = b"Assets/Private/\n"
    owner = ed.add(1, "Assets/X.asset")
    for i in range(2, n + 1):
        ed.add(i, "Assets/Own" + str(i) + ".asset")
    for i in range(1, m + 1):
        ed.add(n + i, "Assets/Private/T" + str(i) + ".asset")
    assert await engine.reconcile()
    for i in range(1, m + 1):
        ed.assets[f"{n + i:032x}"]["path"] = "Assets/Public/T" + str(i) + ".asset"
    ed.event("Assets/Private", deleted=True)
    ed.event("Assets/Public")
    ed.snapshot = None
    original = engine._collector

    async def collector(action, **params):
        res = await original(action, **params)
        if action == "changes":
            res.update(
                changes=ed.events[params["after"] :], next_after=len(ed.events), has_more=False
            )
        return res

    engine._collector = collector

    def gen():
        with store._connect() as con:
            return con.execute(
                "select generation from observations where owner=? and provider='unity'", (owner,)
            ).fetchone()[0]

    before = gen()
    func = w._requeue_native_owners
    changes = []

    def measured(con):
        prev = con.total_changes
        ret = func(con)
        changes.append(con.total_changes - prev)
        return ret

    w._requeue_native_owners = measured

    assert await engine.reconcile()
    assert len(changes) == 1
    assert gen() == before + 1
    assert len(w.catalog()) == n + m
    assert not store.publish(owner, "unity", before, [])
    for i in range(1, m + 1):
        ed.assets[f"{n + i:032x}"]["path"] = f"Assets/Private/T{i}.asset"
    ed.event("Assets/Public", deleted=True)
    ed.event("Assets/Private")
    ed.snapshot = None
    assert await engine.reconcile()
    prior = gen()
    for i in range(1, m + 1):
        ed.assets[f"{n + i:032x}"]["path"] = f"Assets/Again/T{i}.asset"
    ed.event("Assets/Private", deleted=True)
    ed.event("Assets/Again")
    ed.snapshot = None
    assert await engine.reconcile()
    assert len(changes) == 2 and gen() == prior + 1


@pytest.mark.asyncio
async def test_folder_readmission_preserves_generation_and_dependencies_across_restarts(setup):
    from services.reference_graph.collection_protocol import (
        CollectionBudgetExceeded,
        CollectionLimits,
    )

    store, _, editor, engine = setup
    editor.ignore_files[".gitignore"] = b"Assets/Private/\n"
    owner = editor.add(1, "Assets/Uses.asset")
    targets = [editor.add(i, f"Assets/Private/T{i}.asset") for i in range(2, 5)]

    async def collect(action, **params):
        page = await editor(action, **params)
        if action == "dependencies" and params["guid"] == owner[6:]:
            page["targets"] = [key[6:] for key in targets]
        return page

    def generation():
        with store._connect() as db:
            return db.execute(
                "SELECT generation FROM observations WHERE owner=? AND provider='unity'", (owner,)
            ).fetchone()[0]

    engine._collector = collect
    assert await engine.reconcile()
    before = generation()
    assert not store.query(owner)["edges"]
    for number, target in enumerate(targets, 2):
        editor.assets[target[6:]]["path"] = f"Assets/Public/T{number}.asset"
    editor.event("Assets/Private", deleted=True)
    editor.event("Assets/Public")
    editor.snapshot = None

    for count in range(1, len(targets) + 1):
        workspace = GraphWorkspace(GraphStore(store.path, store.scope))
        worker = Reconciler(workspace, collect, allowed, limits=CollectionLimits(max_pages=3))
        with pytest.raises(CollectionBudgetExceeded):
            await worker.reconcile()
        assert not workspace.delivery_fence()[2]
        assert len(workspace.catalog()) == count + 1
        assert generation() == before + 1

    workspace = GraphWorkspace(GraphStore(store.path, store.scope))
    assert await Reconciler(workspace, collect, allowed).reconcile()
    assert generation() == before + 1
    assert not store.publish(owner, "unity", before, [])
    assert {edge["target"] for edge in store.query(owner)["edges"]} == set(targets)


@pytest.mark.asyncio
@pytest.mark.parametrize("move", [False, True])
async def test_folder_journal_resumes_after_each_budgeted_guid_and_reopen(setup, move):
    from services.reference_graph.collection_protocol import (
        CollectionBudgetExceeded,
        CollectionLimits,
    )

    store, workspace, editor, engine = setup
    workspace.set_policy({"respect_gitignore": False}, expected_version=0)
    guids = [editor.add(i, f"Assets/Folder/{i}.asset")[6:] for i in (1, 2, 3)]
    survivor = editor.add(4, "Assets/FolderBackup/Keep.asset")[6:]
    assert await engine.reconcile()
    for guid in guids:
        if move:
            editor.assets[guid]["path"] = editor.assets[guid]["path"].replace(
                "/Folder/", "/Renamed/"
            )
        else:
            del editor.assets[guid]
    editor.event("Assets/Folder", deleted=True)
    if move:
        editor.event("Assets/Renamed")
    editor.calls.clear()

    for count in range(1, 4):
        # A fresh worker gets status, rereads the journal, then has one RPC for a descendant.
        workspace = GraphWorkspace(GraphStore(store.path, store.scope))
        engine = Reconciler(workspace, editor, allowed, limits=CollectionLimits(max_pages=3))
        with pytest.raises(CollectionBudgetExceeded, match="max_pages=3"):
            await engine.reconcile()
        assert not workspace.delivery_fence()[2]
        assert [
            p["guid"] for action, p in editor.calls if action == "asset" and "guid" in p
        ] == guids[:count]
        assert "Assets/Folder" not in json.dumps(workspace.progress())

    assert [params["page_size"] for action, params in editor.calls if action == "changes"] == [
        256,
        2 if move else 1,
        2 if move else 1,
    ]
    # The same limit eventually permits final publication after the dirty assets drain.
    for _ in range(8):
        try:
            if await engine.reconcile():
                break
        except CollectionBudgetExceeded:
            assert not workspace.delivery_fence()[2]
    else:
        pytest.fail("Folder reconciliation did not publish within the bounded retries")

    assert workspace.delivery_fence()[2]
    assert workspace.progress()["after"] == len(editor.events)
    assert {item["guid"]: item["path"] for item in workspace.catalog()} == {
        guid: editor.assets[guid]["path"] for guid in ([survivor, *guids] if move else [survivor])
    }
    assert not any(action == "inventory" for action, _ in editor.calls)
    assert workspace.state("folder_scan") is None
    assert workspace.state("change_page") is None


@pytest.mark.asyncio
async def test_leading_folder_delete_gets_remaining_byte_budget_before_batch_descriptions(setup):
    from services.reference_graph.collection_protocol import (
        CollectionBudgetExceeded,
        CollectionLimits,
    )

    _, workspace, editor, engine = setup
    workspace.set_policy({"respect_gitignore": False}, expected_version=0)
    guids = [editor.add(i, f"Assets/Folder/{i}.asset")[6:] for i in range(3)]
    assert await engine.reconcile()
    after = len(editor.events)
    editor.assets.clear()
    editor.event("Assets/Folder", deleted=True)
    editor.event("Assets/Other")
    calls = []

    async def batch_collector(action, **params):
        calls.append(action)
        if action == "assets":
            return {
                "assets": [{"path": path, "asset": {"present": False}} for path in params["paths"]]
            }
        response = await editor(action, **params)
        if action == "status":
            response["asset_batch_version"] = 1
        return response

    engine._collector = batch_collector
    required = [
        await batch_collector("status"),
        await batch_collector("changes", epoch=editor.epoch, after=after),
        await batch_collector("asset", guid=guids[0]),
    ]
    engine.limits = CollectionLimits(max_bytes=sum(len(json.dumps(value)) for value in required))
    for guid in guids:
        calls.clear()
        with pytest.raises(CollectionBudgetExceeded, match="max_bytes"):
            await engine.reconcile()
        assert calls[:3] == ["status", "changes", "asset"]
        assert workspace.state("folder_scan")["after"][1] == guid
        assert not workspace.delivery_fence()[2]
    assert workspace.catalog() == []


@pytest.mark.asyncio
async def test_nonfolder_dependency_limit_keeps_verified_partial_query_on_retry(
    service_setup, monkeypatch
):
    from services.reference_graph.collection_protocol import (
        CollectionLimits,
    )

    service, sender, ctx = service_setup
    monkeypatch.setattr(service, "start", lambda *args, **kwargs: None)
    entry, _ = await service.resolve(ctx, "status")
    entry.engine.limits = CollectionLimits(max_dependency_items=1)
    a, b, c = (str(i) * 32 for i in (1, 2, 3))
    paused, release = asyncio.Event(), asyncio.Event()

    async def native(instance, params):
        response = await sender(instance, params)
        if params["action"] == "inventory":
            response["assets"] = [
                {
                    "guid": guid,
                    "path": f"Assets/{name}.asset",
                    "kind": "asset",
                    "source_format": "none",
                }
                for guid, name in zip((a, b, c), "ABC")
            ]
        elif params["action"] == "dependencies":
            guid = params["guid"]
            if guid == c:
                paused.set()
                await release.wait()
            response.update(
                present=True,
                fingerprint="fixture",
                snapshot="deps",
                next_offset=None,
                targets={a: [b], b: [], c: [a, b]}[guid],
            )
        return response

    service.send = native
    try:
        for attempt in range(2):
            with entry.workspace.store._connect(write=True) as db:
                db.execute("UPDATE graph_asset_failures SET retry_at=0")
            paused.clear()
            release.clear()
            work = asyncio.create_task(entry.engine.reconcile())
            try:
                await asyncio.wait_for(paused.wait(), watchdog_timeout())
                result = (await service.execute(ctx, "query", {"node": "asset:" + a}))["data"]
                assert [edge["target"] for edge in result["edges"]] == ["asset:" + b]
                if attempt == 0:
                    assert result["graph_status"]["partial_static"]
                else:
                    assert entry.workspace.counts()["failed_assets"] == 1
            finally:
                release.set()
                assert not await work
    finally:
        await service.aclose()


@pytest.mark.asyncio
async def test_folder_deletion_publishes_after_restart_with_exact_final_byte_budget(setup):
    from services.reference_graph.collection_protocol import (
        CollectionBudgetExceeded,
        CollectionLimits,
    )

    store, workspace, editor, engine = setup
    workspace.set_policy({"respect_gitignore": False}, expected_version=0)
    for i in range(3):
        editor.add(i, f"Assets/Folder/{i}.asset")
    assert await engine.reconcile()
    editor.assets.clear()
    editor.event("Assets/Folder", deleted=True)
    status = await editor("status")
    journal = await editor("changes", epoch=editor.epoch, after=len(editor.events))
    limits = CollectionLimits(max_bytes=2 * len(json.dumps(status)) + len(json.dumps(journal)))

    for attempt in range(8):
        workspace = GraphWorkspace(GraphStore(store.path, store.scope))
        engine = Reconciler(workspace, editor, allowed, limits=limits)
        editor.calls.clear()
        try:
            if await engine.reconcile():
                break
        except CollectionBudgetExceeded as error:
            assert error.name == "max_bytes"
            assert not workspace.delivery_fence()[2]
    else:
        pytest.fail("Folder deletion did not publish with enough bytes for its final status")
    assert attempt > 0
    assert [action for action, _ in editor.calls] == ["status", "changes", "status"]
    assert workspace.progress()["after"] == len(editor.events)
    assert workspace.catalog() == []
    assert workspace.delivery_fence()[2]
    assert workspace.state("folder_scan") is None


@pytest.mark.asyncio
async def test_deadline_after_journal_commit_preserves_requested_census(setup, monkeypatch):
    from services.reference_graph.collection_protocol import CollectionBudgetExceeded

    _, workspace, editor, engine = setup
    removed = editor.add(1, "Assets/Removed/Child.asset")[6:]
    assert await engine.reconcile()
    del editor.assets[removed]
    editor.events.append({"revision": 2, "kind": "addressables_catalog"})
    editor.event("Assets/Removed", deleted=True)
    editor.snapshot = None
    editor.calls.clear()
    finish = workspace.finish_changes
    committed, release = threading.Event(), threading.Event()

    def hold_committed_result(worker, progress, page):
        finish(worker, progress, page)
        if progress.get("census"):
            committed.set()
            assert release.wait(watchdog_timeout())

    deadline = asyncio.timeout(None)
    with monkeypatch.context() as patch:
        patch.setattr(workspace, "finish_changes", hold_committed_result)
        patch.setattr(asyncio, "timeout", lambda _: deadline)
        task = asyncio.create_task(engine.reconcile())
        try:
            assert await asyncio.to_thread(committed.wait, watchdog_timeout())
            deadline.reschedule(asyncio.get_running_loop().time())
            await asyncio.sleep(0)
        finally:
            release.set()
        with pytest.raises(CollectionBudgetExceeded, match="max_seconds"):
            await task

    progress = workspace.progress()
    assert (progress["phase"], progress["after"], progress["census"]) == (
        "error",
        3,
        {"requested": True},
    )
    assert not workspace.state("change_page")
    assert workspace.state("folder_scan")["defer_partial_proof"]
    assert await engine.reconcile()
    assert workspace.state("folder_scan") is None
    assert any(action == "inventory" for action, _ in editor.calls)


@pytest.mark.asyncio
async def test_reimported_folder_at_unchanged_path_censuses_unknown_children(setup):
    _, workspace, editor, engine = setup
    keep = editor.add(1, "Assets/Folder/Keep.asset")
    assert await engine.reconcile()
    new = editor.add(2, "Assets/Folder/New.asset")
    editor.events.pop()  # Only the folder deletion and reimport are journaled.
    editor.event("Assets/Folder", deleted=True)
    editor.event("Assets/Folder")
    editor.snapshot = None
    editor.calls.clear()
    assert await engine.reconcile()
    assert {asset["guid"] for asset in workspace.catalog()} == {keep[6:], new[6:]}
    assert sum(action == "inventory" for action, _ in editor.calls) == 1


@pytest.mark.asyncio
async def test_matching_destination_consumes_one_folder_move_proof(setup):
    _, workspace, editor, engine = setup
    existing = editor.add(1, "Assets/Old/Keep.asset")[6:]
    assert await engine.reconcile()
    editor.assets[existing]["path"] = "Assets/New/Keep.asset"
    new = editor.add(2, "Assets/New/Added.asset")[6:]
    editor.events.pop()
    editor.event("Assets/Old", deleted=True)
    editor.event("Assets/New")
    editor.event("Assets/New")  # A later root import omits its new child.
    editor.snapshot = None
    original = engine._collector

    async def collector(action, **params):
        response = await original(action, **params)
        if action == "changes":
            response.update(
                changes=editor.events[params["after"] :],
                next_after=len(editor.events),
                has_more=False,
            )
        return response

    engine._collector = collector
    editor.calls.clear()
    assert await engine.reconcile()
    assert {asset["guid"] for asset in workspace.catalog()} == {existing, new}
    assert sum(action == "inventory" for action, _ in editor.calls) == 1


@pytest.mark.asyncio
async def test_journal_replays_later_folder_deletion_after_interrupted_rename(setup):
    from services.reference_graph.collection_protocol import (
        CollectionBudgetExceeded,
        CollectionLimits,
    )

    store, workspace, editor, engine = setup
    workspace.set_policy({"respect_gitignore": False}, expected_version=0)
    guids = [editor.add(i, f"Assets/Old/{i}.asset")[6:] for i in range(3)]
    assert await engine.reconcile()
    before = editor.add(4, "Assets/Keep.asset")
    for guid in guids:
        editor.assets[guid]["path"] = editor.assets[guid]["path"].replace("/Old/", "/New/")
    editor.event("Assets/Old", deleted=True)
    editor.event("Assets/New")
    engine.limits = CollectionLimits(max_pages=3)
    with pytest.raises(CollectionBudgetExceeded):
        await engine.reconcile()  # Imports the unrelated asset immediately before the delete.
    with pytest.raises(CollectionBudgetExceeded):
        await engine.reconcile()
    assert workspace.state("folder_scan")["after"][1] == guids[0]

    for guid in guids:
        del editor.assets[guid]
    editor.event("Assets/New", deleted=True)
    editor.snapshot = None
    reopened = GraphWorkspace(GraphStore(store.path, store.scope))
    assert await Reconciler(reopened, editor, allowed).reconcile()
    assert [item["guid"] for item in reopened.catalog()] == [before[6:]]


@pytest.mark.asyncio
@pytest.mark.parametrize("moved", [False, True])
async def test_folder_cursor_write_failure_rolls_back_catalog_mutation(setup, moved, monkeypatch):
    _, workspace, editor, engine = setup
    guid = editor.add(1, "Assets/Folder/Keep.asset")[6:]
    assert await engine.reconcile()
    if moved:
        editor.assets[guid]["path"] = "Assets/New/Keep.asset"
    else:
        del editor.assets[guid]
    editor.event("Assets/Folder", deleted=True)
    write = workspace._set

    def interrupted(connection, key, value):
        if key == "folder_scan" and value["after"][1] == guid:
            raise OSError("interrupted cursor write")
        write(connection, key, value)

    with monkeypatch.context() as patch:
        patch.setattr(workspace, "_set", interrupted)
        with pytest.raises(OSError, match="interrupted cursor write"):
            await engine.reconcile()
    assert workspace.state("folder_scan")["after"] == ["", ""]
    assert [item["path"] for item in workspace.catalog()] == ["Assets/Folder/Keep.asset"]
    assert not workspace.delivery_fence()[2]
    assert await engine.reconcile()
    assert [item["path"] for item in workspace.catalog()] == (
        ["Assets/New/Keep.asset"] if moved else []
    )


@pytest.mark.asyncio
@pytest.mark.parametrize("coalesced", [False, True])
async def test_same_path_guid_replacement_retires_identity_and_survives_reopen(setup, coalesced):
    from services.reference_graph.store import Edge

    store, workspace, editor, engine = setup
    path = "Assets/Resources/One.prefab"
    old = editor.add(1, path, keys=[{"scheme": "resources", "value": "One"}])
    caller = editor.add(
        2, "Assets/Caller.cs", 'class C { void M() { UnityEngine.Resources.Load("One"); } }'
    )
    assert await engine.reconcile()
    assert {edge["target"] for edge in store.query(caller)["edges"]} == {old}
    store.put_declaration("kept", old, Edge(caller, "manual"), expected_version=0)
    dangling = store.observe("dangling-owner", "unity", "old-guid")
    store.publish("dangling-owner", "unity", dangling, [Edge(old, "unity_dependency")])
    del editor.assets[old[6:]]
    if not coalesced:
        editor.event(path, deleted=True)
    replacement = editor.add(3, path, keys=[{"scheme": "resources", "value": "One"}])
    if coalesced:
        # ReferenceGraphJournal.Record applies imported paths after deleted paths
        # in one batch, producing one deleted=False row with the current stamp.
        editor.events[-1]["file_stamp"] = "replacement-stamp"
    assert await engine.reconcile()
    assert {item["guid"] for item in workspace.catalog()} == {caller[6:], replacement[6:]}
    assert {edge["target"] for edge in store.query(caller)["edges"]} == {replacement}
    assert store.query(old)["edges"][0]["provider"] == "manual"
    assert store.query("dangling-owner")["edges"][0]["target_exists"] is False
    restored_store = GraphStore(store.path, store.scope)
    restored = GraphWorkspace(restored_store)
    assert await Reconciler(restored, editor, allowed).reconcile()
    assert {item["guid"] for item in restored.catalog()} == {caller[6:], replacement[6:]}
    assert {edge["target"] for edge in restored_store.query(caller)["edges"]} == {replacement}


@pytest.mark.asyncio
async def test_replaced_script_cannot_republish_retired_facts_or_wrapper_definitions(setup):
    store, workspace, editor, engine = setup
    one = editor.add(
        1, "Assets/Resources/One.prefab", keys=[{"scheme": "resources", "value": "One"}]
    )
    two = editor.add(
        2, "Assets/Resources/Two.prefab", keys=[{"scheme": "resources", "value": "Two"}]
    )
    old = editor.add(
        3,
        "Assets/Keys.cs",
        'class Keys { public const string Value = "One"; void M() { UnityEngine.Resources.Load("One"); } }',
    )
    caller = editor.add(
        4, "Assets/Caller.cs", "class C { void M() { UnityEngine.Resources.Load(Keys.Value); } }"
    )
    assert await engine.reconcile()
    assert {edge["target"] for edge in store.query(caller)["edges"]} == {one}
    del editor.assets[old[6:]]
    replacement = editor.add(
        5, "Assets/Keys.cs", 'class Keys { public const string Value = "Two"; }'
    )
    assert await engine.reconcile()
    assert not workspace.documents([old])
    assert not store.query(old)["edges"]
    assert {edge["target"] for edge in store.query(caller)["edges"]} == {two}
    restored = GraphWorkspace(GraphStore(store.path, store.scope))
    assert await Reconciler(restored, editor, allowed).reconcile()
    assert {edge["target"] for edge in store.query(caller)["edges"]} == {two}
    assert set(restored.document_manifest()) == {replacement, caller}


@pytest.mark.asyncio
@pytest.mark.parametrize("mapped", [False, True])
async def test_external_fanout_budget_preserves_publication_until_complete(setup, tmp_path, mapped):
    from services.reference_graph.collection_protocol import (
        CollectionBudget,
        CollectionBudgetExceeded,
        CollectionLimits,
    )

    store, workspace, editor, engine = setup
    provider = "external:labels"
    root = tmp_path / "external"
    root.mkdir()
    document = root / "labels.json"
    document.write_text('["label"]')
    for number in range(200):
        editor.add(
            number,
            f"Assets/{number}.asset",
            keys=[{"scheme": "addressables_label", "value": "label"}],
        )
    mappings = [{"field": "/*", "scheme": "addressables", "mode": "all"}] if mapped else []
    workspace.set_source(
        provider,
        {"root": str(root), "include": ["*.json"], "mappings": mappings},
        expected_version=0,
    )
    assert workspace.acquire(engine.worker)
    try:
        workspace.record_page(engine.worker, list(editor.assets.values()), {}, "fixture")
        await engine._external(force=False)
        owner = provider + ":" + _hash(document.name)
        before = store.query(owner, limit=1000)["edges"]
        assert len(before) == 200
        document.write_text(json.dumps(["label"] * 200))
        for limit in (201, 650):
            engine._budget = CollectionBudget(CollectionLimits(max_items=limit))
            with pytest.raises(CollectionBudgetExceeded, match=f"max_items={limit}"):
                await engine._external(force=False)
            after = store.query(owner, limit=1000)["edges"]
            assert [edge["id"] for edge in before] == [edge["id"] for edge in after]
            assert all(edge["stale"] for edge in after)
            assert workspace.provider_status()[provider]["state"] == "failed"
            with store._connect() as db:
                assert db.execute("SELECT count(*) FROM graph_staging").fetchone()[0] == 0

        engine._budget = CollectionBudget(CollectionLimits(max_items=41000))
        await engine._external(force=False)
        with store._connect() as db:
            assert db.execute(
                "SELECT count(*),count(DISTINCT target),count(DISTINCT json_extract(payload,'$.source_pointer')) FROM edges WHERE provider=?",
                (provider,),
            ).fetchone()[:] == (40000, 200, 200)
        assert workspace.provider_status()[provider]["state"] == "verified_at_scan"
    finally:
        workspace.release(engine.worker)


@pytest.mark.asyncio
@pytest.mark.parametrize("change", ["none", "modify", "remove", "policy", "source", "catalog"])
async def test_external_budget_resumes_verified_files_after_restart(
    setup, tmp_path, monkeypatch, change
):
    from services.reference_graph.collection_protocol import (
        CollectionBudgetExceeded,
        CollectionLimits,
    )
    from services.reference_graph.external import ExternalSource

    store, workspace, editor, engine = setup
    one = editor.add(1, "Assets/One.asset")
    two = editor.add(2, "Assets/Two.asset")
    provider = "external:fixture"
    root = tmp_path / "fixture"
    root.mkdir()

    def write(directory, name, target):
        (directory / name).write_bytes(json.dumps(target[6:]).encode().ljust(30_000))

    for name in ("a.json", "b.json", "c.json"):
        write(root, name, one)
    config = {"root": str(root), "include": ["*.json"]}
    workspace.set_source(provider, config, expected_version=0)
    limits = CollectionLimits(max_bytes=65_000)
    engine.limits = limits
    reads = []
    read = ExternalSource.read

    def trace(self, path):
        document = read(self, path)
        reads.append(path)
        return document

    monkeypatch.setattr(ExternalSource, "read", trace)
    with pytest.raises(CollectionBudgetExceeded, match="max_bytes=65000"):
        await engine.reconcile(force_external=True)
    assert reads == ["a.json", "b.json"]
    assert workspace.provider_status()[provider]["state"] == "failed"
    assert all(edge["stale"] for edge in store.query(one, direction="incoming")["edges"])

    expected = ["c.json"]
    if change == "modify":
        write(root, "a.json", two)
        # Guarantee a distinct stamp even on coarse-resolution filesystems.
        with (root / "a.json").open("ab") as stream:
            stream.write(b" ")
        expected = ["a.json", "c.json"]
    elif change == "remove":
        (root / "a.json").unlink()
    elif change == "policy":
        workspace.set_policy({"exclude": ["b.json"]}, expected_version=0)
        expected = ["a.json", "c.json"]
    elif change == "source":
        replacement = tmp_path / "replacement"
        replacement.mkdir()
        write(replacement, "a.json", two)
        workspace.set_source(provider, {**config, "root": str(replacement)}, expected_version=1)
        expected = ["a.json"]
    elif change == "catalog":
        editor.add(3, "Assets/Three.asset")
        expected = ["a.json", "b.json", "c.json"]

    reads.clear()
    restored = GraphWorkspace(GraphStore(store.path, store.scope))
    retry = Reconciler(restored, editor, allowed, limits=limits)
    if change == "catalog":
        with pytest.raises(CollectionBudgetExceeded):
            await retry.reconcile(force_external=True)
    assert await retry.reconcile(force_external=True)
    assert reads == expected
    assert restored.provider_status()[provider]["state"] == "verified_at_scan"
    targets = {
        edge["provenance"]["path"]: node
        for node in (one, two)
        for edge in store.query(node, direction="incoming")["edges"]
        if not edge["stale"]
    }
    expected_targets = {"a.json": one, "b.json": one, "c.json": one}
    if change == "modify":
        expected_targets["a.json"] = two
    elif change == "remove":
        del expected_targets["a.json"]
    elif change == "policy":
        del expected_targets["b.json"]
    elif change == "source":
        expected_targets = {"a.json": two}
    assert targets == expected_targets


@pytest.mark.asyncio
async def test_forced_pass_resumes_across_providers_with_one_document_per_attempt(setup, tmp_path):
    from services.reference_graph.collection_protocol import (
        CollectionBudgetExceeded,
        CollectionLimits,
    )

    store, workspace, editor, engine = setup
    target = editor.add(1, "Assets/One.asset")
    for name in ("first", "second"):
        root = tmp_path / name
        root.mkdir()
        (root / "config.json").write_bytes(json.dumps(target[6:]).encode().ljust(30_000))
        workspace.set_source(
            "external:" + name, {"root": str(root), "include": ["*.json"]}, expected_version=0
        )
    engine.limits = CollectionLimits(max_bytes=35_000)
    with pytest.raises(CollectionBudgetExceeded, match="max_bytes=35000"):
        await engine.reconcile(force_external=True)
    restored = GraphWorkspace(GraphStore(store.path, store.scope))
    assert await Reconciler(restored, editor, allowed, limits=engine.limits).reconcile(
        force_external=True
    )
    assert {edge["provider"] for edge in store.query(target, direction="incoming")["edges"]} == {
        "external:first",
        "external:second",
    }


@pytest.mark.asyncio
@pytest.mark.parametrize("overflow", ["document", "aggregate", "ignore"])
async def test_external_budget_failure_keeps_stale_evidence_and_recovers(setup, tmp_path, overflow):
    from services.reference_graph.collection_protocol import (
        CollectionBudgetExceeded,
        CollectionLimits,
    )

    store, workspace, editor, engine = setup
    target = editor.add(1, "Assets/One.prefab")
    root = tmp_path / "external"
    root.mkdir()
    document = root / "a.json"
    document.write_text('{"asset":"' + target[6:] + '"}', encoding="utf-8")
    workspace.set_source(
        "external:bounded", {"root": str(root), "include": ["*.json"]}, expected_version=0
    )
    assert await engine.reconcile()
    before = store.query(target, direction="incoming")["edges"]
    assert len(before) == 1
    if overflow == "document":
        document.write_bytes(b" " * 80 + document.read_bytes())
        limits = CollectionLimits(max_source_bytes=64)
        match = "max_source_bytes=64"
    elif overflow == "ignore":
        (root / ".gitignore").write_bytes(b"#" * 80)
        limits = CollectionLimits(max_source_bytes=64)
        match = "max_source_bytes=64"
    else:
        (root / "b.json").write_bytes(document.read_bytes())
        # Native metadata consumes response bytes separately; decoded input bytes
        # across both external documents must still share this attempt's counter.
        limits = CollectionLimits(max_bytes=80_000)
        document.write_bytes(b" " * 44_000 + document.read_bytes())
        (root / "b.json").write_bytes(document.read_bytes())
        match = "max_bytes=80000"
    bounded = Reconciler(workspace, editor, allowed, limits=limits)
    with pytest.raises(CollectionBudgetExceeded, match=match):
        await bounded.reconcile(force_external=True)
    remaining = store.query(target, direction="incoming")["edges"]
    assert {edge["id"] for edge in before} <= {edge["id"] for edge in remaining}
    assert all(edge["stale"] for edge in remaining)
    assert workspace.provider_status()["external:bounded"]["state"] == "failed"
    restored = GraphWorkspace(GraphStore(store.path, store.scope))
    assert await Reconciler(restored, editor, allowed).reconcile(force_external=True)
    assert all(not edge["stale"] for edge in store.query(target, direction="incoming")["edges"])


@pytest.mark.asyncio
async def test_compiler_context_change_reparses_same_bytes_without_import_or_repeated_idle_reads(
    setup,
):
    store, workspace, editor, _ = setup
    one = editor.add(
        1, "Assets/Resources/One.prefab", keys=[{"scheme": "resources", "value": "One"}]
    )
    two = editor.add(
        2, "Assets/Resources/Two.prefab", keys=[{"scheme": "resources", "value": "Two"}]
    )
    caller = editor.add(
        3,
        "Assets/Caller.cs",
        """class Use { void Run() {
#if CLIENT
UnityEngine.Resources.Load("One");
#else
UnityEngine.Resources.Load("Two");
#endif
} }""",
    )
    build = {
        "state": "available",
        "assembly": "Game",
        "references": [],
        "defines": ["CLIENT"],
        "revision": "a",
    }

    async def collect(action, **params):
        if action == "compilation":
            return {
                "revision": build["revision"],
                "bindings": [
                    {"path": path, "signature": build["revision"]} for path in params["paths"]
                ],
            }
        page = await editor(action, **params)
        if action == "status":
            page["compilation_context"] = {
                key: value for key, value in build.items() if key in {"state", "revision"}
            }
        if action == "source":
            page["fingerprint"] += build["revision"]
            if params["offset"] == 0:
                page["compilation_context"] = {**build, "binding_revision": build["revision"]}
        return page

    engine = Reconciler(workspace, collect, allowed)
    assert await engine.reconcile()
    assert {edge["target"] for edge in store.query(caller)["edges"]} == {one}
    evidence = next(edge for edge in store.query(caller)["edges"] if edge["provider"] == "code")
    assert evidence["provenance"]["build"]["revision"] == "a"
    assert evidence["provenance"]["analysis_fingerprint"]
    saved = workspace.queries().snapshot(limit=1000)["snapshot"]["id"]
    build.update(defines=[], revision="b")
    assert await engine.reconcile()
    assert {edge["target"] for edge in store.query(caller)["edges"]} == {two}
    evidence = next(edge for edge in store.query(caller)["edges"] if edge["provider"] == "code")
    assert evidence["provenance"]["build"]["revision"] == "b"
    changed = workspace.queries().snapshot(limit=1000)["snapshot"]["id"]
    delta = workspace.queries().diff(saved, changed)
    previous = next(
        item["before"]
        for item in delta["changes"]
        if item["before"] and item["before"]["provider"] == "code"
    )
    assert previous["provenance"]["build"]["revision"] == "a"
    editor.calls.clear()
    assert await engine.reconcile()
    assert not any(action == "source" for action, _ in editor.calls)


@pytest.mark.asyncio
@pytest.mark.parametrize("body", ["", 'void Run() { System.Console.WriteLine("hello"); }'])
async def test_script_membership_preserves_unrelated_generations_and_rebinds_competing_type(
    setup, body
):
    store, _, editor, engine = setup
    cohort = [editor.add(i, f"Assets/T{i}.cs", f"class T{i} {{ {body} }}") for i in range(1, 17)]

    def generations():
        with store._connect() as db:
            return dict(
                db.execute("SELECT owner,generation FROM observations WHERE provider='code'")
            )

    assert await engine.reconcile()
    original = generations()
    assert set(original) == set(cohort)
    editor.calls.clear()
    extra = editor.add(17, "Assets/Extra.cs", "class Extra {}")
    assert await engine.reconcile()
    after_add = generations()
    assert {owner: after_add[owner] for owner in cohort} == original
    assert {params["guid"] for action, params in editor.calls if action == "source"} == {extra[6:]}
    editor.assets[extra[6:]]["path"] = "Assets/Renamed.cs"
    editor.event("Assets/Extra.cs", deleted=True)
    editor.event("Assets/Renamed.cs")
    assert await engine.reconcile()
    after_rename = generations()
    assert {owner: after_rename[owner] for owner in cohort} == original

    target = editor.add(18, "Assets/One.prefab", keys=[{"scheme": "resources", "value": "One"}])
    caller = editor.add(
        19,
        "Assets/Use.cs",
        'using UnityEngine; class Use { void Run() { Resources.Load("One"); } }',
    )
    qualified = editor.add(
        21,
        "Assets/Qualified.cs",
        'class Qualified { void Run() { global::UnityEngine.Resources.Load("One"); } }',
    )
    assert await engine.reconcile()
    assert [edge["target"] for edge in store.query(caller)["edges"]] == [target]
    before_shadow = generations()
    shadow = editor.add(20, "Assets/Shadow.cs", "class Resources {}")
    assert await engine.reconcile()
    assert not store.query(caller)["edges"]
    assert generations()[caller] > before_shadow[caller]
    assert [edge["target"] for edge in store.query(qualified)["edges"]] == [target]
    del editor.assets[shadow[6:]]
    editor.event("Assets/Shadow.cs", deleted=True)
    assert await engine.reconcile()
    assert [edge["target"] for edge in store.query(caller)["edges"]] == [target]
    assert [edge["target"] for edge in store.query(qualified)["edges"]] == [target]
    final = generations()
    assert final[qualified] == before_shadow[qualified]
    assert {owner: final[owner] for owner in after_rename} == after_rename


@pytest.mark.asyncio
async def test_new_declaration_rebinds_a_previously_unmatched_qualified_caller(setup):
    store, _, editor, engine = setup
    target = editor.add(1, "Assets/One.prefab", keys=[{"scheme": "resources", "value": "One"}])
    owner = editor.add(2, "Assets/Use.cs", 'class Use { void Run() { App.Fetch("One"); } }')
    assert await engine.reconcile()
    assert not store.query(owner)["edges"]
    editor.calls.clear()
    wrapper = editor.add(
        3,
        "Assets/Wrapper.cs",
        "class App { public static object Fetch(string key) => UnityEngine.Resources.Load(key); }",
    )
    assert await engine.reconcile()
    assert {params["guid"] for action, params in editor.calls if action == "source"} == {
        wrapper[6:]
    }
    assert [edge["target"] for edge in store.query(owner)["edges"]] == [target]
    del editor.assets[wrapper[6:]]
    editor.event("Assets/Wrapper.cs", deleted=True)
    assert await engine.reconcile()
    assert not store.query(owner)["edges"]


@pytest.mark.asyncio
async def test_new_script_membership_only_rechecks_metadata_of_unchanged_compiler_inputs(setup):
    _, workspace, editor, _ = setup
    editor.add(1, "Assets/Existing.cs", "class Existing { }")
    revision = "first"

    async def collect(action, **params):
        if action == "compilation":
            return {
                "revision": revision,
                "bindings": [
                    {"path": path, "signature": "same-assembly"} for path in params["paths"]
                ],
            }
        page = await editor(action, **params)
        if action == "status":
            page["compilation_context"] = {"state": "available", "revision": revision}
        if action == "source":
            page["fingerprint"] += revision
            if params["offset"] == 0:
                page["compilation_context"] = {
                    "state": "available",
                    "revision": revision,
                    "binding_revision": "same-assembly",
                    "assembly": "Game",
                    "defines": [],
                    "references": [],
                }
        return page

    engine = Reconciler(workspace, collect, allowed)
    assert await engine.reconcile()
    revision = "second"
    added = editor.add(2, "Assets/Added.cs", "class Added { }")
    editor.calls.clear()
    assert await engine.reconcile()
    assert {params["guid"] for action, params in editor.calls if action == "source"} == {added[6:]}


@pytest.mark.asyncio
async def test_context_change_inside_source_continuation_cannot_publish(setup):
    _, workspace, editor, _ = setup
    owner = editor.add(
        1, "Assets/Caller.cs", 'class Use { void Run() { UnityEngine.Resources.Load("One"); } }'
    )
    build = {
        "state": "available",
        "assembly": "Game",
        "references": [],
        "defines": [],
        "revision": "a",
    }

    async def collect(action, **params):
        page = await editor(action, **params)
        if action == "status":
            page["compilation_context"] = {"state": "available", "revision": "a"}
        if action == "source":
            page["compilation_context"] = build.copy()
            page["fingerprint"] += "a" if params["offset"] == 0 else "b"
        return page

    engine = Reconciler(workspace, collect, allowed)
    with pytest.raises(RevisionConflict, match="Source changed"):
        await engine.reconcile()
    assert not workspace.documents([owner])


@pytest.mark.asyncio
async def test_add_edit_wrapper_move_delete_and_idle_do_not_reread_unchanged_sources(setup):
    store, workspace, editor, engine = setup
    first = editor.add(
        1, "Assets/Resources/One.prefab", keys=[{"scheme": "resources", "value": "One"}]
    )
    second = editor.add(
        2, "Assets/Resources/Two.prefab", keys=[{"scheme": "resources", "value": "Two"}]
    )
    wrapper = editor.add(
        3,
        "Assets/Loader.cs",
        'using UnityEngine; class Loader { public static Object Load() { return Resources.Load("One"); } }',
    )
    caller = editor.add(4, "Assets/Caller.cs", "class Caller { void M() { Loader.Load(); } }")
    assert await engine.reconcile()
    assert {edge["target"] for edge in store.query(caller)["edges"]} == {first}
    editor.calls.clear()
    assert await engine.reconcile()
    assert {call[0] for call in editor.calls} == {"status", "changes", "ignore_rules"}
    editor.sources[wrapper[6:]] = (
        b'using UnityEngine; class Loader { public static Object Load() { return Resources.Load("Two"); } }'
    )
    editor.event("Assets/Loader.cs")
    assert await engine.reconcile()
    assert {edge["target"] for edge in store.query(caller)["edges"]} == {second}
    editor.assets[wrapper[6:]]["path"] = "Assets/Moved.cs"
    editor.event("Assets/Loader.cs", True)
    editor.event("Assets/Moved.cs")
    assert await engine.reconcile()
    facts = next(row for row in workspace.documents() if row["owner"] == wrapper)
    assert facts["data"]["path"] == "Assets/Moved.cs"
    del editor.assets[wrapper[6:]]
    editor.event("Assets/Moved.cs", True)
    assert await engine.reconcile()
    assert not store.query(caller)["edges"]


@pytest.mark.asyncio
async def test_census_failure_keeps_previous_evidence_and_resumes_complete_scan(setup):
    store, workspace, editor, engine = setup
    target = editor.add(
        0, "Assets/Resources/One.prefab", keys=[{"scheme": "resources", "value": "One"}]
    )
    for number in range(1, 4):
        editor.add(number, f"Assets/{number}.asset")
    owner = editor.add(
        4,
        "Assets/Loader.cs",
        'using UnityEngine; class Loader { void Go() { Resources.Load("One"); } }',
    )
    editor.fail_offset = 2
    with pytest.raises(OSError):
        await engine.reconcile()
    assert workspace.counts()["assets"] == 2
    assert not workspace.progress().get("initialized")
    assert workspace.progress()["census"]["offset"] == 2
    editor.fail_offset = None
    editor.calls.clear()
    assert await Reconciler(workspace, editor, allowed).reconcile()
    assert [params["offset"] for action, params in editor.calls if action == "inventory"] == [2, 4]
    assert workspace.counts()["assets"] == 5
    assert store.status()["queue_idle"]
    edge = next(item for item in store.query(owner)["edges"] if item["target"] == target)
    assert edge in store.query(target, direction="incoming")["edges"]


@pytest.mark.asyncio
@pytest.mark.parametrize("method,offset", [("record_page", 2), ("finish_census", 4)])
async def test_failed_census_commit_does_not_publish_the_next_checkpoint(
    setup, monkeypatch, method, offset
):
    _, workspace, editor, engine = setup
    for number in range(5):
        editor.add(number, f"Assets/{number}.asset")
    original = getattr(workspace, method)

    def interrupted(*args, **kwargs):
        if method == "finish_census" or args[1][0]["guid"] == f"{offset:032x}":
            raise OSError("injected commit failure")
        return original(*args, **kwargs)

    with monkeypatch.context() as patch:
        patch.setattr(workspace, method, interrupted)
        with pytest.raises(OSError, match="injected commit failure"):
            await engine.reconcile()
    assert not workspace.progress().get("initialized")
    assert workspace.progress()["census"]["offset"] == offset
    editor.calls.clear()
    assert await Reconciler(workspace, editor, allowed).reconcile()
    assert (
        next(params["offset"] for action, params in editor.calls if action == "inventory") == offset
    )
    assert workspace.counts()["assets"] == 5


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "code", ["reference_inventory_snapshot_invalid", "reference_collection_unavailable"]
)
async def test_expired_native_inventory_snapshot_restarts_the_census(setup, monkeypatch, code):
    from services.reference_graph import service

    _, workspace, editor, _ = setup
    for number in range(3):
        editor.add(number, f"Assets/{number}.asset")

    async def expired(*_args, **_kwargs):
        return {
            "success": False,
            "error": code,
            "message": "Inventory snapshot expired; restart the census.",
        }

    async def collect(action, **params):
        if action == "inventory" and params["offset"]:
            return await service.native_send("editor", {"action": action, **params})
        return await editor(action, **params)

    monkeypatch.setattr(service, "send_with_unity_instance", expired)
    with pytest.raises(RevisionConflict, match="snapshot expired"):
        await Reconciler(workspace, collect, allowed).reconcile()
    assert workspace.progress()["census"] is None
    editor.calls.clear()
    assert await Reconciler(workspace, editor, allowed).reconcile()
    assert next(params["offset"] for action, params in editor.calls if action == "inventory") == 0


@pytest.mark.asyncio
async def test_compile_failure_and_journal_overflow_do_not_claim_freshness(setup):
    _, workspace, editor, engine = setup
    editor.add(1, "Assets/One.asset")
    editor.compiling = True
    assert not await engine.reconcile()
    assert workspace.progress()["phase"] == "waiting_for_editor"
    editor.compiling = False
    assert await engine.reconcile()
    editor.epoch = "new"
    assert await engine.reconcile()
    assert workspace.progress()["epoch"] == "new"


@pytest.mark.asyncio
@pytest.mark.parametrize("resume", [False, True])
@pytest.mark.parametrize("later_page", [False, True])
async def test_catalog_census_replays_import_after_snapshot_starts(setup, resume, later_page):
    store, workspace, editor, engine = setup
    old = editor.add(
        1, "Assets/Resources/Old.prefab", keys=[{"scheme": "resources", "value": "Old"}]
    )
    new = editor.add(
        2, "Assets/Resources/New.prefab", keys=[{"scheme": "resources", "value": "New"}]
    )
    caller = editor.add(
        3, "Assets/Caller.cs", 'class C { void M() { UnityEngine.Resources.Load("Old"); } }'
    )
    assert await engine.reconcile()
    assert {edge["target"] for edge in store.query(caller)["edges"]} == {old}
    editor.events.append({"revision": 4, "kind": "addressables_catalog"})
    editor.snapshot = None
    original = engine.collect
    added = False

    async def collect(action, **params):
        nonlocal added
        if action == "inventory" and not added:
            added = True
            if later_page:
                editor.event("Assets/Resources/Old.prefab")
                editor.event("Assets/Resources/New.prefab")
            editor.add(
                3, "Assets/Caller.cs", 'class C { void M() { UnityEngine.Resources.Load("New"); } }'
            )
        return await original(action, **params)

    engine.collect = collect
    if resume:
        editor.fail_offset = 2
        with pytest.raises(OSError, match="interrupted page"):
            await engine.reconcile()
        editor.fail_offset = None
        store = GraphStore(store.path, store.scope)
        workspace = GraphWorkspace(store)
        engine = Reconciler(workspace, editor, allowed)
    assert await engine.reconcile()
    assert {edge["target"] for edge in store.query(caller)["edges"]} == {new}


@pytest.mark.asyncio
async def test_addressables_catalog_replay_handles_old_snapshot_without_loop(setup):
    store, _, editor, engine = setup
    target = editor.add(1, "Assets/A.prefab", keys=[{"scheme": "addressables", "value": "old"}])
    caller = editor.add(
        2,
        "Assets/A.cs",
        'using UnityEngine.AddressableAssets; class C { void M() { Addressables.LoadAssetAsync<object>("new"); } }',
    )
    await engine.reconcile()
    assert not store.query(caller)["edges"]
    editor.assets[target[6:]]["keys"] = [{"scheme": "addressables", "value": "new"}]
    editor.events.append({"revision": len(editor.events) + 1, "kind": "addressables_catalog"})
    assert await asyncio.wait_for(engine.reconcile(), watchdog_timeout())
    assert {edge["target"] for edge in store.query(caller)["edges"]} == {target}


@pytest.mark.asyncio
async def test_external_changes_deletion_and_mapping_revision_are_automatic(
    setup, tmp_path, monkeypatch
):
    store, workspace, editor, engine = setup
    target = editor.add(
        1, "Assets/Resources/Fixture.prefab", keys=[{"scheme": "resources", "value": "Fixture"}]
    )
    root = tmp_path / "settings"
    root.mkdir()
    path = root / "a.json"
    path.write_text(json.dumps({"path": "Fixture"}))
    config = {
        "root": str(root),
        "include": ["*.json"],
        "mappings": [{"field": "/path", "scheme": "resources"}],
    }
    store.set_source("external:settings", config, expected_version=0)
    assert await engine.reconcile()
    assert len(store.query(target, direction="incoming")["edges"]) == 1
    from services.reference_graph.external import ExternalSource

    original = ExternalSource.read
    monkeypatch.setattr(
        ExternalSource, "read", lambda *_: pytest.fail("Idle file was loaded again")
    )
    await engine.reconcile()
    monkeypatch.setattr(ExternalSource, "read", original)
    path.write_text('{"path":"missing"}')
    await engine.reconcile()
    assert not store.query(target, direction="incoming")["edges"]
    path.write_text('{"other":"Fixture"}')
    config["mappings"] = [{"field": "/other", "scheme": "resources"}]
    store.set_source("external:settings", config, expected_version=1)
    await engine.reconcile()
    assert len(store.query(target, direction="incoming")["edges"]) == 1
    path.unlink()
    await engine.reconcile()
    assert not store.query(target, direction="incoming")["edges"]
    assert not workspace.external_inputs("external:settings")


@pytest.mark.asyncio
async def test_cancel_waits_for_owned_thread_before_returning():
    started, release = threading.Event(), threading.Event()

    def operation():
        started.set()
        release.wait(watchdog_timeout())
        return "finished"

    task = asyncio.create_task(drained_thread(operation))
    await asyncio.to_thread(started.wait, watchdog_timeout())
    task.cancel()
    await asyncio.sleep(0)
    assert not task.done()
    release.set()
    with pytest.raises(asyncio.CancelledError):
        await task


@pytest.mark.asyncio
async def test_cancelled_external_enumeration_drains_only_inflight_entry(
    setup, tmp_path, monkeypatch
):
    import os
    from pathlib import Path

    _, workspace, _, engine = setup
    root = tmp_path / "external"
    root.mkdir()
    for number in range(64):
        (root / f"ignored-{number}.txt").write_text("ignored")
    workspace.set_source(
        "external:fixture", {"root": str(root), "include": ["*.json"]}, expected_version=0
    )
    entered, release, exited = (threading.Event() for _ in range(3))
    scanned = []
    scandir = os.scandir

    @contextmanager
    def held_directory(path):
        with scandir(path) as iterator:
            if Path(path) != root:
                yield iterator
                return

            def entries():
                for entry in iterator:
                    scanned.append(entry.name)
                    if len(scanned) == 3:
                        entered.set()
                        assert release.wait(watchdog_timeout())
                    yield entry

            try:
                yield entries()
            finally:
                if entered.is_set():
                    exited.set()

    monkeypatch.setattr(os, "scandir", held_directory)
    attempt = asyncio.create_task(engine.reconcile())
    try:
        assert await asyncio.to_thread(entered.wait, watchdog_timeout())
        attempt.cancel()
        assert await asyncio.to_thread(engine.stopped.wait, watchdog_timeout())
        attempt.cancel()
        await asyncio.sleep(0)
        assert not attempt.done()
        assert not workspace.acquire("replacement")
    finally:
        release.set()
        result = await asyncio.gather(attempt, return_exceptions=True)
    assert isinstance(result[0], asyncio.CancelledError)
    assert exited.is_set()
    assert len(scanned) == 3, "Cancellation drained unrelated nonmatching entries"
    assert workspace.acquire("replacement")
    workspace.release("replacement")


@pytest.mark.asyncio
@pytest.mark.parametrize("trigger", ["cancel", "deadline", "budget"])
async def test_parser_cancellation_drains_owned_work_without_saving_facts(
    setup, monkeypatch, trigger
):
    import services.reference_graph.analysis as analysis
    from services.reference_graph.collection_protocol import CollectionBudgetExceeded

    _, workspace, editor, engine = setup
    editor.add(1, "Assets/Keys.cs", 'class Keys { const string Key="value"; }')
    entered, release, observed, exited = (threading.Event() for _ in range(4))
    tokenize, saved = analysis._tokens, []
    real_timeout, deadline = asyncio.timeout, None

    def capture_timeout(delay):
        nonlocal deadline
        deadline = real_timeout(delay)
        return deadline

    def held_tokens(source, check=lambda: None):
        calls = 0

        def checkpoint():
            nonlocal calls
            calls += 1
            if calls == 3:
                entered.set()
                assert release.wait(watchdog_timeout())
            try:
                check()
            except (RuntimeError, CollectionBudgetExceeded):
                observed.set()
                raise

        try:
            return tokenize(source, checkpoint)
        finally:
            exited.set()

    monkeypatch.setattr(analysis, "_tokens", held_tokens)
    monkeypatch.setattr(asyncio, "timeout", capture_timeout)
    monkeypatch.setattr(workspace, "save_document", lambda *args: saved.append(args))
    attempt = asyncio.create_task(engine.reconcile())
    try:
        assert await asyncio.to_thread(entered.wait, watchdog_timeout())
        if trigger == "budget":
            engine._budget.started -= engine.limits.max_seconds + 1
        elif trigger == "deadline":
            deadline.reschedule(asyncio.get_running_loop().time())
        else:
            attempt.cancel()
        if trigger != "budget":
            assert await asyncio.to_thread(engine.stopped.wait, watchdog_timeout())
            # A repeated cancellation must not abandon the held physical parser.
            if trigger == "cancel":
                attempt.cancel()
                await asyncio.sleep(0)
        assert not attempt.done()
        assert not workspace.acquire("replacement")
        assert not saved
    finally:
        release.set()
        result = await asyncio.gather(attempt, return_exceptions=True)
    assert isinstance(
        result[0], asyncio.CancelledError if trigger == "cancel" else CollectionBudgetExceeded
    )
    assert observed.is_set() and exited.is_set()
    assert not saved
    assert workspace.acquire("replacement")
    workspace.release("replacement")


@pytest.mark.asyncio
async def test_replaced_worker_cannot_readmit_completed_analysis(setup):
    store, workspace, editor, engine = setup
    owner = editor.add(1, "Assets/A.cs", 'class C { void M() { Resources.Load("missing"); } }')
    assert await engine.reconcile()
    documents = workspace.documents()
    rules = store.rules_state()
    index = engine._build_index(documents, workspace.catalog(), rules)
    before = store.status()
    assert workspace.acquire("replacement")
    with pytest.raises(RevisionConflict):
        engine._analyze_batch(documents, index, rules["revision"])
    assert store.status() == before
    workspace.release("replacement")
    assert await engine.reconcile()
    assert workspace.diagnostics(owner)["coverage"][0]["state"] == "ready"
    assert store.status()["queue_idle"]


@pytest.mark.asyncio
async def test_cancellation_during_lease_acquisition_does_not_orphan_worker(setup, monkeypatch):
    _, workspace, _, engine = setup
    entered, release = threading.Event(), threading.Event()
    original = workspace.acquire

    def held_acquire(owner):
        result = original(owner)
        entered.set()
        release.wait(watchdog_timeout())
        return result

    monkeypatch.setattr(workspace, "acquire", held_acquire)
    task = asyncio.create_task(engine.reconcile())
    try:
        assert await asyncio.to_thread(entered.wait, watchdog_timeout())
        task.cancel()
    finally:
        release.set()
    with pytest.raises(asyncio.CancelledError):
        await task
    assert original("next")
    workspace.release("next")


@pytest.mark.asyncio
async def test_external_traversal_uses_attempt_item_budget(setup, tmp_path):
    from services.reference_graph.collection_protocol import (
        CollectionBudgetExceeded,
        CollectionLimits,
    )

    _, workspace, _, engine = setup
    root = tmp_path / "settings"
    root.mkdir()
    (root / "a.json").write_text("[" + ",".join(["0"] * 100) + "]")
    workspace.set_source(
        "external:settings", {"root": str(root), "include": ["*.json"]}, expected_version=0
    )
    engine.limits = CollectionLimits(max_items=20)
    with pytest.raises(CollectionBudgetExceeded, match="max_items=20"):
        await engine.reconcile()


@pytest.mark.asyncio
async def test_interrupted_forced_external_analysis_resumes_without_file_change(
    setup, tmp_path, monkeypatch
):
    import services.reference_graph.reconcile as module

    store, workspace, _, engine = setup
    root = tmp_path / "settings"
    root.mkdir()
    (root / "a.json").write_text('{"path":"missing"}')
    workspace.set_source(
        "external:settings", {"root": str(root), "include": ["*.json"]}, expected_version=0
    )
    assert await engine.reconcile()
    original = module.document_events

    def interrupted(*_, **__):
        raise ValueError("interrupted after admission")

    monkeypatch.setattr(module, "document_events", interrupted)
    assert not await engine.reconcile(force_external=True)
    assert not store.status()["queue_idle"]
    monkeypatch.setattr(module, "document_events", original)
    assert await engine.reconcile()
    assert store.status()["queue_idle"]


@pytest.mark.asyncio
async def test_addressables_observer_error_never_claims_current(setup):
    _, workspace, editor, _ = setup
    editor.add(1, "Assets/A.asset")

    async def collect(action, **params):
        data = await editor(action, **params)
        if action == "status":
            data["addressables_event_error"] = "observer unavailable"
        return data

    assert not await Reconciler(workspace, collect, allowed).reconcile()
    assert workspace.counts()["assets"] == 1
    assert workspace.progress()["phase"] == "changes_pending"


@pytest.mark.asyncio
async def test_unchanged_reimport_recovers_wrapper_and_dependent_evidence(setup):
    store, _, editor, engine = setup
    editor.add(1, "Assets/Resources/One.prefab", keys=[{"scheme": "resources", "value": "One"}])
    wrapper = editor.add(
        2,
        "Assets/Loader.cs",
        'using UnityEngine; class Loader { public static Object Get() => Resources.Load("One"); }',
    )
    caller = editor.add(3, "Assets/Caller.cs", "class Caller { void Go() { Loader.Get(); } }")
    assert await engine.reconcile()
    expected = {owner: store.query(owner)["edges"] for owner in (wrapper, caller)}
    editor.event("Assets/Loader.cs")
    assert await engine.reconcile()
    assert store.status()["queue_idle"]
    assert {owner: store.query(owner)["edges"] for owner in (wrapper, caller)} == expected


@pytest.mark.asyncio
async def test_bad_source_does_not_starve_good_assets_and_repair_bypasses_backoff(setup):
    store, workspace, editor, engine = setup
    bad = editor.add(1, "Assets/Bad.cs", "class Bad {}")
    editor.failed_sources.add(bad[6:])
    target = editor.add(
        2, "Assets/Resources/One.prefab", keys=[{"scheme": "resources", "value": "One"}]
    )
    good = editor.add(
        3,
        "Assets/Good.cs",
        'using UnityEngine; class Good { void Go() { Resources.Load("One"); } }',
    )
    assert not await engine.reconcile()
    assert store.query(good)["edges"][0]["target"] == target
    assert store.status()["errors"]
    assert workspace.diagnostics(bad)["issues"][0]["reason"] == "collection_failed"
    restored = GraphWorkspace(GraphStore(store.path, store.scope))
    assert restored.counts()["failed_assets"] == 1
    editor.calls.clear()
    assert not await engine.reconcile()
    assert not [params for action, params in editor.calls if action == "source"]
    editor.failed_sources.remove(bad[6:])
    editor.event("Assets/Bad.cs")
    assert await engine.reconcile()
    assert workspace.counts()["failed_assets"] == 0
    assert store.status()["queue_idle"]


@pytest.mark.asyncio
async def test_failed_wrapper_keeps_previous_dependents_stale_until_repaired(setup):
    store, _, editor, engine = setup
    editor.add(1, "Assets/Resources/One.prefab", keys=[{"scheme": "resources", "value": "One"}])
    wrapper = editor.add(
        2,
        "Assets/Loader.cs",
        'using UnityEngine; class Loader { public static Object Get() => Resources.Load("One"); }',
    )
    caller = editor.add(3, "Assets/Caller.cs", "class Caller { void Go() { Loader.Get(); } }")
    assert await engine.reconcile()
    previous = editor.sources[wrapper[6:]]
    editor.failed_sources.add(wrapper[6:])
    editor.event("Assets/Loader.cs")
    assert not await engine.reconcile()
    assert store.query(caller)["edges"][0]["stale"]
    assert not await engine.reconcile()
    assert store.query(caller)["edges"][0]["stale"]
    editor.failed_sources.remove(wrapper[6:])
    editor.sources[wrapper[6:]] = previous
    editor.event("Assets/Loader.cs")
    assert await engine.reconcile()
    assert not store.query(caller)["edges"][0]["stale"]


@pytest.mark.asyncio
async def test_same_byte_wrapper_repair_rechecks_new_callers_added_during_failure(setup):
    store, _, editor, engine = setup
    target = editor.add(
        1, "Assets/Resources/One.prefab", keys=[{"scheme": "resources", "value": "One"}]
    )
    wrapper = editor.add(
        2,
        "Assets/Loader.cs",
        'using UnityEngine; class Loader { public static Object Get() => Resources.Load("One"); }',
    )
    assert await engine.reconcile()
    original = editor.sources[wrapper[6:]]
    editor.failed_sources.add(wrapper[6:])
    editor.event("Assets/Loader.cs")
    assert not await engine.reconcile()
    caller = editor.add(3, "Assets/Caller.cs", "class Caller { void Go() { Loader.Get(); } }")
    editor.event("Assets/Caller.cs")
    assert not await engine.reconcile()
    editor.failed_sources.remove(wrapper[6:])
    editor.sources[wrapper[6:]] = original
    editor.event("Assets/Loader.cs")
    assert await engine.reconcile()
    assert store.query(caller)["edges"][0]["target"] == target


@pytest.mark.asyncio
async def test_native_collection_error_envelope_is_isolated_from_later_assets(setup, monkeypatch):
    import services.reference_graph.service as module

    store, workspace, editor, _ = setup
    bad = editor.add(1, "Assets/Bad.cs", "class Bad {}")
    target = editor.add(
        2, "Assets/Resources/One.prefab", keys=[{"scheme": "resources", "value": "One"}]
    )
    good = editor.add(
        3,
        "Assets/Good.cs",
        'using UnityEngine; class Good { void Go() { Resources.Load("One"); } }',
    )

    async def transport(_, instance, command, params, **options):
        if params["action"] == "source" and params["guid"] == bad[6:]:
            return {"success": False, "error": "reference_collection_unavailable"}
        action = params["action"]
        return {
            "success": True,
            "data": await editor(action, **{k: v for k, v in params.items() if k != "action"}),
        }

    monkeypatch.setattr(module, "send_with_unity_instance", transport)

    async def collect(action, **params):
        return await module.native_send("editor", {"action": action, **params})

    engine = Reconciler(workspace, collect, allowed)
    assert not await engine.reconcile()
    assert workspace.counts()["failed_assets"] == 1
    assert store.query(good)["edges"][0]["target"] == target


@pytest.mark.asyncio
async def test_malformed_csv_isolated_from_good_file_and_recovers_on_repair(setup, tmp_path):
    store, workspace, editor, engine = setup
    target = editor.add(
        1, "Assets/Resources/One.prefab", keys=[{"scheme": "resources", "value": "One"}]
    )
    root = tmp_path / "settings"
    root.mkdir()
    bad = root / "a.csv"
    bad.write_text('prefab\n"unterminated', encoding="utf-8")
    (root / "b.csv").write_text("prefab\nOne", encoding="utf-8")
    workspace.set_source(
        "external:settings",
        {
            "root": str(root),
            "include": ["*.csv"],
            "mappings": [{"field": "prefab", "scheme": "resources"}],
        },
        expected_version=0,
    )
    assert not await engine.reconcile()
    assert len(store.query(target, direction="incoming")["edges"]) == 1
    assert store.status()["errors"] == 1
    inputs = workspace.external_inputs("external:settings")
    assert set(inputs) == {"a.csv", "b.csv"}
    assert (
        workspace.diagnostics(inputs["a.csv"]["owner"])["issues"][0]["reason"] == "analysis_failed"
    )
    bad.write_text("prefab\nOne", encoding="utf-8")
    assert await engine.reconcile()
    assert len(store.query(target, direction="incoming")["edges"]) == 2
    assert store.status()["queue_idle"]


@pytest.mark.asyncio
async def test_supplementary_unicode_escape_is_resolved_and_persisted(setup):
    store, workspace, editor, engine = setup
    target = editor.add(
        1, "Assets/Resources/Icon.prefab", keys=[{"scheme": "resources", "value": "\U0001f600"}]
    )
    caller = editor.add(
        2,
        "Assets/Caller.cs",
        r'using UnityEngine; class Caller { void Go() { Resources.Load("\uD83D\uDE00"); } }',
    )
    assert await engine.reconcile()
    assert store.query(caller)["edges"][0]["target"] == target
    restored = GraphWorkspace(GraphStore(store.path, store.scope))
    assert restored.documents() == workspace.documents()


@pytest.mark.asyncio
@pytest.mark.parametrize("cache", ["warm", "expired", "reopened"])
async def test_partial_receiver_rebinds_unchanged_callers_after_member_edits(setup, cache):
    store, workspace, editor, engine = setup
    target = editor.add(1, "Assets/Icon.prefab", keys=[{"scheme": "resources", "value": "Icon"}])
    caller = editor.add(2, "Assets/Caller.cs", 'class Caller { void Go() { Loader.Get("Icon"); } }')
    wrapper = editor.add(
        3,
        "Assets/Loader.cs",
        "using UnityEngine; partial class Loader { "
        "public static object Get(string key) => Resources.Load(key); }",
    )
    path = "Assets/Loader.Fields.cs"

    async def check(shadowed):
        nonlocal engine
        if cache == "expired":
            engine._analysis_used = time.monotonic() - 301
        elif cache == "reopened":
            engine = Reconciler(
                GraphWorkspace(GraphStore(store.path, store.scope)), editor, allowed
            )
        assert await engine.reconcile()
        assert [edge["target"] for edge in store.query(caller)["edges"]] == (
            [] if shadowed else [target]
        )
        issues = workspace.diagnostics(wrapper)["issues"]
        assert any(issue["reason"] == "unresolved_receiver" for issue in issues) is shadowed

    await check(False)
    part = editor.add(4, path, "partial class Loader { static MyLoader Resources; }")
    await check(True)
    editor.add(4, path, "partial class Loader { static MyLoader Other; }")
    await check(False)
    editor.add(4, path, "partial class Loader { static MyLoader Resources; }")
    await check(True)
    del editor.assets[part[6:]]
    editor.event(path, deleted=True)
    await check(False)


@pytest.mark.asyncio
async def test_v12_partial_facts_are_reparsed_before_reusing_their_published_edges(setup):
    store, workspace, editor, engine = setup
    target = editor.add(1, "Assets/Icon.prefab", keys=[{"scheme": "resources", "value": "Icon"}])
    caller = editor.add(
        2,
        "Assets/Use.cs",
        'using UnityEngine; partial class Use { void Run() { Resources.Load("Icon"); } }',
    )
    part = editor.add(3, "Assets/Fields.cs", "partial class Use { MyLoader Resources; }")
    assert await engine.reconcile()
    assert workspace.acquire(engine.worker)
    for row in workspace.documents([caller, part]):
        data = row["data"]
        data["version"] = 12
        del data["partial_fields"]
        for call in data["calls"]:
            del call["receiver_fields"]
        workspace.save_document(engine.worker, row["owner"], "csharp", row["fingerprint"], data)
    with store._connect(write=True) as db:
        workspace._set(db, "analysis_version", 12)
    await engine._analysis()
    assert [edge["target"] for edge in store.query(caller)["edges"]] == [target]
    workspace.release(engine.worker)

    editor.calls.clear()
    assert await engine.reconcile()
    assert not store.query(caller)["edges"]
    assert {p["guid"] for action, p in editor.calls if action == "source"} == {
        caller[6:],
        part[6:],
    }
    editor.calls.clear()
    assert await engine.reconcile()
    assert not any(action == "source" for action, _ in editor.calls)


@pytest.mark.asyncio
async def test_analysis_upgrade_reparses_old_facts_once_without_native_import(setup):
    store, workspace, editor, engine = setup
    editor.add(1, "Assets/Resources/One.prefab", keys=[{"scheme": "resources", "value": "One"}])
    caller = editor.add(
        2,
        "Assets/Caller.cs",
        'using UnityEngine; class Caller { void Go() { Resources.Load("One"); } }',
    )
    assert await engine.reconcile()
    with store._connect(write=True) as connection:
        workspace._set(connection, "analysis_version", 1)
        connection.execute(
            "UPDATE graph_documents SET payload=json_remove(payload,'$.imports','$.version')"
        )
    editor.calls.clear()
    assert await engine.reconcile()
    assert any(action == "source" for action, _ in editor.calls)
    assert workspace.documents()[0]["data"]["version"] == ANALYSIS_VERSION
    assert store.query(caller)["edges"]
    editor.calls.clear()
    assert await engine.reconcile()
    assert not any(action == "source" for action, _ in editor.calls)


@pytest.mark.asyncio
async def test_analysis_upgrade_rechecks_unchanged_external_keys(setup, tmp_path):
    store, workspace, editor, engine = setup
    target = editor.add(
        1, "Assets/Resources/One.prefab", keys=[{"scheme": "resources", "value": "One"}]
    )
    root = tmp_path / "settings"
    root.mkdir()
    (root / "a.json").write_text('{"prefab":"one"}', encoding="utf-8")
    workspace.set_source(
        "external:settings", {"root": str(root), "include": ["*.json"]}, expected_version=0
    )
    assert await engine.reconcile()
    previous_key = _hash(
        (1, store.rules_state()["revision"], workspace.state("catalog_revision", 0))
    )
    with store._connect(write=True) as connection:
        # Simulate a ready v1 scan that could not resolve the lower-case key.
        connection.execute("DELETE FROM edges WHERE provider='external:settings'")
        connection.execute("UPDATE graph_external SET analysis_key=?", (previous_key,))
        workspace._set(connection, "analysis_version", 1)
        store._bump(connection)
    assert not store.query(target, direction="incoming")["edges"]
    assert await engine.reconcile()
    assert len(store.query(target, direction="incoming")["edges"]) == 1


@pytest.mark.asyncio
@pytest.mark.parametrize("mapped", [False, True])
async def test_external_guid_rechecks_unchanged_source_after_upgrade_and_catalog_delta(
    setup, tmp_path, mapped
):
    store, workspace, editor, engine = setup
    number = 0xABCD
    guid = f"{number:032X}"
    path = "Assets/Icon.prefab"
    target = editor.add(number, path)
    root = tmp_path / "settings"
    root.mkdir()
    (root / "a.json").write_text(json.dumps({"prefab": guid}), encoding="utf-8")
    mappings = [{"field": "/prefab", "scheme": "guid"}] if mapped else []
    provider = "external:settings"
    workspace.set_source(
        provider,
        {"root": str(root), "include": ["*.json"], "mappings": mappings},
        expected_version=0,
    )
    assert await engine.reconcile()
    previous_key = _hash(
        (
            11,
            1,
            workspace.policy()["version"],
            store.rules_state()["revision"],
            workspace.state("catalog_revision", 0),
        )
    )
    with store._connect(write=True) as connection:
        # Recreate the cached v11 omission for the same file and catalog.
        connection.execute("DELETE FROM edges WHERE provider=?", (provider,))
        connection.execute("UPDATE graph_external SET analysis_key=?", (previous_key,))
        workspace._set(connection, "analysis_version", 11)
        store._bump(connection)
    assert not store.query(target, direction="incoming")["edges"]
    assert await engine.reconcile()
    assert [edge["key"] for edge in store.query(target, direction="incoming")["edges"]] == [guid]

    del editor.assets[guid.lower()]
    editor.event(path, deleted=True)
    assert await engine.reconcile()
    assert not store.query(target, direction="incoming")["edges"]
    editor.add(number, path)
    assert await engine.reconcile()
    assert [edge["key"] for edge in store.query(target, direction="incoming")["edges"]] == [guid]


@pytest.mark.asyncio
async def test_external_decode_failure_does_not_skip_later_files(setup, tmp_path):
    store, workspace, editor, engine = setup
    target = editor.add(
        1, "Assets/Resources/One.prefab", keys=[{"scheme": "resources", "value": "One"}]
    )
    root = tmp_path / "settings"
    root.mkdir()
    (root / "a.json").write_bytes(b'{"prefab":"\xff"}')
    (root / "b.json").write_text('{"prefab":"One"}', encoding="utf-8")
    workspace.set_source(
        "external:settings", {"root": str(root), "include": ["*.json"]}, expected_version=0
    )
    assert not await engine.reconcile()
    assert len(store.query(target, direction="incoming")["edges"]) == 1
    assert store.status()["errors"] == 1


@pytest.mark.asyncio
@pytest.mark.parametrize("constant", ["NaN", "Infinity", "-Infinity"])
async def test_nonstandard_json_constant_keeps_only_prior_evidence_stale(setup, tmp_path, constant):
    store, workspace, editor, engine = setup
    previous, replacement, sibling = [
        editor.add(
            index,
            f"Assets/Resources/{name}.prefab",
            keys=[{"scheme": "resources", "value": name}],
        )
        for index, name in enumerate(("Old", "New", "NaN"), start=1)
    ]
    root = tmp_path / "settings"
    root.mkdir()
    document = root / "a.json"
    document.write_text('{"prefab":"Old"}', encoding="utf-8")
    provider = "external:settings"
    workspace.set_source(
        provider,
        {
            "root": str(root),
            "include": ["*.json"],
            "mappings": [{"field": "/prefab", "scheme": "resources"}],
        },
        expected_version=0,
    )
    assert await engine.reconcile()
    [prior_edge] = store.query(previous, direction="incoming")["edges"]
    assert not prior_edge["stale"]

    document.write_text(f'{{"prefab":"New","numeric":{constant}}}', encoding="utf-8")
    (root / "b.json").write_text('{"prefab":"NaN","numeric":1.25e+8}', encoding="utf-8")
    assert not await engine.reconcile()

    [old_edge] = store.query(previous, direction="incoming")["edges"]
    assert old_edge["id"] == prior_edge["id"] and old_edge["stale"]
    assert not store.query(replacement, direction="incoming")["edges"]
    [sibling_edge] = store.query(sibling, direction="incoming")["edges"]
    assert sibling_edge["key"] == "NaN" and not sibling_edge["stale"]
    assert workspace.provider_status()[provider]["failed_files"] == 1


@pytest.mark.asyncio
@pytest.mark.parametrize("offset", [0, -1, True, 1.0, "2", 2**63, 257])
async def test_inventory_rejects_invalid_continuation_before_recording(setup, offset):
    _, workspace, editor, _ = setup
    editor.add(1, "Assets/One.asset")

    async def collect(action, **params):
        if len(editor.calls) > 20:
            raise AssertionError("Collector exceeded the bounded malicious fixture")
        page = await editor(action, **params)
        if action == "inventory":
            page["next_offset"] = offset
        return page

    engine = Reconciler(workspace, collect, allowed)
    with pytest.raises(RevisionConflict):
        await asyncio.wait_for(engine.reconcile(), watchdog_timeout())
    assert workspace.counts()["assets"] == 0
    assert not workspace.progress().get("initialized")
    assert workspace.acquire("replacement")
    workspace.release("replacement")


@pytest.mark.asyncio
async def test_inventory_rejects_overlapping_guid_pages_without_finishing_census(setup):
    _, workspace, editor, _ = setup
    editor.add(1, "Assets/One.asset")
    editor.add(2, "Assets/Two.asset")
    editor.add(3, "Assets/Three.asset")

    async def collect(action, **params):
        if len(editor.calls) > 20:
            raise AssertionError("Collector exceeded the bounded malicious fixture")
        page = await editor(action, **params)
        if action == "inventory" and params["offset"]:
            page["assets"] = [editor.assets[f"{1:032x}"]]
        return page

    with pytest.raises(RevisionConflict):
        await Reconciler(workspace, collect, allowed).reconcile()
    assert workspace.counts()["assets"] == 2
    assert not workspace.progress().get("initialized")


@pytest.mark.asyncio
@pytest.mark.parametrize("next_offset", [0, -1, True, "1", 2, 2**63])
async def test_dependency_stream_rejects_nonprogress_and_inexact_offsets(setup, next_offset):
    store, workspace, editor, _ = setup
    owner = editor.add(1, "Assets/Owner.asset")

    async def collect(action, **params):
        if len(editor.calls) > 20:
            raise AssertionError("Collector exceeded the bounded malicious fixture")
        page = await editor(action, **params)
        if action == "dependencies":
            page.update(targets=[f"{2:032x}"], next_offset=next_offset)
        return page

    with pytest.raises(RevisionConflict):
        await asyncio.wait_for(
            Reconciler(workspace, collect, allowed).reconcile(), watchdog_timeout()
        )
    assert not store.query(owner)["edges"]
    assert workspace.dirty_assets()


@pytest.mark.asyncio
async def test_dependency_stream_rejects_overlap_without_publishing_partial_edges(setup):
    store, workspace, editor, _ = setup
    owner = editor.add(1, "Assets/Owner.asset")

    async def collect(action, **params):
        if len(editor.calls) > 20:
            raise AssertionError("Collector exceeded the bounded malicious fixture")
        page = await editor(action, **params)
        if action == "dependencies":
            page.update(targets=[f"{2:032x}"], next_offset=params["offset"] + 1)
        return page

    with pytest.raises(RevisionConflict):
        await asyncio.wait_for(
            Reconciler(workspace, collect, allowed).reconcile(), watchdog_timeout()
        )
    assert not store.query(owner)["edges"]
    assert workspace.dirty_assets()


@pytest.mark.asyncio
@pytest.mark.parametrize("next_offset", [0, -1, True, "37", 38, 2**63])
async def test_source_rejects_invalid_byte_continuations_before_decode(
    setup, monkeypatch, next_offset
):
    _, workspace, editor, _ = setup
    owner = editor.add(1, "Assets/Owner.cs", "class Owner {}")
    decoded = False
    original_decode = base64.b64decode

    def decode(*args, **kwargs):
        nonlocal decoded
        decoded = True
        return original_decode(*args, **kwargs)

    async def collect(action, **params):
        if len(editor.calls) > 20:
            raise AssertionError("Collector exceeded the bounded malicious fixture")
        page = await editor(action, **params)
        if action == "source":
            page["next_offset"] = next_offset
        return page

    monkeypatch.setattr(base64, "b64decode", decode)
    with pytest.raises(RevisionConflict):
        await asyncio.wait_for(
            Reconciler(workspace, collect, allowed).reconcile(), watchdog_timeout()
        )
    assert not decoded
    assert not workspace.documents([owner])


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "has_more,next_after", [(True, 0), ("false", 0), (1, 0), (True, True), (True, 2**63)]
)
async def test_changes_rejects_nonprogress_and_adversarial_types(setup, has_more, next_after):
    _, workspace, editor, engine = setup
    assert await engine.reconcile()

    async def collect(action, **params):
        if len(editor.calls) > 20:
            raise AssertionError("Collector exceeded the bounded malicious fixture")
        page = await editor(action, **params)
        if action == "changes":
            page.update(has_more=has_more, next_after=next_after)
        return page

    with pytest.raises(RevisionConflict):
        await asyncio.wait_for(
            Reconciler(workspace, collect, allowed).reconcile(), watchdog_timeout()
        )
    assert workspace.progress()["phase"] == "error"


@pytest.mark.asyncio
async def test_aggregate_page_budget_preserves_census_checkpoint_and_resumes(setup):
    from services.reference_graph.collection_protocol import (
        CollectionBudgetExceeded,
        CollectionLimits,
    )

    _, workspace, editor, _ = setup
    for number in range(8):
        editor.add(number, f"Assets/{number}.asset")
    engine = Reconciler(workspace, editor, allowed, limits=CollectionLimits(max_pages=4))
    with pytest.raises(CollectionBudgetExceeded, match="max_pages=4"):
        await engine.reconcile()
    assert workspace.counts()["assets"] == 4
    assert workspace.progress()["census"]["offset"] == 4
    assert workspace.progress()["phase"] == "error"
    assert not workspace.progress().get("initialized")
    assert workspace.acquire("replacement")
    workspace.release("replacement")
    assert await Reconciler(workspace, editor, allowed).reconcile()
    assert workspace.counts()["assets"] == 8
    assert workspace.progress()["phase"] == "idle"


@pytest.mark.asyncio
@pytest.mark.parametrize("limit", ["max_items", "max_bytes"])
async def test_aggregate_inventory_budgets_reject_before_database_write(setup, limit):
    from services.reference_graph.collection_protocol import (
        CollectionBudgetExceeded,
        CollectionLimits,
    )

    _, workspace, editor, _ = setup
    for number in range(2):
        editor.add(number, f"Assets/{number}.asset")
    limits = CollectionLimits(**{limit: 1 if limit == "max_items" else 250})
    with pytest.raises(CollectionBudgetExceeded, match=limit):
        await Reconciler(workspace, editor, allowed, limits=limits).reconcile()
    assert workspace.counts()["assets"] == 0
    assert not workspace.progress().get("initialized")


@pytest.mark.asyncio
async def test_source_memory_budget_rejects_before_decoding_or_saving(setup, monkeypatch):
    from services.reference_graph.collection_protocol import (
        CollectionLimits,
    )

    _, workspace, editor, _ = setup
    owner = editor.add(1, "Assets/Owner.cs", "class Owner {}")
    monkeypatch.setattr(
        base64, "b64decode", lambda *args, **kwargs: pytest.fail("Decoded over budget")
    )
    engine = Reconciler(workspace, editor, allowed, limits=CollectionLimits(max_source_bytes=10))
    assert not await engine.reconcile()
    assert not workspace.documents([owner])
    assert not workspace.dirty_assets()
    assert workspace.counts()["failed_assets"] == 1
    assert "max_source_bytes=10" in str(workspace.diagnostics(owner))


@pytest.mark.asyncio
async def test_dependency_memory_budget_keeps_previous_edges_and_backoff(setup):
    from services.reference_graph.collection_protocol import (
        CollectionLimits,
    )

    store, workspace, editor, _ = setup
    owner = editor.add(1, "Assets/Owner.asset")
    growing = False

    async def collect(action, **params):
        page = await editor(action, **params)
        if action == "dependencies" and params["guid"] == owner[6:]:
            offset = params["offset"]
            page.update(
                targets=[f"{offset + 2 if growing else 9:032x}"],
                next_offset=offset + 1 if growing and offset < 2 else None,
            )
        return page

    assert await Reconciler(workspace, collect, allowed).reconcile()
    assert {row["target"] for row in store.query(owner)["edges"]} == {"asset:" + f"{9:032x}"}
    growing = True
    editor.event("Assets/Owner.asset")
    healthy = editor.add(2, "Assets/Healthy.asset")
    engine = Reconciler(
        workspace, collect, allowed, limits=CollectionLimits(max_dependency_items=2)
    )
    assert not await engine.reconcile()
    remaining = store.query(owner)["edges"]
    assert {row["target"] for row in remaining} == {"asset:" + f"{9:032x}"}
    assert all(row["stale"] for row in remaining)
    assert not workspace.dirty_assets()
    assert workspace.counts()["failed_assets"] == 1
    assert any(
        action == "dependencies" and params["guid"] == healthy[6:]
        for action, params in editor.calls
    )
    engine = Reconciler(
        workspace, collect, allowed, limits=CollectionLimits(max_dependency_items=3)
    )
    assert await engine.reconcile()
    assert workspace.counts()["failed_assets"] == 0
    assert {row["target"] for row in store.query(owner)["edges"]} == {
        "asset:" + f"{number:032x}" for number in (2, 3, 4)
    }


@pytest.mark.asyncio
@pytest.mark.parametrize("recovery", ["source", "limit"])
async def test_item_budget_failure_preserves_stale_evidence_and_progresses_later_assets(
    setup, recovery
):
    from services.reference_graph.collection_protocol import CollectionLimits

    # Given an existing early asset that grows past its per-item source limit.
    store, workspace, editor, engine = setup
    owner = editor.add(1, "Assets/Owner.cs", "class Owner {}")
    assert await engine.reconcile()
    old_document = workspace.documents([owner])[0]
    editor.add(1, "Assets/Owner.cs", "class Owner {" + " " * 200 + "}")
    healthy = editor.add(2, "Assets/Healthy.cs", "class Healthy {}")
    engine = Reconciler(workspace, editor, allowed, limits=CollectionLimits(max_source_bytes=50))
    # When the independent pass runs, the failing item must enter backoff.
    assert not await engine.reconcile()
    assert workspace.documents([healthy])
    assert workspace.documents([owner])[0]["data"] == old_document["data"]
    assert workspace.documents([owner])[0]["fingerprint"] == old_document["fingerprint"]
    assert workspace.documents([owner])[0]["state"] == "pending"
    assert workspace.counts()["failed_assets"] == 1
    assert "MAX_SOURCE_BYTES" in str(workspace.diagnostics(owner))
    with store._connect() as db:
        assert db.execute("SELECT retry_at FROM graph_asset_failures").fetchone()[0] > time.time()
    # Then either a source change or an operator limit change recovers immediately.
    if recovery == "source":
        editor.add(1, "Assets/Owner.cs", "class Changed {}")
    else:
        engine = Reconciler(
            workspace, editor, allowed, limits=CollectionLimits(max_source_bytes=500)
        )
    assert await engine.reconcile()
    assert workspace.counts()["failed_assets"] == 0
    assert workspace.documents([owner])[0]["fingerprint"] != old_document["fingerprint"]


@pytest.mark.asyncio
async def test_many_valid_dependency_pages_keep_all_edges(setup):
    store, workspace, editor, _ = setup
    owner = editor.add(1, "Assets/Owner.asset")
    count = 2048

    async def collect(action, **params):
        page = await editor(action, **params)
        if action == "dependencies":
            offset = params["offset"]
            page.update(
                targets=[f"{offset + 2:032x}"],
                next_offset=offset + 1 if offset + 1 < count else None,
            )
        return page

    engine = Reconciler(workspace, collect, allowed)
    assert await engine.reconcile()
    with store._connect() as connection:
        assert (
            connection.execute("SELECT COUNT(*) FROM edges WHERE owner=?", (owner,)).fetchone()[0]
            == count
        )
    assert sum(action == "dependencies" for action, _ in editor.calls) == count


@pytest.mark.asyncio
async def test_many_valid_source_pages_keep_the_complete_document(setup):
    _, workspace, editor, _ = setup
    content = "// source page\n" * 2048 + "class CompleteSource {}"
    owner = editor.add(1, "Assets/Owner.cs", content)
    engine = Reconciler(workspace, editor, allowed)
    assert await engine.reconcile()
    assert len(workspace.documents([owner])) == 1
    assert sum(action == "source" for action, _ in editor.calls) > 512


@pytest.mark.asyncio
async def test_budget_deadline_cancels_slow_collection_and_records_recoverable_error(setup):
    from services.reference_graph.collection_protocol import (
        CollectionBudgetExceeded,
        CollectionLimits,
    )

    _, workspace, editor, _ = setup
    cancelled = asyncio.Event()

    async def collect(action, **params):
        if action == "inventory":
            try:
                await asyncio.Event().wait()
            finally:
                cancelled.set()
        return await editor(action, **params)

    engine = Reconciler(workspace, collect, allowed, limits=CollectionLimits(max_seconds=1))
    with pytest.raises(CollectionBudgetExceeded, match="max_seconds=1"):
        await engine.reconcile()
    assert cancelled.is_set()
    assert workspace.progress()["phase"] == "error"
    assert not workspace.progress().get("initialized")
    assert workspace.acquire("replacement")
    workspace.release("replacement")


@pytest.mark.asyncio
@pytest.mark.parametrize("repeat_cancel", [False, True])
async def test_attempt_deadline_retains_lease_until_collector_cleanup_finishes(
    setup, repeat_cancel, monkeypatch
):
    from services.reference_graph.collection_protocol import (
        CollectionBudgetExceeded,
        CollectionLimits,
    )

    _, workspace, editor, _ = setup
    closing, release = asyncio.Event(), asyncio.Event()
    real_timeout, deadline = asyncio.timeout, None

    def capture_timeout(delay):
        nonlocal deadline
        deadline = real_timeout(delay)
        return deadline

    monkeypatch.setattr(asyncio, "timeout", capture_timeout)

    async def collect(action, **params):
        if action == "inventory":
            # Expire the real attempt scope only once the owned operation starts;
            # slow SQLite/fixture setup must not consume this test's trigger.
            assert deadline is not None
            deadline.reschedule(asyncio.get_running_loop().time())
            try:
                await asyncio.Event().wait()
            finally:
                closing.set()
                await release.wait()
        return await editor(action, **params)

    engine = Reconciler(workspace, collect, allowed, limits=CollectionLimits())
    attempt = asyncio.create_task(engine.reconcile())
    try:
        await asyncio.wait_for(closing.wait(), watchdog_timeout())
        if repeat_cancel:
            attempt.cancel()
            await asyncio.sleep(0)
            attempt.cancel()
            await asyncio.sleep(0)
        assert not attempt.done()
        assert not workspace.acquire("replacement")
    finally:
        release.set()
        result = await asyncio.gather(attempt, return_exceptions=True)
    assert isinstance(
        result[0], asyncio.CancelledError if repeat_cancel else CollectionBudgetExceeded
    )
    assert workspace.acquire("replacement")
    workspace.release("replacement")
    assert workspace.progress()["phase"] != "idle"


@pytest.mark.asyncio
@pytest.mark.parametrize("following", [1, 2])
async def test_inventory_rejects_decreasing_and_fixed_positive_offsets(setup, following):
    _, workspace, editor, _ = setup
    for number in range(3):
        editor.add(number, f"Assets/{number}.asset")

    async def collect(action, **params):
        page = await editor(action, **params)
        if action == "inventory" and params["offset"]:
            page["next_offset"] = following
        return page

    with pytest.raises(RevisionConflict):
        await Reconciler(workspace, collect, allowed).reconcile()
    assert workspace.counts()["assets"] == 2
    assert not workspace.progress().get("initialized")


@pytest.mark.asyncio
async def test_missing_source_continuation_is_rejected_before_document_publication(setup):
    _, workspace, editor, _ = setup
    owner = editor.add(1, "Assets/Owner.cs", "class Owner {}")

    async def collect(action, **params):
        page = await editor(action, **params)
        if action == "source":
            page.pop("next_offset")
        return page

    with pytest.raises(RevisionConflict, match="explicit next_offset"):
        await Reconciler(workspace, collect, allowed).reconcile()
    assert not workspace.documents([owner])


@pytest.mark.asyncio
async def test_transport_timeout_is_not_mislabeled_as_whole_attempt_budget(setup):
    _, workspace, _, _ = setup

    async def collect(*args, **kwargs):
        raise TimeoutError("Individual collector request expired")

    with pytest.raises(TimeoutError, match="Individual collector request expired"):
        await Reconciler(workspace, collect, allowed).reconcile()
    assert "max_seconds" not in workspace.progress()["error"]


@pytest.mark.parametrize(
    "name",
    [
        "max_pages",
        "max_items",
        "max_bytes",
        "max_seconds",
        "max_source_bytes",
        "max_dependency_items",
        "max_directory_entries",
    ],
)
@pytest.mark.parametrize("value", ["0", "-1", "nan", "1.5", str(2**63)])
def test_collection_operator_limits_reject_unbounded_or_invalid_settings(monkeypatch, name, value):
    from services.reference_graph.collection_protocol import CollectionLimits, ENV_PREFIX

    monkeypatch.setenv(ENV_PREFIX + name.upper(), value)
    with pytest.raises(ValueError):
        CollectionLimits.from_environment()


def test_collection_operator_can_provision_larger_limits(monkeypatch):
    from services.reference_graph.collection_protocol import CollectionLimits, ENV_PREFIX

    monkeypatch.setenv(ENV_PREFIX + "MAX_SOURCE_BYTES", str(1024**3))
    monkeypatch.setenv(ENV_PREFIX + "MAX_SECONDS", str(7 * 24 * 3600))
    limits = CollectionLimits.from_environment()
    assert limits.max_source_bytes == 1024**3
    assert limits.max_seconds == 7 * 24 * 3600


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "patch", [{"epoch": "replacement"}, {"revision": True}, {"revision": 10, "has_more": False}]
)
async def test_change_pages_reject_epoch_revision_and_completion_mismatch(setup, patch):
    _, workspace, editor, engine = setup
    assert await engine.reconcile()

    async def collect(action, **params):
        page = await editor(action, **params)
        if action == "changes":
            page.update(patch)
        return page

    with pytest.raises(RevisionConflict):
        await Reconciler(workspace, collect, allowed).reconcile()
    assert workspace.progress()["phase"] == "error"


def test_collection_offset_overflow_is_rejected_without_allocation():
    from services.reference_graph.collection_protocol import continuation, MAX_OFFSET

    with pytest.raises(RevisionConflict, match="overflowed"):
        continuation({"next_offset": None}, MAX_OFFSET, 1)


@pytest.mark.asyncio
async def test_folder_only_inventory_can_advance_across_many_empty_pages(setup):
    _, workspace, editor, _ = setup
    count = 513

    async def collect(action, **params):
        page = await editor(action, **params)
        if action == "inventory":
            following = params["offset"] + params["page_size"]
            page.update(next_offset=following if following < count * 256 else None)
        return page

    assert await Reconciler(workspace, collect, allowed).reconcile()
    assert workspace.counts()["assets"] == 0
    assert sum(action == "inventory" for action, _ in editor.calls) == count


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "patch", [{"snapshot": "replacement"}, {"epoch": "replacement"}, {"revision": 42}]
)
async def test_inventory_rejects_changed_snapshot_identity_before_recording(setup, patch):
    _, workspace, editor, _ = setup
    for number in range(3):
        editor.add(number, f"Assets/{number}.asset")

    async def collect(action, **params):
        page = await editor(action, **params)
        if action == "inventory" and params["offset"]:
            page.update(patch)
        return page

    with pytest.raises(RevisionConflict, match="snapshot changed"):
        await Reconciler(workspace, collect, allowed).reconcile()
    assert workspace.counts()["assets"] == 2
    assert not workspace.progress().get("initialized")


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "format_,source,reason",
    [
        ("unity_yaml", '%YAML 1.1\nnotes: "unterminated', "serialized_scan_incomplete"),
        ("csharp", "#if ENABLED\nclass Broken {}", "conditional_scan_incomplete"),
    ],
)
async def test_optional_scan_failure_preserves_direct_dependencies_and_is_not_retried(
    setup, format_, source, reason
):
    store, workspace, editor, engine = setup
    target = editor.add(1, "Assets/Target.asset")
    owner = editor.add(
        2, "Assets/Owner.cs" if format_ == "csharp" else "Assets/Owner.asset", source
    )
    editor.assets[owner[6:]]["source_format"] = format_
    original = editor.__call__

    async def collector(action, **params):
        page = await original(action, **params)
        if action == "dependencies" and params["guid"] == owner[6:]:
            page["targets"] = [target[6:]]
        if action == "source" and params["guid"] == owner[6:]:
            page["source_format"] = format_
            if format_ == "csharp" and params["offset"] == 0:
                page["compilation_context"] = {
                    "state": "available",
                    "assembly": "Test",
                    "defines": [],
                }
        return page

    engine._collector = collector
    assert await engine.reconcile()
    assert any(
        edge["target"] == target and edge["provider"] == "unity"
        for edge in store.query(owner)["edges"]
    )
    assert any(issue["reason"] == reason for issue in workspace.diagnostics(owner)["issues"])
    editor.calls.clear()
    assert await engine.reconcile()
    assert not [params for action, params in editor.calls if action == "source"]
    editor.sources[owner[6:]] = (
        '%YAML 1.1\n---\nnotes: "fixed"'
        if format_ == "unity_yaml"
        else "#if ENABLED\nclass Fixed {}\n#endif\n"
    ).encode()
    editor.event(editor.assets[owner[6:]]["path"])
    assert await engine.reconcile()
    assert not any(issue["reason"] == reason for issue in workspace.diagnostics(owner)["issues"])
    assert any(edge["target"] == target for edge in store.query(owner)["edges"])


@pytest.mark.asyncio
@pytest.mark.parametrize("phase", ["parser_events", "summary"])
async def test_yaml_stop_interrupts_work_and_releases_lease(setup, monkeypatch, phase):
    import services.reference_graph.analysis as analysis
    import services.reference_graph.reconcile as reconcile
    from services.reference_graph import serialized_documents

    _, workspace, editor, engine = setup
    source = "refs:\n" + ("  - {fileID: 1, guid: " + "a" * 32 + "}\n") * 100
    owner = editor.add(1, "Assets/Owner.asset", source)
    editor.assets[owner[6:]]["source_format"] = "unity_yaml"

    async def collect(action, **params):
        page = await editor(action, **params)
        if action == "source":
            page.update(
                source_format="unity_yaml",
                bytes_base64=base64.b64encode(source.encode()).decode(),
                next_offset=None,
            )
        return page

    engine._collector = collect
    monkeypatch.setattr(serialized_documents, "PAGE_BYTES", 32)
    consumed = 0

    def stop_after_three():
        nonlocal consumed
        consumed += 1
        if consumed == 3:
            with workspace.store._connect() as db:
                assert db.execute(
                    "SELECT 1 FROM graph_staging WHERE owner=? AND kind='serialized_page'", (owner,)
                ).fetchone()
            engine.stopped.set()

    if phase == "parser_events":
        parse = analysis.yaml.parse

        def watched_parse(*args, **kwargs):
            for event in parse(*args, **kwargs):
                if isinstance(event, analysis.ScalarEvent) and event.value == "guid":
                    stop_after_three()
                yield event

        monkeypatch.setattr(analysis.yaml, "parse", watched_parse)
    else:
        references = reconcile.iter_serialized_references

        def watched_summary(*args, **kwargs):
            for reference in references(*args, **kwargs):
                stop_after_three()
                yield reference

        monkeypatch.setattr(reconcile, "iter_serialized_references", watched_summary)

    with pytest.raises(RuntimeError, match="reconciliation stopped"):
        await engine.reconcile()
    assert consumed == 3
    assert not workspace.documents([owner])
    with workspace.store._connect() as db:
        assert not db.execute("SELECT 1 FROM graph_staging WHERE owner=?", (owner,)).fetchone()
        assert not db.execute(
            "SELECT 1 FROM edges WHERE owner=? AND provider='code'", (owner,)
        ).fetchone()
    assert workspace.acquire("successor")
    workspace.release("successor")


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "previous,version,dirty_yaml",
    [
        (7, 8, False),
        (7, 9, False),
        (8, 9, False),
        (6, 9, True),
        (7, 10, False),
        (8, 10, False),
        (9, 10, False),
        (6, 10, True),
        (7, 11, False),
        (8, 11, False),
        (9, 11, False),
        (10, 11, False),
        (6, 11, True),
        (6, 12, True),
        (7, 12, False),
        (11, 12, False),
        (11, 13, False),
        (12, 13, False),
        (12, 14, False),
        (13, 14, False),
        (14, 15, False),
        (7, 15, False),
        (6, 15, True),
        (15, 16, False),
        (12, 16, False),
        (6, 16, True),
        (12, 17, False),
        (16, 17, False),
        (6, 17, True),
        (16, 18, False),
        (17, 18, False),
        (18, 19, False),
        (19, 20, True),
        (7, 22, False),
        (22, 27, True),
        (23, 27, True),
        (24, 27, False),
        (26, 27, False),
        (23, 29, True),
        (24, 29, False),
        (28, 29, False),
    ],
)
async def test_analysis_version_upgrade_scopes_only_known_migration(
    setup, previous, version, dirty_yaml
):
    store, workspace, editor, engine = setup
    script = editor.add(1, "Assets/Owner.cs", "class Owner {}")
    serialized = editor.add(2, "Assets/Owner.asset", "%YAML 1.1\n---\nAsset:\n  name: owner\n")
    editor.assets[serialized[6:]]["source_format"] = "unity_yaml"
    original = editor.__call__

    async def collector(action, **params):
        page = await original(action, **params)
        if action == "source" and params["guid"] == serialized[6:]:
            page["source_format"] = "unity_yaml"
        return page

    engine._collector = collector
    assert await engine.reconcile()
    assert workspace.acquire("migration-test")
    with store._connect(write=True) as connection:
        workspace._set(connection, "analysis_version", previous)
    workspace.ensure_analysis_version("migration-test", version)
    dirty = {row["guid"] for row in workspace.dirty_assets()}
    assert script[6:] in dirty
    assert (serialized[6:] in dirty) is dirty_yaml
    manifest = workspace.document_manifest()
    assert manifest[script]["state"] == "pending"
    assert (manifest[serialized]["state"] == "pending") is dirty_yaml
    workspace.release("migration-test")


@pytest.mark.asyncio
@pytest.mark.parametrize("previous,version", [(20, 21), (20, 22), (21, 22)])
async def test_comparison_parser_and_yaml_identity_migrations_compose(setup, previous, version):
    store, workspace, editor, engine = setup
    script = editor.add(1, "Assets/Owner.cs", "class Owner {}")
    body = "%YAML 1.1\n---\nAsset:\n  ref: {fileID: 42, guid: " + script[6:] + ", type: 3}\n"
    yaml = editor.add(2, "Assets/Ref.asset", body)
    empty = editor.add(3, "Assets/Empty.asset", "%YAML 1.1\n---\nAsset: {}\n")
    for owner in (yaml, empty):
        editor.assets[owner[6:]]["source_format"] = "unity_yaml"

    async def collector(action, **params):
        page = await editor(action, **params)
        if action == "source" and params["guid"] in (yaml[6:], empty[6:]):
            page["source_format"] = "unity_yaml"
        return page

    engine._collector = collector
    assert await engine.reconcile()
    assert workspace.acquire("migration-test")
    with store._connect(write=True) as connection:
        workspace._set(connection, "analysis_version", previous)
    workspace.ensure_analysis_version("migration-test", version)
    expected = ({script} if version == 22 else set()) | ({yaml} if previous < 21 else set())
    assert {"asset:" + row["guid"] for row in workspace.dirty_assets()} == expected
    manifest = workspace.document_manifest()
    for owner in (script, yaml, empty):
        assert (manifest[owner]["state"] == "pending") is (owner in expected)
    workspace.release("migration-test")


@pytest.mark.asyncio
@pytest.mark.parametrize("version", [17, 18, 19])
async def test_v16_upgrade_rereads_binary_yaml_and_scopes_proven_yaml(setup, monkeypatch, version):
    from dataclasses import replace
    from services.reference_graph import reconcile

    store, workspace, editor, engine = setup
    script = editor.add(1, "Assets/Use.cs", "class Use {}")
    target = editor.add(2, "Assets/Target.asset")
    body = "%YAML 1.1\n---\nAsset:\n  ref: {fileID: 42, guid: " + target[6:] + ", type: 3}\n"
    proven = editor.add(3, "Assets/Proven.asset", body)
    bom = editor.add(4, "Assets/ByteOrderMark.asset", "\ufeff" + body)
    for owner in (proven, bom):
        editor.assets[owner[6:]]["source_format"] = "unity_yaml"

    async def collector(action, **params):
        page = await editor(action, **params)
        if action == "source" and params["guid"] in (proven[6:], bom[6:]):
            if legacy and params["guid"] == bom[6:]:
                return {
                    "source_format": "binary",
                    "coverage": "serialized_string_references_unavailable",
                }
            page["source_format"] = "unity_yaml"
        return page

    legacy = True
    engine._collector = collector
    parse = reconcile.parse_csharp
    with monkeypatch.context() as patch:
        patch.setattr(reconcile, "ANALYSIS_VERSION", 16)
        patch.setattr(
            reconcile, "parse_csharp", lambda *a, **kw: replace(parse(*a, **kw), version=16)
        )
        assert await engine.reconcile()
    assert workspace.state("analysis_version") == 16
    before = store.query(proven)["edges"]
    assert any(edge["target"] == target for edge in before)
    assert (
        workspace.diagnostics(bom)["issues"][0]["reason"]
        == "serialized_string_references_unavailable"
    )

    legacy = False
    editor.calls.clear()
    reopened = GraphWorkspace(GraphStore(store.path, store.scope))
    engine = Reconciler(reopened, collector, allowed)
    monkeypatch.setattr(reconcile, "ANALYSIS_VERSION", version)
    assert await engine.reconcile()
    assert reopened.store.query(proven)["edges"] == before
    assert {params["guid"] for action, params in editor.calls if action == "source"} == {
        script[6:],
        bom[6:],
    }
    assert any(
        edge["target"] == target and edge["line"] == 4
        for edge in reopened.store.query(bom)["edges"]
    )
    assert not reopened.diagnostics(bom)["issues"]


@pytest.mark.asyncio
async def test_v17_upgrade_recovers_csharp_references_and_replaces_broad_dependencies(
    setup, monkeypatch
):
    from dataclasses import replace
    from services.reference_graph import reconcile
    from services.reference_graph.analysis import CatalogLookups

    store, workspace, editor, engine = setup
    script = editor.add(
        1,
        "Assets/Use.cs",
        "class Dynamic { void M(string key) { UnityEngine.Resources.Load(key); } }\r"
        "// Comment\r"
        'class Literal { void M() { UnityEngine.Resources.Load("Icon"); } }',
    )
    target = editor.add(
        2, "Assets/Resources/Icon.prefab", keys=[{"scheme": "resources", "value": "Icon"}]
    )
    parse = reconcile.parse_csharp

    def legacy_facts(owner, path, text, **kwargs):
        # The v17 tokenizer consumed the rest of this CR-only file as a comment.
        return replace(parse(owner, path, text.partition("// Comment")[0], **kwargs), version=17)

    with monkeypatch.context() as patch:
        patch.setattr(reconcile, "ANALYSIS_VERSION", 17)
        patch.setattr(reconcile, "parse_csharp", legacy_facts)
        assert await engine.reconcile()
    assert workspace.state("analysis_version") == 17
    assert store.query(script)["edges"] == []
    with store._connect(write=True) as db:
        db.execute("INSERT INTO graph_dependencies VALUES (?,?)", (script, CatalogLookups.ANY))

    editor.calls.clear()
    reopened = GraphWorkspace(GraphStore(store.path, store.scope))
    engine = Reconciler(reopened, editor, allowed)
    assert await engine.reconcile()

    assert {params["guid"] for action, params in editor.calls if action == "source"} == {script[6:]}
    assert [(edge["target"], edge["line"]) for edge in reopened.store.query(script)["edges"]] == [
        (target, 3)
    ]

    def generation():
        with reopened.store._connect() as db:
            return db.execute(
                "SELECT generation FROM observations WHERE owner=? AND provider='code'", (script,)
            ).fetchone()[0]

    before_unrelated_change = generation()
    editor.add(3, "Assets/Art/Icon.png")
    assert await engine.reconcile()
    assert generation() == before_unrelated_change


@pytest.mark.asyncio
@pytest.mark.parametrize("format_", ["unity_yaml", "csharp"])
async def test_undecodable_optional_source_keeps_direct_evidence_and_recovers(setup, format_):
    store, workspace, editor, engine = setup
    target = editor.add(1, "Assets/Target.asset")
    path = "Assets/Owner.cs" if format_ == "csharp" else "Assets/Owner.asset"
    owner = editor.add(2, path, "initial")
    editor.assets[owner[6:]]["source_format"] = format_
    editor.sources[owner[6:]] = (
        b"%YAML 1.1\n---\nAsset: " if format_ == "unity_yaml" else b"// "
    ) + b"\xff"
    original = editor.__call__

    async def collector(action, **params):
        page = await original(action, **params)
        if action == "dependencies" and params["guid"] == owner[6:]:
            page["targets"] = [target[6:]]
        if action == "source" and params["guid"] == owner[6:]:
            page["source_format"] = format_
        return page

    engine._collector = collector
    assert await engine.reconcile()
    assert any(
        edge["target"] == target and edge["provider"] == "unity" and not edge["stale"]
        for edge in store.query(owner)["edges"]
    )
    assert any(
        issue["reason"] == "source_encoding_incomplete"
        for issue in workspace.diagnostics(owner)["issues"]
    )
    editor.calls.clear()
    assert await engine.reconcile()
    assert not [params for action, params in editor.calls if action == "source"]
    editor.sources[owner[6:]] = (
        b"%YAML 1.1\n---\nAsset: fixed\n" if format_ == "unity_yaml" else b"class Fixed {}"
    )
    editor.event(path)
    assert await engine.reconcile()
    assert not any(
        issue["reason"] == "source_encoding_incomplete"
        for issue in workspace.diagnostics(owner)["issues"]
    )
    assert any(
        edge["target"] == target and not edge["stale"] for edge in store.query(owner)["edges"]
    )


@pytest.mark.asyncio
async def test_undecodable_wrapper_does_not_leave_old_caller_edges_current(setup):
    store, workspace, editor, engine = setup
    target = editor.add(
        1, "Assets/Resources/One.prefab", keys=[{"scheme": "resources", "value": "One"}]
    )
    wrapper = editor.add(
        2,
        "Assets/Loader.cs",
        'using UnityEngine; class Loader { public static Object Get() => Resources.Load("One"); }',
    )
    caller = editor.add(3, "Assets/Caller.cs", "class Caller { void Go() { Loader.Get(); } }")
    assert await engine.reconcile()
    assert store.query(caller)["edges"][0]["target"] == target
    editor.sources[wrapper[6:]] = b"\xffinvalid"
    editor.event("Assets/Loader.cs")
    assert await engine.reconcile()
    assert not store.query(caller)["edges"]
    assert any(
        issue["reason"] == "source_encoding_incomplete"
        for issue in workspace.diagnostics(wrapper)["issues"]
    )
    assert any(
        row["coverage"] == "partial_static" for row in workspace.diagnostics(caller)["coverage"]
    )


@pytest.mark.asyncio
async def test_v36_reopens_unchanged_constraints_and_replaces_obsolete_edge(setup):
    store, workspace, editor, engine = setup
    a = editor.add(1, "Assets/Resources/One.prefab", keys=[{"scheme": "resources", "value": "One"}])
    b = editor.add(2, "Assets/Resources/Two.prefab", keys=[{"scheme": "resources", "value": "Two"}])
    editor.add(
        3,
        "Assets/Api.cs",
        'class Api { public static void Get<T>(object x) where T:class {UnityEngine.Resources.Load("One");} public static void Get<T>(T x) where T:struct {UnityEngine.Resources.Load("Two");} }',
    )
    caller = editor.add(
        4, "Assets/Caller.cs", 'class Caller {void Run(){Api.Get<string>("hello");}}'
    )
    assert await engine.reconcile()
    assert {row["target"] for row in store.query(caller)["edges"]} == {a}
    with store._connect(write=True) as db:
        workspace._set(db, "analysis_version", 36)
        db.execute("UPDATE graph_documents SET payload=json_set(payload,'$.version',36)")
        db.execute("UPDATE edges SET target=? WHERE owner=?", (b, caller))
    editor.calls.clear()
    assert await engine.reconcile()
    assert any(action == "source" for action, _ in editor.calls)
    assert {row["target"] for row in store.query(caller)["edges"]} == {a}
    assert all(row["data"]["version"] == ANALYSIS_VERSION for row in workspace.documents())


@pytest.mark.asyncio
async def test_v37_declaration_context_is_reparsed_in_a_new_store(setup):
    store, workspace, editor, engine = setup
    target = editor.add(
        1, "Assets/Resources/One.prefab", keys=[{"scheme": "resources", "value": "One"}]
    )
    editor.add(
        2,
        "Assets/Api.cs",
        "using F = global::System; class Api { public static void Get(F::String p){UnityEngine.Resources.Load(p);} }",
    )
    caller = editor.add(3, "Assets/Use.cs", 'class Use {void Run(){Api.Get("One");}}')
    assert await engine.reconcile()
    with store._connect(write=True) as db:
        workspace._set(db, "analysis_version", 37)
        db.execute("UPDATE graph_documents SET payload=json_set(payload,'$.version',37)")
        db.execute("DELETE FROM edges WHERE owner=?", (caller,))
    editor.calls.clear()
    reopened = GraphStore(store.path, store.scope)
    assert await Reconciler(GraphWorkspace(reopened), editor, allowed).reconcile()
    assert any(action == "source" for action, _ in editor.calls)
    assert [row["target"] for row in reopened.query(caller)["edges"]] == [target]
    assert all(
        row["data"]["version"] == ANALYSIS_VERSION for row in GraphWorkspace(reopened).documents()
    )


@pytest.mark.asyncio
@pytest.mark.parametrize("drafts", [0, 100, 1000])
async def test_idle_checks_and_unrelated_rule_writes_do_not_decode_disabled_drafts(
    setup, monkeypatch, drafts
):
    store, workspace, editor, engine = setup
    for index in range(drafts):
        store.put_rule(
            f"draft-{index}",
            {"call": f"Draft{index}.Load", "scheme": "resources", "enabled": False},
            expected_version=0,
        )
    assert await engine.reconcile()

    decoded = []
    actual_loads = json.loads

    def counting(*args, **kwargs):
        decoded.append(1)
        return actual_loads(*args, **kwargs)

    reads = []
    actual_state = store.rules_state
    monkeypatch.setattr(store, "rules_state", lambda **kw: reads.append(1) or actual_state(**kw))
    await engine._analysis()
    assert reads == [], "An idle check must not read saved rule bodies"

    monkeypatch.setattr(json, "loads", counting)
    store.put_rule(
        "active", {"call": "Active.Loader.Load", "scheme": "resources"}, expected_version=0
    )
    assert len(decoded) <= 2, "An unrelated registration must not decode disabled drafts"
    monkeypatch.setattr(json, "loads", actual_loads)

    with pytest.raises(ValueError, match="[Dd]uplicate"):
        store.put_rule(
            "copy", {"call": "Active.Loader.Load", "scheme": "resources"}, expected_version=0
        )
    assert store.rules_revision() == store.rules_state()["revision"]

    # When analysis does run, it reads only enabled rule bodies.
    returned = []
    monkeypatch.setattr(
        store,
        "rules_state",
        lambda **kw: returned.append((kw, actual_state(**kw))) or returned[-1][1],
    )
    assert await engine.reconcile()
    assert returned and all(kw == {"enabled_only": True} for kw, _ in returned)
    assert all([rule["id"] for rule in state["rules"]] == ["active"] for _, state in returned)
    assert len(actual_state()["rules"]) == drafts + 1


@pytest.mark.asyncio
async def test_restart_repairs_previous_key_resolutions_without_catalog_or_file_change(
    setup, tmp_path
):
    store, workspace, editor, engine = setup
    target = editor.add(
        1, "Assets/Resources/One.prefab", keys=[{"scheme": "resources", "value": "One"}]
    )
    caller = editor.add(
        2,
        "Assets/Caller.cs",
        'using UnityEngine; class Caller { void Go() { Resources.Load("One"); } }',
    )
    root = tmp_path / "settings"
    root.mkdir()
    (root / "a.json").write_text('{"prefab":"One"}', encoding="utf-8")
    workspace.set_source(
        "external:settings", {"root": str(root), "include": ["*.json"]}, expected_version=0
    )
    assert await engine.reconcile()
    expected = store.query(target, direction="incoming")["edges"]
    assert len(expected) == 2
    previous_key = _hash(
        (3, 1, workspace.policy()["version"], workspace.state("catalog_revision", 0))
    )
    with store._connect(write=True) as connection:
        connection.execute("DELETE FROM edges")
        connection.execute("UPDATE graph_external SET analysis_key=?", (previous_key,))
        workspace._set(connection, "analysis_version", 38)
        store._bump(connection)
    assert not store.query(target, direction="incoming")["edges"]
    store = GraphStore.open(tmp_path / "state", GraphScope("user", "editor", "project"))
    engine = Reconciler(GraphWorkspace(store), editor, allowed)
    editor.calls.clear()
    assert await engine.reconcile()
    assert {p["guid"] for action, p in editor.calls if action == "source"} == {caller[6:]}
    assert store.query(target, direction="incoming")["edges"] == expected
    editor.calls.clear()
    assert await engine.reconcile()
    assert not any(action == "source" for action, _ in editor.calls)


@pytest.mark.asyncio
async def test_worker_reuses_clean_writer_only_until_collection_drains(setup, monkeypatch):
    import sqlite3

    _, workspace, _, engine = setup
    handles = []

    def transaction(sql):
        with workspace.store._connect(write=True) as db:
            handles.append(db)
            db.execute(sql)

    async def collect(**_):
        await drained_thread(transaction, "SELECT 1")
        await drained_thread(transaction, "CREATE TEMP TABLE scratch(id)")
        await drained_thread(transaction, "CREATE TEMP TABLE scratch(id)")
        with pytest.raises(sqlite3.OperationalError):
            await drained_thread(transaction, "INVALID")
        await drained_thread(transaction, "SELECT 1")
        return True

    monkeypatch.setattr(engine, "_run_reconcile", collect)
    assert await engine.reconcile()
    assert handles[0] is handles[1] and handles[1] is not handles[2]
    assert handles[3] is not handles[4]
    for handle in handles:
        with pytest.raises(sqlite3.ProgrammingError, match="closed"):
            handle.execute("SELECT 1")

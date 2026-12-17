"""Real process admission, crash recovery and SQLite spill-pressure regressions."""

from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
import os
from pathlib import Path
import shutil
import sqlite3
import subprocess
import sys
from threading import Lock
from types import SimpleNamespace

import pytest

from services.reference_graph.queries import GraphQueries
from services.reference_graph.operations import overview
from services.reference_graph.store import Edge, GraphScope, GraphStore
from services.reference_graph.workspace import GraphWorkspace
from services.reference_graph.storage_budget import StorageBudgetError
from services.reference_graph.storage_budget import WriteMeter
from services.reference_graph import storage_budget
from tests.timing import watchdog_timeout


@pytest.mark.parametrize("phase", ["claim", "release"])
def test_cyclic_store_finalizer_can_reenter_directory_ownership(tmp_path, phase):
    # A child contains a deadlock if GC re-enters the process-wide ownership guard.
    script = """
from contextlib import contextmanager
import faulthandler
import gc
from pathlib import Path
import sys
import weakref
from services.reference_graph import storage_budget
from services.reference_graph.store import GraphScope, GraphStore

gc.disable()
root, phase = Path(sys.argv[1]), sys.argv[2]
scope = GraphScope('user', 'editor', 'project')
previous = GraphStore.open(root / 'previous', scope)
previous.cycle = previous
reference, finalized = weakref.ref(previous), previous._directory_owner
del previous
original = storage_budget.file_lock
collected = []

def collect_previous():
    # Only reentrant collection can deadlock the ownership guard.
    faulthandler.dump_traceback_later(float(sys.argv[3]), exit=True)
    try:
        gc.collect()
    finally:
        faulthandler.cancel_dump_traceback_later()
    assert reference() is None and not finalized.alive
    collected.append(True)

@contextmanager
def collecting_lock(path, *, wait=True):
    live = path.name.startswith(storage_budget.LIVE_PREFIX)
    if live and phase == 'claim':
        collect_previous()
    with original(path, wait=wait):
        try:
            yield
        finally:
            if live and phase == 'release':
                collect_previous()

storage_budget.file_lock = collecting_lock
current = GraphStore.open(root / 'current', scope)
if phase == 'release':
    current_finalized = current._directory_owner
    del current
    assert not current_finalized.alive
assert collected, 'The finalizer interleaving was not exercised'
storage_budget.file_lock = original
if phase == 'release':
    current = GraphStore.open(root / 'current', scope)

# Reentrant collection must preserve the other handle's live directory lock.
second = GraphStore.open(root / 'current', scope)
live_path, = (root / 'current').glob(storage_budget.LIVE_PREFIX + '*.lock')
del current
gc.collect()
try:
    with original(live_path, wait=False):
        raise AssertionError('The remaining store lost maintenance exclusion')
except BlockingIOError:
    pass
assert second.status()['backend'] == 'sqlite'
del second
gc.collect()
with original(live_path, wait=False):
    pass
print('finalization and shared directory lifetime verified')
"""
    result = subprocess.run(
        [sys.executable, "-c", script, str(tmp_path), phase, str(watchdog_timeout(10))],
        env={**os.environ, "PYTHONPATH": str(Path(__file__).parents[1] / "src")},
        capture_output=True,
        text=True,
        check=False,
        timeout=watchdog_timeout(20),
    )
    assert result.returncode == 0, result.stdout + result.stderr
    assert "finalization and shared directory lifetime verified" in result.stdout


def test_crashed_reservation_and_concurrent_processes_cannot_bypass_scope_admission(
    tmp_path, monkeypatch
):
    # Given a process that exits after durable reservation but before database creation.
    monkeypatch.setenv("UNITY_MCP_REFERENCE_GRAPH_STORAGE_MAX_SCOPES", "3")
    monkeypatch.setenv("UNITY_MCP_REFERENCE_GRAPH_STORAGE_MAX_USER_SCOPES", "2")
    crashed = GraphScope("user", "crashed", "project")
    path = tmp_path / (crashed.key + ".sqlite")
    result = subprocess.run(
        [
            sys.executable,
            "-c",
            "from pathlib import Path; import os,sys; "
            "from services.reference_graph.storage_budget import StorageBudget; "
            "StorageBudget(Path(sys.argv[1]),'user'); os._exit(23)",
            str(path),
        ],
        capture_output=True,
        text=True,
        check=False,
    )
    assert result.returncode == 23, result.stderr
    assert not path.exists()
    script = """
from pathlib import Path
import sys
from services.reference_graph.store import GraphScope, GraphStore
from services.reference_graph.storage_budget import StorageBudgetError
try:
    GraphStore.open(Path(sys.argv[1]), GraphScope('user', sys.argv[2], 'project'))
    print('accepted')
except StorageBudgetError:
    print('budget')
"""

    def open_scope(index):
        child = subprocess.run(
            [sys.executable, "-c", script, str(tmp_path), str(index)],
            capture_output=True,
            text=True,
            check=False,
        )
        assert child.returncode == 0, child.stderr
        return child.stdout.strip()

    # When independent processes rotate scope identities, then the crash still consumes its slot.
    with ThreadPoolExecutor(max_workers=4) as pool:
        outcomes = list(pool.map(open_scope, range(8)))
    assert outcomes.count("accepted") == 1
    assert outcomes.count("budget") == 7
    assert GraphStore.open(tmp_path, crashed).status()["backend"] == "sqlite"
    GraphStore.open(tmp_path, GraphScope("other", "editor", "project"))
    with pytest.raises(StorageBudgetError):
        GraphStore.open(tmp_path, GraphScope("third", "editor", "project"))


def test_unknown_ledger_is_preserved_and_linked_ledger_is_rejected(tmp_path):
    # Given an unrelated database at the operator ledger path.
    ledger = tmp_path / ".storage.sqlite"
    with closing(sqlite3.connect(ledger)) as db:
        db.execute("CREATE TABLE customer_data(value)")
        db.commit()
    before = ledger.read_bytes()

    # When a graph opens, then unrelated contents remain untouched.
    with pytest.raises(ValueError, match="not owned"):
        GraphStore.open(tmp_path, GraphScope("user", "editor", "project"))
    assert ledger.read_bytes() == before
    linked_root = tmp_path / "linked"
    linked_root.mkdir()
    os.link(ledger, linked_root / ".storage.sqlite")
    with pytest.raises(ValueError, match="regular"):
        GraphStore.open(linked_root, GraphScope("user", "editor", "project"))
    assert ledger.read_bytes() == before


@pytest.mark.parametrize("pressure", ["root", "principal"])
@pytest.mark.parametrize("legacy_write", ["grow", "rewrite"])
def test_legacy_wal_recovery_preserves_capacity_and_reservation_high_water(
    tmp_path, monkeypatch, pressure, legacy_write
):
    # Given a legitimate graph copied without a ledger, as before storage admission existed.
    monkeypatch.setenv("UNITY_MCP_REFERENCE_GRAPH_STORAGE_RESERVATION_BYTES", str(256 * 1024))
    scope = GraphScope("legacy-user", "editor", "project")
    seed = GraphStore.open(tmp_path / "seed", scope)
    seed.put_declaration("saved", "owner", Edge("target", "declared"), expected_version=0)
    saved = GraphQueries(seed).snapshot()["snapshot"]["id"]
    state = tmp_path / "legacy"
    state.mkdir()
    path = state / seed.path.name
    shutil.copyfile(seed.path, path)
    script = """
import os, sqlite3, sys
db = sqlite3.connect(sys.argv[1])
db.execute('PRAGMA journal_mode=WAL')
db.execute('PRAGMA wal_autocheckpoint=0')
db.execute('CREATE TABLE legacy_payload(data BLOB)')
if sys.argv[2] == 'grow':
    db.execute('INSERT INTO legacy_payload VALUES (zeroblob(8388608))')
    db.commit()
else:
    db.execute('INSERT INTO legacy_payload VALUES (?)', (b'a' * 300000,))
    db.commit()
    for index in range(64):
        db.execute('UPDATE legacy_payload SET data=?', (bytes([index]) * 300000,))
        db.commit()
os._exit(23)
"""
    child = subprocess.run(
        [sys.executable, "-c", script, str(path), legacy_write],
        capture_output=True,
        text=True,
        check=False,
    )
    assert child.returncode == 23, child.stderr
    assert Path(str(path) + "-wal").stat().st_size > 8 * 1024 * 1024

    # Another scope inventories the crashed file without opening its unknown contents.
    GraphStore.open(state, GraphScope("inventory-user", "editor", "project"))

    def reservation():
        with closing(sqlite3.connect(state / ".storage.sqlite")) as db:
            return db.execute(
                "SELECT capacity,reserved FROM scopes WHERE name=?", (path.name,)
            ).fetchone()

    before = reservation()
    initial = storage_budget._reservation(256 * 1024)
    if pressure == "root":
        limit = storage_budget.LEDGER_ALLOWANCE + before[1] + 2 * initial - 1
        monkeypatch.setenv("UNITY_MCP_REFERENCE_GRAPH_STORAGE_MAX_BYTES", str(limit))
        extra = GraphScope("another-user", "extra", "project")
    else:
        monkeypatch.setenv(
            "UNITY_MCP_REFERENCE_GRAPH_STORAGE_MAX_USER_BYTES", str(before[1] + initial - 1)
        )
        extra = GraphScope(scope.user_id, "extra", "project")

    # Recovery observes logical pages in the WAL before admitting this existing scope.
    recovered = GraphStore.open(state, scope)
    with recovered._connect() as db:
        logical_bytes = (
            db.execute("PRAGMA page_count").fetchone()[0]
            * db.execute("PRAGMA page_size").fetchone()[0]
        )
    admitted = reservation()
    assert admitted[0] >= logical_bytes
    assert admitted[1] >= before[1]
    assert admitted[1] >= storage_budget._reservation(admitted[0])

    # A tiny write and clean checkpoint cannot release the previous high-water charge.
    recovered.put_declaration("saved", "owner", Edge("target", "declared"), expected_version=1)
    assert reservation()[1] >= admitted[1]
    with pytest.raises(StorageBudgetError):
        GraphStore.open(state, extra)
    assert not (state / (extra.key + ".sqlite")).exists()
    if pressure == "principal":
        GraphStore.open(state, GraphScope("another-user", "extra", "project"))
    reopened = GraphStore.open(state, scope)
    assert reopened.query("owner")["edges"][0]["target"] == "target"
    assert GraphQueries(reopened).diff(saved, saved)["changes"] == []
    with reopened._connect() as db:
        expected = 8388608 if legacy_write == "grow" else 300000
        assert db.execute("SELECT length(data) FROM legacy_payload").fetchone()[0] == expected
        assert db.execute("PRAGMA integrity_check").fetchone()[0] == "ok"
    entry = SimpleNamespace(
        workspace=GraphWorkspace(reopened),
        engine=SimpleNamespace(_catalog_cache=None, _analysis_cache=None, _gate=Lock()),
        watching=False,
        active_requests=0,
    )
    assert overview(entry)["storage"]["reserved_bytes"] == reservation()[1]


def test_byte_reservations_apply_to_user_and_root_before_creating_files(tmp_path, monkeypatch):
    # Given 256 KiB main reservations (2.5 MiB including sidecar allowance),
    # 5 MiB per user and 49 MiB root including its 33 MiB ledger allowance.
    monkeypatch.setenv("UNITY_MCP_REFERENCE_GRAPH_STORAGE_RESERVATION_BYTES", str(256 * 1024))
    monkeypatch.setenv("UNITY_MCP_REFERENCE_GRAPH_STORAGE_MAX_USER_BYTES", str(5 * 1024 * 1024))
    monkeypatch.setenv("UNITY_MCP_REFERENCE_GRAPH_STORAGE_MAX_BYTES", str(49 * 1024 * 1024))
    for user in ("first", "second", "third"):
        for editor in ("one", "two"):
            GraphStore.open(tmp_path, GraphScope(user, editor, "project"))
        with pytest.raises(StorageBudgetError):
            GraphStore.open(tmp_path, GraphScope(user, "extra", "project"))

    # When another principal requests admission, then the shared byte budget also refuses it.
    with pytest.raises(StorageBudgetError):
        GraphStore.open(tmp_path, GraphScope("fourth", "editor", "project"))
    assert len(list(tmp_path.glob("[!.]*.sqlite"))) == 6
    assert (
        GraphStore.open(tmp_path, GraphScope("first", "one", "project")).status()["backend"]
        == "sqlite"
    )


def test_writer_without_preallocation_still_rolls_back_and_grows_on_actual_full(
    tmp_path, monkeypatch
):
    mib = 1024 * 1024
    monkeypatch.setenv("UNITY_MCP_REFERENCE_GRAPH_STORAGE_RESERVATION_BYTES", str(mib))
    store = GraphStore.open(tmp_path, GraphScope("user", "editor", "project"))

    def allocate():
        with store._connect(write=True, preallocate=False) as db:
            db.execute("CREATE TABLE allocating(value BLOB)")
            db.execute("INSERT INTO allocating VALUES (zeroblob(?))", (mib,))

    with pytest.raises(StorageBudgetError, match="reservation increased"):
        allocate()
    assert store._budget.capacity == 2 * mib
    allocate()
    with store._connect() as db:
        assert db.execute("SELECT length(value) FROM allocating").fetchone()[0] == mib


def test_storage_budget_does_not_read_the_collection_transfer_budget(tmp_path, monkeypatch):
    # Given independently configured transfer and persistent storage budgets.
    monkeypatch.setenv("UNITY_MCP_REFERENCE_GRAPH_MAX_BYTES", "1")
    monkeypatch.setenv("UNITY_MCP_REFERENCE_GRAPH_STORAGE_MAX_BYTES", str(47 * 1024 * 1024))
    monkeypatch.setenv("UNITY_MCP_REFERENCE_GRAPH_STORAGE_RESERVATION_BYTES", str(1024 * 1024))

    # When scopes open, storage admission uses its own 33 MiB + 2*7 MiB allowance.
    for editor in ("one", "two"):
        GraphStore.open(tmp_path, GraphScope("user", editor, "project"))
    with pytest.raises(StorageBudgetError):
        GraphStore.open(tmp_path, GraphScope("user", "three", "project"))
    assert os.environ["UNITY_MCP_REFERENCE_GRAPH_MAX_BYTES"] == "1"


def test_existing_queries_and_new_admission_do_not_rescan_the_state_directory(
    tmp_path, monkeypatch
):
    # Given an initialized durable ledger and a saved declaration.
    store = GraphStore.open(tmp_path, GraphScope("user", "editor", "project"))
    store.put_declaration("saved", "owner", Edge("target", "declared"), expected_version=0)

    def unexpected_inventory(_):
        pytest.fail("An initialized ledger must not scan the state directory again")

    # When querying/reopening/admitting another scope, then no cache-wide inventory is performed.
    monkeypatch.setattr(Path, "iterdir", unexpected_inventory)
    assert store.query("owner")["edges"][0]["target"] == "target"
    assert GraphStore.open(tmp_path, store.scope).status()["backend"] == "sqlite"
    GraphStore.open(tmp_path, GraphScope("user", "another", "project"))


@pytest.mark.parametrize("interval", [1000, 5000, 10000])
def test_many_short_statements_cannot_commit_under_pinned_reader_pressure(
    tmp_path, monkeypatch, interval
):
    # Given saved graph evidence, a small main allowance, and a pinned reader.
    monkeypatch.setenv("UNITY_MCP_REFERENCE_GRAPH_STORAGE_RESERVATION_BYTES", str(1024 * 1024))
    monkeypatch.setenv("UNITY_MCP_REFERENCE_GRAPH_STORAGE_MAX_SCOPE_BYTES", str(1024 * 1024))
    monkeypatch.setattr(storage_budget, "PROGRESS_INSTRUCTIONS", interval)
    store = GraphStore.open(tmp_path, GraphScope("user", "editor", "project"))
    store.put_declaration("saved", "owner", Edge("target", "declared"), expected_version=0)
    queries = GraphQueries(store)
    saved = queries.snapshot()["snapshot"]["id"]
    with store._connect(write=True) as db:
        db.execute("CREATE TABLE spill_fixture(id INTEGER PRIMARY KEY,payload BLOB)")
        db.execute("INSERT INTO spill_fixture VALUES (1,?)", (b"a" * 200_000,))
    with closing(sqlite3.connect(store.path)) as reader:
        reader.execute("BEGIN")
        reader.execute("SELECT * FROM spill_fixture").fetchall()
        for index in range(100):
            try:
                with store._connect(write=True) as db:
                    db.execute(
                        "UPDATE spill_fixture SET payload=? WHERE id=1",
                        (bytes([index % 251]) * 200_000,),
                    )
            except StorageBudgetError:
                break
        else:
            pytest.fail("Pinned reader did not cause write backpressure")
        with store._connect() as db:
            prior = db.execute("SELECT payload FROM spill_fixture").fetchone()[0]

        # When many short updates run in one transaction, pre-commit sampling rejects it.
        with pytest.raises(StorageBudgetError, match="sidecar budget"):
            with store._connect(write=True) as db:
                db.execute("PRAGMA cache_size=-16")
                db.executemany(
                    "UPDATE spill_fixture SET payload=? WHERE id=1",
                    ((bytes([index % 251]) * 200_000,) for index in range(500)),
                )
        assert store.query("owner")["edges"][0]["target"] == "target"
        assert queries.diff(saved, saved)["changes"] == []
        with store._connect() as db:
            assert db.execute("SELECT payload FROM spill_fixture").fetchone()[0] == prior

    # Then reader drain/restart permits retry without losing the previous declaration/snapshot.
    reopened = GraphStore.open(tmp_path, store.scope)
    assert (
        reopened.put_declaration(
            "saved", "owner", Edge("recovered", "declared"), expected_version=1
        )
        == 2
    )
    assert GraphQueries(reopened).diff(saved, saved)["changes"] == []


@pytest.mark.parametrize("interval", [1000, 5000, 10000])
def test_progress_interruption_disables_callback_before_rollback(tmp_path, monkeypatch, interval):
    # Given a real transaction that must restore its earlier deletion on interruption.
    store = GraphStore.open(tmp_path, GraphScope("user", "editor", "project"))
    monkeypatch.setattr(storage_budget, "PROGRESS_INSTRUCTIONS", interval)
    store.put_declaration("saved", "owner", Edge("target", "declared"), expected_version=0)
    with store._connect(write=True) as db:
        db.execute("CREATE TABLE interruption_fixture(value INTEGER)")
    calls = []

    def interrupt(meter):
        calls.append(True)
        meter.exceeded = True
        return 1

    # When the VM callback detects pressure, then rollback restores the committed graph.
    with monkeypatch.context() as patch:
        patch.setattr(WriteMeter, "sample", interrupt)
        with pytest.raises(StorageBudgetError, match="sidecar budget"):
            with store._connect(write=True) as db:
                db.execute("DELETE FROM edges")
                db.execute(
                    "WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM n WHERE x<10000) INSERT INTO interruption_fixture SELECT x FROM n"
                )
    assert calls
    assert store.query("owner")["edges"][0]["target"] == "target"
    with store._connect() as db:
        assert db.execute("SELECT count(*) FROM interruption_fixture").fetchone()[0] == 0


@pytest.mark.parametrize("interval", [1000, 5000, 10000])
def test_commit_flush_observation_does_not_report_committed_work_as_failed(
    tmp_path, monkeypatch, interval
):
    # Given a small write whose spill-free body fits before COMMIT.
    store = GraphStore.open(tmp_path, GraphScope("user", "editor", "project"))
    monkeypatch.setattr(storage_budget, "PROGRESS_INSTRUCTIONS", interval)
    samples = []

    def commit_flush(meter):
        samples.append(True)
        if len(samples) == 2:
            meter.exceeded = True
        return int(meter.exceeded)

    # When the post-COMMIT sample observes an overshoot, success remains unambiguous.
    with monkeypatch.context() as patch:
        patch.setattr(WriteMeter, "sample", commit_flush)
        assert (
            store.put_declaration("saved", "owner", Edge("target", "declared"), expected_version=0)
            == 1
        )
    assert len(samples) == 2
    assert store.query("owner")["edges"][0]["target"] == "target"


def test_fifty_editor_generations_reclaim_only_inactive_write_allowance(tmp_path, monkeypatch):
    import gc

    monkeypatch.setenv(
        "UNITY_MCP_REFERENCE_GRAPH_STORAGE_MAX_USER_BYTES", str(200 * storage_budget.MIB)
    )
    live = GraphStore.open(tmp_path, GraphScope("owner", "reader", "project"))
    live._budget.identify_project("project")
    with live.read_snapshot():
        for index in range(50):
            store = GraphStore.open(tmp_path, GraphScope("owner", str(index), "project"))
            store._budget.identify_project("project")
            store.put_declaration("saved", "owner", Edge("target", "manual"), expected_version=0)
            del store
            if index % 5 == 0:
                gc.collect()
        summary = live._budget.usage()
        assert summary["scope_count"] == 51 and summary["reserved_bytes"] <= summary["byte_limit"]
        with live._budget._ledger() as db:
            row = db.execute(
                "SELECT reserved FROM scopes WHERE name=?", (live.path.name,)
            ).fetchone()
            assert row[0] == live._budget.reserved
    reopened = GraphStore.open(tmp_path, GraphScope("owner", "0", "project"))
    assert reopened._budget.reserved >= storage_budget._reservation(reopened._budget.capacity)
    assert reopened.query("owner")["edges"][0]["target"] == "target"


def test_idle_capacity_crash_and_foreign_reader_preserve_history(tmp_path, monkeypatch):
    monkeypatch.setenv(
        "UNITY_MCP_REFERENCE_GRAPH_STORAGE_MAX_USER_BYTES", str(64 * storage_budget.MIB)
    )
    donor = GraphStore.open(tmp_path, GraphScope("owner", "first", "project"))
    donor._budget.identify_project("project")
    donor.put_declaration("saved", "owner", Edge("target", "manual"), expected_version=0)
    initial = donor._budget.reserved
    code = """
from pathlib import Path
import os, sys
from services.reference_graph.store import GraphStore,GraphScope
from services.reference_graph.storage_budget import StorageBudget,StorageBudgetError
original = StorageBudget._release_idle_headroom
def crash(self, db, needed):
    released = original(self, db, needed)
    if released and sys.argv[2]=='crash':
        os._exit(52)
    return released
StorageBudget._release_idle_headroom = crash
try:
    from services.reference_graph.restart import open_workspace
    open_workspace(Path(sys.argv[1]), GraphScope("owner","new","project"))
except StorageBudgetError:
    sys.exit(17)
"""

    def open_peer(mode):
        result = subprocess.run(
            [sys.executable, "-c", code, str(tmp_path), mode],
            capture_output=True,
            text=True,
            timeout=watchdog_timeout(30),
        )
        assert result.returncode in (0, 17, 52), result.stderr
        return result.returncode

    assert open_peer("live") == 17
    assert donor.query("owner")["edges"][0]["target"] == "target"
    del donor
    import gc

    gc.collect()
    assert open_peer("crash") == 52
    with closing(sqlite3.connect(tmp_path / ".storage.sqlite")) as db:
        assert db.execute("PRAGMA user_version").fetchone()[0] == 3
        assert db.execute("SELECT reserved FROM scopes").fetchall() == [(initial,)]
    assert open_peer("retry") == 0
    recovered = GraphStore.open(tmp_path, GraphScope("owner", "first", "project"))
    assert recovered.query("owner")["edges"][0]["target"] == "target"


@pytest.mark.parametrize("lost_slot", ["primary", "alternate"])
def test_peer_keeps_only_its_own_write_allowance_under_pressure(tmp_path, monkeypatch, lost_slot):
    import gc

    monkeypatch.setenv(
        "UNITY_MCP_REFERENCE_GRAPH_STORAGE_MAX_USER_BYTES", str(112 * storage_budget.MIB)
    )
    live = GraphStore.open(tmp_path, GraphScope("owner", "live", "project"))
    live._budget.identify_project("project")
    kept = storage_budget.LiveScope(live)
    live_name, live_reserved = live.path.name, live._budget.reserved
    donor = GraphStore.open(tmp_path, GraphScope("owner", "idle", "project"))
    donor._budget.identify_project("project")
    donor.put_declaration("saved", "owner", Edge("target", "manual"), expected_version=0)
    name, original = donor.path.name, donor._budget.reserved
    script = """
import sys
from pathlib import Path
from services.reference_graph.store import GraphScope, GraphStore
from services.reference_graph.storage_budget import StorageBudgetError
try:
    s=GraphStore.open(Path(sys.argv[1]), GraphScope("owner", "new", "project"))
    s._budget.identify_project("project")
except StorageBudgetError:
    sys.exit(17)
"""

    def peer():
        result = subprocess.run(
            [sys.executable, "-B", "-c", script, str(tmp_path)],
            capture_output=True,
            text=True,
            timeout=watchdog_timeout(30),
        )
        assert result.returncode in (0, 17), result.stderr
        return result.returncode

    # Force a release through the fallback slot, then re-admit the donor.
    # Losing the newest list must not let a separate writer shrink its lease.
    (marker,) = tmp_path.glob(".graph-live-*.lock")
    manifest = storage_budget._scope_manifest(marker)
    replace = os.replace

    def held_primary(src, dst):
        if dst == manifest:
            raise PermissionError("Primary still open for reading")
        replace(src, dst)

    with monkeypatch.context() as patch:
        if lost_slot == "primary":
            patch.setattr(os, "replace", held_primary)
        donor._directory_owner()
    with monkeypatch.context() as patch:
        if lost_slot == "alternate":
            patch.setattr(os, "replace", held_primary)
        donor = GraphStore.open(tmp_path, GraphScope("owner", "idle", "project"))
    latest = manifest if lost_slot == "primary" else manifest.with_suffix(".alternate.json")
    latest.unlink()
    with pytest.raises(storage_budget.StorageBudgetError):
        storage_budget._peer_scopes(marker)
    del live
    gc.collect()
    assert peer() == 17
    with closing(sqlite3.connect(tmp_path / ".storage.sqlite")) as db:
        assert db.execute("SELECT reserved FROM scopes WHERE name=?", (name,)).fetchone() == (
            original,
        )
    del donor
    gc.collect()
    assert peer() == 0
    with closing(sqlite3.connect(tmp_path / ".storage.sqlite")) as db:
        reservations = dict(db.execute("SELECT name,reserved FROM scopes"))
    assert reservations[live_name] == live_reserved
    assert reservations[name] < original
    kept.release()
    reopened = GraphStore.open(tmp_path, GraphScope("owner", "idle", "project"))
    assert reopened.query("owner")["edges"][0]["target"] == "target"


def test_unknown_legacy_process_still_blocks_downgrade(tmp_path, monkeypatch):
    import gc

    monkeypatch.setenv(
        "UNITY_MCP_REFERENCE_GRAPH_STORAGE_MAX_USER_BYTES", str(64 * storage_budget.MIB)
    )
    first = GraphStore.open(tmp_path, GraphScope("owner", "first", "project"))
    first._budget.identify_project("project")
    del first
    gc.collect()
    legacy = tmp_path / (".graph-live-8888-" + "a" * 32 + ".lock")
    with storage_budget.file_lock(legacy):
        with pytest.raises(StorageBudgetError):
            GraphStore.open(tmp_path, GraphScope("owner", "new", "project"))
    assert (
        GraphStore.open(tmp_path, GraphScope("owner", "new", "project")).status()["backend"]
        == "sqlite"
    )


@pytest.mark.parametrize("keep_third", [False, True])
def test_last_release_reentered_while_serializing_same_root(tmp_path, monkeypatch, keep_third):
    import gc
    import weakref

    first = GraphStore.open(tmp_path, GraphScope("owner", "a", "project"))
    second = GraphStore.open(tmp_path, GraphScope("owner", "b", "project"))
    third = GraphStore.open(tmp_path, GraphScope("owner", "c", "project")) if keep_third else None
    (marker,) = tmp_path.glob(".graph-live-*.lock")
    original = storage_budget._hash

    def collect_during_hash(value):
        monkeypatch.setattr(storage_budget, "_hash", original)
        gc.collect()
        return original(value)

    was_enabled = gc.isenabled()
    gc.disable()
    try:
        second.cycle = second
        reference = weakref.ref(second)
        del second
        monkeypatch.setattr(storage_budget, "_hash", collect_during_hash)
        first._directory_owner()
        assert reference() is None
        if third is not None:
            assert storage_budget._peer_scopes(marker) == {original((third.path.name,))}
        else:
            assert not storage_budget._scope_manifest(marker).exists()
    finally:
        if was_enabled:
            gc.enable()


def test_scope_publication_retries_transient_sharing_conflict(tmp_path, monkeypatch):
    live = GraphStore.open(tmp_path, GraphScope("owner", "first", "project"))
    idle = GraphStore.open(tmp_path, GraphScope("owner", "second", "project"))
    (marker,) = tmp_path.glob(".graph-live-*.lock")
    original = os.replace
    calls = []

    def busy_once(src, dst):
        calls.append(dst)
        if len(calls) == 1:
            raise PermissionError("Simulated concurrent reader")
        original(src, dst)

    monkeypatch.setattr(os, "replace", busy_once)
    idle._directory_owner()
    assert storage_budget._peer_scopes(marker) == {storage_budget._hash((live.path.name,))}
    assert not list(tmp_path.glob("*.tmp"))


def test_pressure_reader_keeps_old_inventory_open_through_release(tmp_path, monkeypatch):
    live = GraphStore.open(tmp_path, GraphScope("owner", "first", "project"))
    idle = GraphStore.open(tmp_path, GraphScope("owner", "second", "project"))
    (marker,) = tmp_path.glob(".graph-live-*.lock")
    path = storage_budget._scope_manifest(marker)
    original = os.replace

    def busy(src, dst):
        if dst == path:
            raise PermissionError("Reader holds this slot throughout the release")
        original(src, dst)

    with path.open("rb"), monkeypatch.context() as patch:
        patch.setattr(os, "replace", busy)
        idle._directory_owner()
    assert storage_budget._peer_scopes(marker) == {storage_budget._hash((live.path.name,))}
    reopened = GraphStore.open(tmp_path, GraphScope("owner", "second", "project"))
    assert len(storage_budget._peer_scopes(marker)) == 2
    # Losing the newest slot must never publish the older list as current.
    path.unlink()
    with pytest.raises(storage_budget.StorageBudgetError):
        storage_budget._peer_scopes(marker)
    reopened._directory_owner()
    live._directory_owner()
    assert not list(tmp_path.glob(".graph-scopes-*"))


def test_reentrant_new_scope_cannot_be_granted_before_publication(tmp_path):
    live = GraphStore.open(tmp_path, GraphScope("owner", "live", "project"))
    kept = storage_budget.LiveScope(live)
    added = GraphScope("owner", "another", "project")

    def releasing():
        yield kept
        with pytest.raises(storage_budget.StorageBudgetError):
            GraphStore.open(tmp_path, added)

    storage_budget.LiveScope.release_all(releasing())
    retry = GraphStore.open(tmp_path, added)
    (marker,) = tmp_path.glob(".graph-live-*.lock")
    assert storage_budget._peer_scopes(marker) == {
        storage_budget._hash((store.path.name,)) for store in (live, retry)
    }

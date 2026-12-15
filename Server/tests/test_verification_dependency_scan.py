"""Exercise resumable dependency analysis through the ordinary candidate CLI."""

import json
from hashlib import sha256
from time import perf_counter

from cli.main import cli
from click.testing import CliRunner
from services.reference_graph.queries import GraphQueries, encode_cursor
from services.reference_graph.store import Edge, GraphScope, GraphStore
from services.reference_graph.workspace import GraphWorkspace
from services.verification.dependency_diff import _property_path
from services.verification.input_chunks import source_revision
from tests.test_verification_git_draft import git


def _node(index):
    return "asset:" + f"{index + 1:032x}"


def test_property_locator_preserves_unity_segments():
    owner = ["114", "123456", "MonoBehaviour"]
    assert _property_path([*owner, "<Target>k__BackingField"]) == "<Target>k__BackingField"
    assert _property_path([*owner, "목록", 1, "대상"]) == "목록.Array.data[1].대상"
    assert _property_path([*owner, "ambiguous.name"]) is None


def test_slot_expansion_lifetime_is_one_asset(monkeypatch, tmp_path):
    import sqlite3
    from contextlib import closing, nullcontext
    from services.verification import dependency_scan as scan

    paths = [f"Assets/{i}.asset" for i in range(32)]
    blobs = {p: b"body" for p in paths}
    blobs.update({p + ".meta": f"guid: {i + 1:032x}\n".encode() for i, p in enumerate(paths)})
    monkeypatch.setattr(
        scan, "_blob_ids", lambda git, commit, names: dict.fromkeys(names, "0" * 40)
    )
    monkeypatch.setattr(
        scan._Git,
        "blobs",
        lambda git, selected: nullcontext(((p, blobs[p]) for p in sorted(selected))),
    )
    expanded = []
    with closing(sqlite3.connect(":memory:")) as db:
        scan._setup(db)
        scan._initialize(db)

        def parse(data):
            assert data == b"body"
            assert db.execute("SELECT count(*) FROM slots").fetchone()[0] == len(expanded)
            expanded.append(data)
            return [("field", "asset:" + "a" * 32, "1")]

        monkeypatch.setattr(scan, "serialized_slots", parse)
        scan._asset_hashes(db, tmp_path, "b" * 40, paths)
        assert db.execute("SELECT count(*) FROM slots").fetchone()[0] == len(paths)


def _assets(project, paths):
    (project / "Assets").mkdir(parents=True)
    git(project, "init")
    git(project, "config", "core.autocrlf", "false")
    for index, path in enumerate(paths):
        (project / path).write_bytes(path.encode())
        (project / (path + ".meta")).write_bytes(f"guid: {_node(index)[6:]}\n".encode())


def _commit(project):
    git(project, "add", ".")
    git(project, "commit", "-m", "fixture")
    return git(project, "rev-parse", "HEAD").decode().strip()


def _save(directory, key, page):
    path = directory / f"{key}.json"
    path.write_bytes(json.dumps({"success": True, "data": page}).encode())
    return path


def _scan(project, commit, root, db, pages=(), output=None):
    args = [
        "dependency-scan",
        "--project",
        str(project),
        "--commit",
        commit,
        "--root",
        root,
        "--checkpoint",
        str(db),
    ]
    for page in pages:
        args.extend(("--graph-page", str(page)))
    if output:
        args.extend(("--output", str(output)))
    return _run(*args)


def _run(*args):
    return CliRunner().invoke(cli, ["--no-project-context", "verification-candidate", *args])


def _ok(result):
    assert result.exit_code == 0, (result.output, result.exception)
    return json.loads(result.output)


def _archive_graph(directory, paths, relations, label, *, excluded=(), limit=3):
    store = GraphStore.open(directory / "graphs", GraphScope("fixture", label, "project"))
    workspace = GraphWorkspace(store)
    if excluded:
        workspace.set_policy(
            {"respect_gitignore": False, "exclude": list(excluded)}, expected_version=0
        )
    assert workspace.acquire("fixture")
    if excluded:
        workspace.record_page(
            "fixture",
            [{"guid": _node(i)[6:], "path": p} for i, p in enumerate(paths) if p in excluded],
            {},
            "fixture",
        )
        workspace.finish_admission("fixture")
    for index, path in enumerate(paths):
        if path in excluded:
            continue
        generation = store.observe(_node(index), "unity", "fixture", path=path)
        workspace.publish_events(
            "fixture",
            _node(index),
            generation,
            [Edge(_node(target), "unity_dependency") for target in relations.get(index, [])],
            provider="unity",
            coverage="direct_asset_database_dependencies",
        )
    workspace.release("fixture")
    queries = GraphQueries(store)
    cursor = None
    pages = []
    while True:
        page = queries.impact(_node(0), direction="outgoing", limit=limit, cursor=cursor)
        pages.append(
            _save(
                directory,
                f"{label}-{len(pages)}",
                {**page, "scope": store.scope.key, "graph_status": {"native_current": True}},
            )
        )
        cursor = page["next_cursor"]
        if not cursor:
            return pages


def _material(index):
    return (
        "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!21 &2100000\nMaterial:\n"
        f"  m_Texture: {{fileID: 2800000, guid: {_node(index)[6:]}, type: 3}}\n"
    ).encode()


def test_split_blob_reads_roll_back_interrupted_page_and_retry_exactly(monkeypatch, tmp_path):
    import sqlite3
    from contextlib import closing
    from services.verification import dependency_scan, git_draft

    paths = [f"Assets/Material{i}.mat" for i in range(8)]
    project = tmp_path / "project"
    _assets(project, paths)
    for index, path in enumerate(paths):
        (project / path).write_bytes(_material((index + 1) % len(paths)))
    commit = _commit(project)
    pages = _archive_graph(tmp_path, paths, {0: list(range(1, 8))}, "split", limit=10)
    assert len(pages) == 1
    reference, resumed = tmp_path / "reference.db", tmp_path / "resumed.db"
    _ok(_scan(project, commit, paths[0], reference, pages))

    # Keep the real cat-file stream and lower only the per-batch byte limit.
    monkeypatch.setattr(
        git_draft,
        "_SOURCE_BYTES",
        sum(path.stat().st_size for path in (project / "Assets").iterdir()) // 2,
    )
    calls = []
    read = git_draft._read_batch
    parse = dependency_scan.serialized_slots
    parsed = 0

    def record_batch(stream, ordered):
        calls.append(len(ordered))
        return read(stream, ordered)

    def cancel_during_second_half(data):
        nonlocal parsed
        parsed += 1
        if parsed == 6:
            raise KeyboardInterrupt
        return parse(data)

    monkeypatch.setattr(git_draft, "_read_batch", record_batch)
    monkeypatch.setattr(dependency_scan, "serialized_slots", cancel_during_second_half)
    assert _scan(project, commit, paths[0], resumed, pages).exit_code != 0
    assert parsed == 6 and calls == [16, 8, 8]
    tables = ("scan", "pages", "assets", "slots", "edges", "issues")
    with closing(sqlite3.connect(resumed)) as db:
        for table in tables:
            assert db.execute(f"SELECT count(*) FROM {table}").fetchone()[0] == 0

    monkeypatch.setattr(dependency_scan, "serialized_slots", parse)
    calls.clear()
    _ok(_scan(project, commit, paths[0], resumed, pages))
    assert calls == [16, 8, 8]
    with closing(sqlite3.connect(resumed)) as db, closing(sqlite3.connect(reference)) as expected:
        assert db.execute("SELECT count(*) FROM slots").fetchone()[0] == len(paths)
        for table in tables:
            sql = f"SELECT * FROM {table}"
            assert sorted(db.execute(sql)) == sorted(expected.execute(sql))


def test_missing_and_duplicate_identity_preserve_their_checkpoint_contracts(tmp_path):
    import sqlite3
    from contextlib import closing

    paths = ["Assets/Room.unity", "Assets/Candidate.mat"]
    project = tmp_path / "project"
    _assets(project, paths)
    meta = project / (paths[1] + ".meta")
    meta.unlink()
    missing = _commit(project)
    meta.write_bytes((project / (paths[0] + ".meta")).read_bytes())
    duplicate = _commit(project)
    pages = _archive_graph(tmp_path, paths, {0: [1]}, "source")
    db = tmp_path / "checkpoint.db"
    result = _scan(project, duplicate, paths[0], db, pages)
    assert result.exit_code != 0 and "ambiguous_guid" in result.output
    with closing(sqlite3.connect(db)) as conn:
        for table in ("assets", "slots", "issues", "pages"):
            assert conn.execute(f"SELECT count(*) FROM {table}").fetchone()[0] == 0
    _ok(_scan(project, missing, paths[0], db, pages))
    with closing(sqlite3.connect(db)) as conn:
        assert conn.execute("SELECT path FROM assets").fetchall() == [(paths[0],)]
        assert conn.execute("SELECT reason FROM issues").fetchall() == [
            ("committed_asset_identity_mismatch",)
        ]
        assert conn.execute("SELECT count(*) FROM slots").fetchone()[0] == 0


def test_selection_gap_is_unknown_in_both_directions_without_hiding_a_real_change(tmp_path):
    import sqlite3
    from contextlib import closing

    paths = [
        "Assets/Room.unity",
        "Assets/Sub.prefab",
        "Assets/Leaf.png",
        "Assets/Material.mat",
        "Assets/Removed.png",
        "Assets/Descendant.png",
        "Assets/Shared.mat",
        "Assets/StillVisible.png",
    ]
    project = tmp_path / "project"
    _assets(project, paths)
    before = _commit(project)
    renamed = paths.copy()
    renamed[1] = "Assets/Sub.psd"
    for suffix in ("", ".meta"):
        (project / (paths[1] + suffix)).rename(project / (renamed[1] + suffix))
    after = _commit(project)
    old, new = tmp_path / "old.db", tmp_path / "new.db"
    _ok(
        _scan(
            project,
            before,
            paths[0],
            old,
            _archive_graph(
                tmp_path, paths, {0: [1, 3, 6], 1: [2, 6], 2: [5], 3: [4], 6: [7]}, "old"
            ),
        )
    )
    _ok(
        _scan(
            project,
            after,
            paths[0],
            new,
            _archive_graph(tmp_path, renamed, {0: [1, 3, 6], 1: [2, 6], 2: [5], 6: [7]}, "new"),
        )
    )

    def compare(first, second, tag):
        out = tmp_path / (tag + ".jsonl")
        _ok(
            _run(
                "dependency-diff",
                "--baseline",
                str(first),
                "--candidate",
                str(second),
                "--output",
                str(out),
            )
        )
        rows = [json.loads(line) for line in out.read_bytes().splitlines()]
        return {r["target_path"]: r["change"] for r in rows if r["kind"] == "relation"}, {
            r["owner_path"] for r in rows if r["kind"] == "consumer"
        }

    for a, b, change in ((old, new, "removed"), (new, old, "added")):
        changes, consumers = compare(a, b, change)
        assert changes == {
            paths[1]: "target_visibility_unknown",
            paths[2]: "owner_visibility_unknown",
            paths[5]: "owner_visibility_unknown",
            paths[6]: "owner_visibility_unknown",
            paths[4]: change,
        }
        assert consumers == {paths[3]}
    with closing(sqlite3.connect(new)) as db:
        db.execute("DROP TABLE selection_gaps")
    changes, consumers = compare(old, new, "legacy")
    assert set(changes.values()) == {"target_visibility_unknown", "owner_visibility_unknown"}
    assert not consumers


def test_independent_target_visibility_does_not_traverse_unsupported_owners(tmp_path):
    project = tmp_path / "project"
    paths = ["Assets/Room.unity", "Assets/Hero.overrideController", "Assets/Base.controller"]
    _assets(project, paths)
    checkpoints = []
    for i, edges in enumerate(({0: [1, 2], 1: [2]}, {0: [1], 1: [2]})):
        (project / paths[0]).write_text(f"scene {i}")
        commit = _commit(project)
        db = tmp_path / f"{i}.db"
        _ok(_scan(project, commit, paths[0], db, _archive_graph(tmp_path, paths, edges, str(i))))
        checkpoints.append(db)
    for i, change in enumerate(("removed", "added")):
        output = tmp_path / f"{i}.jsonl"
        _ok(
            _run(
                "dependency-diff",
                "--baseline",
                str(checkpoints[i]),
                "--candidate",
                str(checkpoints[1 - i]),
                "--output",
                str(output),
            )
        )
        rows = [json.loads(line) for line in output.read_bytes().splitlines()]
        assert [r["change"] for r in rows if r["kind"] == "relation"] == [change]
        assert [r["owner_path"] for r in rows if r["kind"] == "consumer"] == [paths[0], paths[0]]


def test_user_cache_and_legacy_index_do_not_claim_retargets(tmp_path):
    import sqlite3
    from contextlib import closing

    paths = ["Assets/Room.unity", "Assets/Item.asset", "Assets/A.png", "Assets/B.png"]
    project = tmp_path / "project"
    _assets(project, paths)
    for i in range(3):

        def reference(n):
            return "{fileID: 2800000, guid: " + _node(n)[6:] + ", type: 3}"

        cache = reference(2 if i == 0 else 3).replace("type: 3", "label: cached")
        content = (
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!114 &11400000\nMonoBehaviour:\n  a: "
            + reference(2)
            + "\n  b: "
            + reference(3)
            + "\n  cache: "
            + cache
            + "\n  icon: "
            + reference(3 if i == 2 else 2)
            + "\n"
        )
        (project / paths[1]).write_text(content)
        commit = _commit(project)
        _ok(
            _scan(
                project,
                commit,
                paths[0],
                tmp_path / f"{i}.db",
                _archive_graph(tmp_path, paths, {0: [1], 1: [2, 3]}, str(i)),
            )
        )

    def compare(a, b, tag):
        output = tmp_path / (tag + ".jsonl")
        _ok(
            _run(
                "dependency-diff",
                "--baseline",
                str(tmp_path / f"{a}.db"),
                "--candidate",
                str(tmp_path / f"{b}.db"),
                "--output",
                str(output),
            )
        )
        return [json.loads(line) for line in output.read_bytes().splitlines()]

    for a, b in ((0, 1), (1, 0)):
        assert not any(r["kind"] in {"retargeted", "consumer"} for r in compare(a, b, f"cache{a}"))
    assert sum(r["kind"] == "retargeted" for r in compare(1, 2, "icon")) == 1
    with closing(sqlite3.connect(tmp_path / "2.db")) as db, db:
        db.execute("UPDATE scan_metadata SET slot_parser_version=1")
    rows = compare(1, 2, "legacy")
    assert any(row.get("reason") == "slot_parser_version_unknown_recollect_scans" for row in rows)
    assert not any(row["kind"] == "retargeted" for row in rows)


def test_slot_reference_shape_cannot_be_inferred_from_user_cache():
    from services.verification.dependency_slots import serialized_slots

    reference = _material(3)
    assert len(serialized_slots(reference)) == 1
    for field in (b"label: cached", b"type: 3, label: cached", b"type: 99", b"type: bogus"):
        assert not serialized_slots(reference.replace(b"type: 3", field))
    assert not serialized_slots(reference.replace(b"2800000", b"0"))


def test_diff_follows_old_and_current_consumers_and_identifies_explicit_retarget(tmp_path, request):
    paths = [
        "Assets/Room.unity",
        "Assets/Door.prefab",
        "Assets/Oak.mat",
        "Assets/Old.png",
        "Assets/New.png",
        "Assets/Unrelated.prefab",
        "Assets/Detached.prefab",
        "Assets/Added.prefab",
    ]
    project = tmp_path / "project"
    _assets(project, paths)
    (project / paths[2]).write_bytes(_material(3))
    baseline_commit = _commit(project)
    (project / paths[2]).write_bytes(_material(4))
    (project / paths[1]).write_bytes(b"removed prefab link")
    candidate_commit = _commit(project)
    baseline = _archive_graph(tmp_path, paths, {0: [1, 5], 1: [2, 6], 2: [3], 6: [3]}, "old")
    candidate = _archive_graph(tmp_path, paths, {0: [1, 5], 1: [2, 7], 2: [4]}, "new")
    old, new = tmp_path / "baseline.db", tmp_path / "candidate.db"
    _ok(_scan(project, baseline_commit, paths[0], old, baseline))
    _ok(_scan(project, candidate_commit, paths[0], new, candidate))
    output = tmp_path / "diff.jsonl"
    started = perf_counter()
    _ok(
        _run(
            "dependency-diff",
            "--baseline",
            str(old),
            "--candidate",
            str(new),
            "--output",
            str(output),
        )
    )
    seconds = perf_counter() - started
    header, *rows = [json.loads(line) for line in output.read_bytes().splitlines()]
    assert header["baseline"]["commit"] == baseline_commit
    assert header["candidate"]["commit"] == candidate_commit
    assert header["baseline"]["graph_commit_binding"] == "unverified"
    changes = {
        (r["owner_path"], r["target_path"], r["change"]) for r in rows if r["kind"] == "relation"
    }
    assert changes == {
        (paths[1], paths[6], "removed"),
        (paths[1], paths[7], "added"),
        (paths[2], paths[3], "removed"),
        (paths[2], paths[4], "added"),
        (paths[6], paths[3], "left_closure"),
    }
    (retarget,) = [r for r in rows if r["kind"] == "retargeted"]
    assert retarget["field"] == ["21", "2100000", "Material", "m_Texture"]
    assert [
        (item["side"], item["commit"], item["guid"], item["local_file_id"], item["property_path"])
        for item in retarget["editor_locators"]
    ] == [
        (side, commit, retarget["owner"].removeprefix("asset:"), "2100000", "m_Texture")
        for side, commit in (("baseline", baseline_commit), ("candidate", candidate_commit))
    ]
    assert all(len(item["source_sha256"]) == 64 for item in retarget["editor_locators"])
    assert (retarget["baseline_target_path"], retarget["candidate_target_path"]) == (
        paths[3],
        paths[4],
    )
    consumers = {(r["side"], r["owner_path"], r["path"]) for r in rows if r["kind"] == "consumer"}
    assert ("baseline", paths[6], paths[0]) in consumers
    assert ("baseline", paths[6], paths[1]) in consumers
    assert ("candidate", paths[2], paths[0]) in consumers
    assert not any(path == paths[5] for _, _, path in consumers)
    request.node.user_properties.append(
        (
            "dependency_diff_observation",
            json.dumps(
                {
                    "seconds": round(seconds, 6),
                    "baseline": header["baseline"],
                    "candidate": header["candidate"],
                    "relations": sorted(changes),
                    "retarget": retarget,
                    "consumers": sorted(consumers),
                    "output_sha256": sha256(output.read_bytes()).hexdigest(),
                },
                sort_keys=True,
            ),
        )
    )


def test_policy_hidden_target_is_unknown_but_other_visible_changes_remain_comparable(tmp_path):
    paths = [
        "Assets/Main.unity",
        "Assets/Unchanged.mat",
        "Assets/Hidden.png",
        "Assets/Visible.png",
        "Assets/Changed.mat",
    ]
    project = tmp_path / "project"
    _assets(project, paths)
    before = _commit(project)
    (project / paths[4]).write_bytes(b"removed the visible texture")
    after = _commit(project)
    old_pages = _archive_graph(tmp_path, paths, {0: [1, 3, 4], 1: [2], 4: [3]}, "old")
    # Publish the same outgoing native dependency from Unchanged.mat. The
    # effective collection policy filters its target before the query can return it.
    new_pages = _archive_graph(tmp_path, paths, {0: [1, 3, 4], 1: [2]}, "new", excluded=[paths[2]])
    old, new = tmp_path / "old.db", tmp_path / "new.db"
    assert _ok(_scan(project, before, paths[0], old, old_pages))["native_asset_catalog_unfiltered"]
    assert not _ok(_scan(project, after, paths[0], new, new_pages))[
        "native_asset_catalog_unfiltered"
    ]
    out = tmp_path / "diff.jsonl"
    _ok(
        _run(
            "dependency-diff", "--baseline", str(old), "--candidate", str(new), "--output", str(out)
        )
    )
    rows = [json.loads(line) for line in out.read_bytes().splitlines()]
    assert {(r["target_path"], r["change"]) for r in rows if r["kind"] == "relation"} == {
        (paths[2], "target_visibility_unknown"),
        (paths[3], "removed"),
    }
    assert not any(r["kind"] == "consumer" and r["owner_path"] == paths[1] for r in rows)


def _large_pages(folder, paths):
    scope, query = "a" * 64, "b" * 32
    size = len(paths)
    pages = []
    for start in range(0, size, 25):
        rows = []
        for owner in range(start, min(start + 25, size)):
            for distance in range(1, 6):
                target = (owner + distance) % size
                rows.append(
                    {
                        "id": f"{owner}-{target}",
                        "owner": _node(owner),
                        "target": _node(target),
                        "source_path": paths[owner],
                        "target_path": paths[target],
                        "provider": "unity",
                        "kind": "unity_dependency",
                        "confidence": "observed",
                        "target_exists": True,
                        "stale": False,
                    }
                )
        sequence = len(pages) + 1
        page = {
            "scope": scope,
            "revision": 19,
            "query_id": query,
            "node": _node(0),
            "page_sequence": sequence,
            "direction": "outgoing",
            "max_depth": None,
            "graph_status": {"native_current": True},
            "edges": rows,
            "next_cursor": encode_cursor(scope, {"id": query, "sequence": sequence})
            if start + 25 < size
            else None,
        }
        pages.append(_save(folder, f"page-{sequence}", page))
    return pages


def test_interrupted_1000_assets_5000_links_equals_uninterrupted_inventory(tmp_path, request):
    # Controlled retained pages exercise cyclic graphs, including links that are
    # absent from the BFS discovery tree. The source bytes and Git objects are real.
    project = tmp_path / "project"
    paths = [f"Assets/Item-{index:04d}.asset" for index in range(1000)]
    _assets(project, paths)
    commit = _commit(project)
    pages = _large_pages(tmp_path, paths)
    uninterrupted, resumed = tmp_path / "all.db", tmp_path / "resumed.db"
    out_all, out_resumed = tmp_path / "all.jsonl", tmp_path / "resumed.jsonl"
    started = perf_counter()
    first = _ok(_scan(project, commit, paths[0], uninterrupted, pages, out_all))
    uninterrupted_seconds = perf_counter() - started
    started = perf_counter()
    partial = _ok(_scan(project, commit, paths[0], resumed, pages[:19]))
    partial_seconds = perf_counter() - started
    assert partial["state"] == "awaiting_page" and partial["reachable_assets"] is None
    compared = _run(
        "dependency-diff",
        "--baseline",
        str(resumed),
        "--candidate",
        str(uninterrupted),
        "--output",
        str(tmp_path / "partial.jsonl"),
    )
    assert compared.exit_code and "resume baseline" in compared.output
    assert not (tmp_path / "partial.jsonl").exists()

    page = json.loads(pages[19].read_bytes())["data"]
    for changed, error in (
        ({**page, "revision": 20}, "recollect this root"),
        ({**page, "graph_status": {"native_current": False}}, "refresh and recollect"),
        ({**page, "edges": [*page["edges"], page["edges"][-1]]}, "repeated_graph_edge"),
    ):
        invalid = _save(tmp_path, "invalid", changed)
        rejected = _scan(project, commit, paths[0], resumed, [invalid])
        assert rejected.exit_code and error in rejected.output
    skipped = _scan(project, commit, paths[0], resumed, [pages[20]])
    assert skipped.exit_code and "sequence_gap" in skipped.output
    assert _ok(_scan(project, commit, paths[0], resumed)) == partial
    started = perf_counter()
    second = _ok(_scan(project, commit, paths[0], resumed, pages[18:], out_resumed))
    resumed_seconds = partial_seconds + perf_counter() - started
    assert second == first
    assert second["inventory"]["sha256"] == sha256(out_all.read_bytes()).hexdigest()
    assert out_all.read_bytes() == out_resumed.read_bytes()
    assert first["scanned_edges"] == 5000 and first["reachable_assets"] == 1000
    assert first["inventory"]["rows"] == 6001
    expected_hashes = {
        name: sha256((project / name).read_bytes()).hexdigest()
        for path in paths
        for name in (path, path + ".meta")
    }
    assert first["closure_source_revision"] == source_revision(expected_hashes)
    request.node.user_properties.extend(
        (
            ("fixture_commit", commit),
            ("closure_source_revision", first["closure_source_revision"]),
            ("reachable_assets", first["reachable_assets"]),
            ("scanned_edges", first["scanned_edges"]),
            ("pages", first["pages"]),
            ("interrupted_after_pages", partial["pages"]),
            ("uninterrupted_inventory_sha256", first["inventory"]["sha256"]),
            ("resumed_inventory_sha256", second["inventory"]["sha256"]),
            ("inventory_bytes", out_all.stat().st_size),
            ("inventory_rows", first["inventory"]["rows"]),
            ("uninterrupted_seconds", round(uninterrupted_seconds, 3)),
            ("two_scan_calls_seconds", round(resumed_seconds, 3)),
        )
    )

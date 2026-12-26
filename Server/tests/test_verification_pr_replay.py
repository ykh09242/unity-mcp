"""Chronological evaluation with synthetic captures and a real missing-control inventory."""

import ast
from collections import Counter
import json
from hashlib import sha256
from pathlib import Path
from time import perf_counter

import pytest
from services.verification.git_draft_artifacts import pack_inputs
from services.verification.input_chunks import CHUNK_PATHS, source_revision
from tests.test_verification_test_budgets import (
    ASSET,
    INPUT,
    PRIMARY,
    SCENE,
    SUITE,
    Case,
    captured_xml,
    offline,
)

HEAD = "a" * 40
BASE = "b" * 40
EARLY = "2026-10-24T12:00:00Z"
PLAN = "2026-10-25T12:00:00Z"
LATE = "2026-10-26T12:00:00Z"
ENTRY = "Assets/Checkout.unity"


def put(folder, name, data):
    path = folder / name
    path.write_text(json.dumps(data), encoding="utf-8")
    return path


def features(folder):
    draft = {
        "kind": "git_candidate_draft",
        "selection": "committed",
        "candidate_commit": HEAD,
        "baseline_commit": BASE,
        "schema_version": 1,
        "candidate": {
            "source_revision": source_revision({ASSET: "a" * 64}),
            "inputs": {ASSET: "a" * 64},
            "assets": {},
        },
        "changed_paths": [{"path": ASSET + ".meta"}, {"path": "Assets/New.cs"}],
    }
    mappings = {
        "mappings": [{"path": ASSET, "tests": [PRIMARY]}, {"path": ENTRY, "tests": [SCENE]}]
    }
    closure = {
        "kind": "verification_dependency_closure",
        "candidate_commit": HEAD,
        "baseline_commit": BASE,
        "candidate_source_revision": draft["candidate"]["source_revision"],
        "root": ENTRY,
        "traversed_edges": [
            {
                "source_path": ENTRY,
                "path": ASSET,
                "edge_id": "edge-1",
                "via": None,
                "depth": 1,
                "kind": "unity_dependency",
                "provider": "unity",
            }
        ],
        "unresolved": [],
    }
    return tuple(
        put(folder, name + ".json", data)
        for name, data in (("draft", draft), ("mappings", mappings), ("closure", closure))
    )


def receipt(path, commit=HEAD, at=EARLY):
    return {
        "path": path.name,
        "commit": commit,
        "available_at": at,
        "sha256": sha256(path.read_bytes()).hexdigest(),
    }


def replay_fixture(folder):
    draft, mappings, closure = features(folder)
    past = captured_xml(folder, 1, {name: Case(seconds=10) for name in SUITE}, seconds=40)
    full_cases = {name: Case("Failed" if name == PRIMARY else "Passed") for name in SUITE}
    full = captured_xml(folder, 2, full_cases, seconds=40)
    auto = captured_xml(folder, 3, {PRIMARY: full_cases[PRIMARY]}, seconds=12)
    manual = captured_xml(folder, 4, {INPUT: full_cases[INPUT]}, seconds=8)
    ranking = put(
        folder,
        "manual.json",
        {
            "schema": "verification_test_ranking@1",
            "tests": [{"name": INPUT, "reason": "Operator input smoke"}],
        },
    )
    return {
        "schema": "verification_pr_replay@1",
        "cohort_kind": "synthetic_fixture",
        "budget_ms": 10000,
        "prs": [
            {
                "pr": "fixture-1",
                "commit": HEAD,
                "plan_at": PLAN,
                "draft": receipt(draft),
                "mappings": receipt(mappings),
                "closures": [receipt(closure)],
                "history": [receipt(past, BASE)],
                "manual_ranking": receipt(ranking),
                "full": receipt(full, at=LATE),
                "automatic": receipt(auto, at=LATE),
                "manual": receipt(manual, at=LATE),
            }
        ],
    }


def metadata_change(folder, *, packed, guid, observe_meta=False, conflicting_role=None):
    """The source stays byte-identical across a metadata-only candidate change."""
    manifest = replay_fixture(folder)
    row = manifest["prs"][0]
    draft = json.loads((folder / row["draft"]["path"]).read_bytes())
    meta = ASSET + ".meta"
    digest = sha256(f"guid: {guid}\n".encode()).hexdigest()
    inputs = {ASSET: "a" * 64, meta: digest}
    candidate = {"assets": {ASSET: guid}, "source_revision": source_revision(inputs)}
    if packed:
        directory = folder / "input-chunks"
        directory.mkdir()
        candidate["input_chunks"] = []
        for ref, content in pack_inputs(inputs):
            (directory / f"{ref.sha256}.json").write_bytes(content)
            candidate["input_chunks"].append(ref.model_dump())
    else:
        candidate["inputs"] = inputs
    draft.update(
        schema_version=2 if packed else 1, candidate=candidate, changed_paths=[{"path": meta}]
    )
    row["draft"] = receipt(put(folder, "metadata.json", draft))
    row["closures"] = []
    for role in ("automatic", "manual", "full"):
        path = folder / row[role]["path"]
        observed = ("3" if role == conflicting_role else "1") * 32
        observation = f"{ASSET} {observed}"
        if observe_meta:
            observation = f"{meta} {'4' * 32} {digest}\n{observation}"
        xml = path.read_text(encoding="utf-8")
        path.write_text(xml.replace(f"{ASSET} {'1' * 32}", observation), encoding="utf-8")
        row[role] = receipt(path, at=LATE)
    return manifest


@pytest.mark.parametrize("packed", [False, True])
@pytest.mark.parametrize("conflict", [None, "draft", "automatic", "manual", "full"])
def test_replay_compares_observed_guids_on_metadata_only_changes(tmp_path, packed, conflict):
    manifest = metadata_change(
        tmp_path,
        packed=packed,
        guid=("3" if conflict == "draft" else "1") * 32,
        conflicting_role=conflict,
    )
    output = tmp_path / "report.json"
    code, report = offline("budget-replay", put(tmp_path, "pr.json", manifest), "--output", output)
    assert json.loads(output.read_bytes()) == report
    if conflict is None:
        assert code == 0 and report["paired_prs"] == 1
    else:
        assert code == 2 and report["paired_prs"] == 0
        assert report["prs"][0]["state"] == "incomparable"
        assert all(s["seconds_saved"] is None for s in report["summary"].values())
        if conflict == "draft":
            assert "GUID" in report["prs"][0]["reason"]


def test_rank_uses_scene_mapping_preserves_unmapped_and_feeds_existing_budget(tmp_path):
    draft, mappings, closure = features(tmp_path)
    history = captured_xml(
        tmp_path,
        1,
        {name: Case("Failed" if name == INPUT else "Passed", seconds=10) for name in SUITE},
        seconds=40,
    )
    ranking = tmp_path / "rank.json"
    code, result = offline(
        "budget-rank",
        "--draft",
        draft,
        "--mappings",
        mappings,
        "--closure",
        closure,
        "--history",
        history,
        "--output",
        ranking,
    )
    assert code == 2 and result["unmapped_paths"] == ["Assets/New.cs"]
    assert [r["name"] for r in result["tests"][:3]] == [PRIMARY, SCENE, INPUT]
    assert result["tests"][1]["mappings"] == [
        {"changed": ASSET + ".meta", "mapping": ENTRY, "edge": "edge-1"}
    ]
    assert result["tests"][2]["prior_failed_runs"]
    _, plan = offline(
        "budget-plan", "--ranking", ranking, "--history", history, "--budget-ms", 10000
    )
    assert plan["test_names"] == [PRIMARY]


def test_paired_replay_shares_truth_and_reports_actual_overrun_and_miss(tmp_path, request):
    inventory = put(tmp_path, "history.json", replay_fixture(tmp_path))
    started = perf_counter()
    code, report = offline("budget-replay", inventory)
    seconds = perf_counter() - started
    assert code == 0 and report["paired_prs"] == report["total_prs"] == 1
    assert report["summary"]["automatic"] == {
        "full_failures": 1,
        "missed_failures": 0,
        "timed_prs": 1,
        "seconds_saved": 28,
        "budget_overruns": 1,
    }
    assert report["summary"]["manual"] == {
        "full_failures": 1,
        "missed_failures": 1,
        "timed_prs": 1,
        "seconds_saved": 32,
        "budget_overruns": 0,
    }
    request.node.user_properties.append(
        (
            "paired_replay_observation",
            json.dumps(
                {
                    "exit_code": code,
                    "seconds": round(seconds, 6),
                    "cohort_kind": report["cohort_kind"],
                    "budget_ms": report["budget_ms"],
                    "total_prs": report["total_prs"],
                    "paired_prs": report["paired_prs"],
                    "summary": report["summary"],
                },
                sort_keys=True,
            ),
        )
    )


@pytest.mark.parametrize(
    "mode", ["later_manual", "later_history", "same_control", "tampered", "missing_run"]
)
def test_invalid_archive_is_outside_paired_denominator(tmp_path, mode):
    manifest = replay_fixture(tmp_path)
    pr = manifest["prs"][0]
    if mode == "later_manual":
        pr["manual_ranking"]["available_at"] = LATE
    elif mode == "later_history":
        pr["history"][0]["available_at"] = LATE
    elif mode == "same_control":
        pr["manual"] = pr["automatic"]
    elif mode == "tampered":
        pr["full"]["sha256"] = "0" * 64
    else:
        del pr["automatic"]
    code, report = offline("budget-replay", put(tmp_path, "replay.json", manifest))
    assert code == 2 and report["paired_prs"] == 0 and report["unpaired_prs"] == 1
    assert report["summary"]["automatic"]["missed_failures"] is None


def test_historical_inventory_exposes_missing_denominators():
    inventory = (
        Path(__file__).resolve().parents[2] / "docs/development/verification-pr-inventory.json"
    )
    code, report = offline("budget-replay", inventory)
    assert code == 2 and report["paired_prs"] == 0 and report["total_prs"] == 3
    assert all("full" in row["missing"] for row in report["prs"])


def test_replay_excludes_outcome_from_later_pr_relabelled_as_history(tmp_path):
    manifest = replay_fixture(tmp_path)
    first = manifest["prs"][0]
    # An archived full outcome with the exact bytes claimed as earlier timing.
    manifest["prs"].append(
        {
            "pr": "fixture-2",
            "commit": "c" * 40,
            "archived_at": LATE,
            "full": {**first["history"][0], "available_at": LATE, "commit": "c" * 40},
        }
    )
    code, report = offline("budget-replay", put(tmp_path, "replay.json", manifest))
    assert code == 2 and report["paired_prs"] == 0
    assert "retained outcome" in report["prs"][0]["reason"]


def test_impossible_time_in_partial_control_invalidates_same_archived_history(tmp_path):
    manifest = replay_fixture(tmp_path)
    first = manifest["prs"][0]
    manifest["prs"].append(
        {"pr": "fixture-2", "commit": BASE, "plan_at": LATE, "full": first["history"][0]}
    )
    code, report = offline("budget-replay", put(tmp_path, "replay.json", manifest))
    assert code == 2 and report["paired_prs"] == 0
    assert all(row["state"] == "incomparable" for row in report["prs"])


@pytest.mark.parametrize("borrowed_field", ["history", "full"])
def test_reexported_execution_in_partial_later_pr_excludes_both_rows(tmp_path, borrowed_field):
    manifest = replay_fixture(tmp_path)
    earlier = manifest["prs"][0]
    borrowed = earlier["history"][0] if borrowed_field == "history" else earlier["full"]
    later_file = tmp_path / "later-full.xml"
    later_file.write_bytes((tmp_path / borrowed["path"]).read_bytes() + b"\n")
    later = receipt(later_file, commit="c" * 40, at=LATE)
    assert borrowed["sha256"] != later["sha256"]
    manifest["prs"].append(
        {"pr": "fixture-2", "commit": "c" * 40, "archived_at": LATE, "full": later}
    )
    code, report = offline("budget-replay", put(tmp_path, "replay.json", manifest))
    assert code == 2 and report["paired_prs"] == 0 and report["unpaired_prs"] == 2
    assert all("Conflicting execution" in row["reason"] for row in report["prs"])
    assert "manual_ranking" in report["prs"][1]["missing"]


@pytest.mark.parametrize("mode", ["match", "different_hash", "missing_chunk"])
def test_replay_verifies_chunked_candidate_bytes_against_full_capture(tmp_path, mode):
    manifest = replay_fixture(tmp_path)
    pr = manifest["prs"][0]
    draft = json.loads((tmp_path / pr["draft"]["path"]).read_bytes())
    inputs = {f"Assets/Input-{i}.asset": "1" * 64 for i in range(CHUNK_PATHS)}
    inputs[ASSET] = ("b" if mode == "different_hash" else "a") * 64
    directory = tmp_path / "input-chunks"
    directory.mkdir()
    refs = []
    for ref, content in pack_inputs(inputs):
        if mode != "missing_chunk":
            (directory / f"{ref.sha256}.json").write_bytes(content)
        refs.append(ref.model_dump())
    assert len(refs) > 1
    draft.update(
        schema_version=2,
        candidate={"input_chunks": refs, "assets": {}, "source_revision": source_revision(inputs)},
    )
    pr["draft"] = receipt(put(tmp_path, "large.json", draft))
    pr["closures"] = []
    code, report = offline("budget-replay", put(tmp_path, "replay.json", manifest))
    if mode == "match":
        assert code == 0 and report["paired_prs"] == 1
    else:
        assert code == 2 and report["paired_prs"] == 0
        assert (
            "different bytes" if mode == "different_hash" else "inventory incomplete"
        ) in report["prs"][0]["reason"]


def timing_history(folder, count):
    cases = {name: Case(seconds=10) for name in SUITE}
    return [
        receipt(captured_xml(folder, i, cases, seconds=40), BASE) for i in range(10, 10 + count)
    ]


def second_pr(folder, first):
    commit = "c" * 40
    draft = json.loads((folder / first["draft"]["path"]).read_bytes())
    draft["candidate_commit"] = commit
    row = {
        "pr": "fixture-2",
        "commit": commit,
        "plan_at": PLAN,
        "draft": receipt(put(folder, "second.json", draft), commit),
        "closures": [],
        "mappings": {**first["mappings"], "commit": commit},
        "manual_ranking": {**first["manual_ranking"], "commit": commit},
        "history": timing_history(folder, 16),
    }
    for i, (role, names) in enumerate(
        (("full", SUITE), ("automatic", [PRIMARY]), ("manual", [INPUT])), start=5
    ):
        row[role] = receipt(captured_xml(folder, i, {n: Case() for n in names}), commit, LATE)
    return row


def test_replay_keeps_distinct_history_at_the_limit(tmp_path):
    manifest = replay_fixture(tmp_path)
    manifest["prs"].append(second_pr(tmp_path, manifest["prs"][0]))
    code, report = offline("budget-replay", put(tmp_path, "pr.json", manifest))
    assert code == 0 and report["paired_prs"] == 2


@pytest.mark.parametrize("partial", [False, True])
@pytest.mark.parametrize("reexport", [False, True])
@pytest.mark.parametrize("position", [0, -1])
@pytest.mark.parametrize("count", [16, 17])
def test_history_conflict_cannot_disappear_at_the_limit(
    tmp_path, partial, reexport, position, count
):
    manifest = replay_fixture(tmp_path)
    first = manifest["prs"][0]
    later = second_pr(tmp_path, first)
    manifest["prs"].append(later)
    if partial:
        del later["draft"]
    borrowed = tmp_path / first["full"]["path"]
    if reexport:
        copy = tmp_path / "reexport.xml"
        copy.write_bytes(borrowed.read_bytes() + b"\n")
        borrowed = copy
    if count == 17:
        later["history"].append(first["history"][0])
    later["history"][position] = receipt(borrowed, BASE)
    output = tmp_path / "report.json"
    code, report = offline("budget-replay", put(tmp_path, "pr.json", manifest), "--output", output)
    assert code == 2 and report["state"] == "incomplete"
    if count == 16:
        assert report["paired_prs"] == 0
        assert all("Conflicting execution" in row["reason"] for row in report["prs"])
    else:
        assert "16 entries in history" in report["error"]
        assert "summary" not in report and not output.exists()


@pytest.mark.parametrize("history", [{}, [None], None, []])
def test_partial_history_distinguishes_invalid_structure_from_absence(tmp_path, history):
    manifest = replay_fixture(tmp_path)
    manifest["prs"].append(
        {"pr": "partial", "commit": "c" * 40, "archived_at": LATE, "history": history}
    )
    code, report = offline("budget-replay", put(tmp_path, "pr.json", manifest))
    assert code == 2
    if history is None or history == []:
        assert report["paired_prs"] == 1 and "history" in report["prs"][1]["missing"]
    else:
        assert "history" in report["error"] and "summary" not in report


def test_archive_planners_index_history_and_check_candidate_observations():
    # Classify new planners here after exercising their coverage policy and
    # cross-receipt conflicts at the public boundary.
    root = Path(__file__).resolve().parents[2]
    helpers = {"Archives", "prepare_plans", "index_executions", "validate_observations"}
    calls = Counter()
    for directory in (root / "Server/src", root / "tools"):
        for path in directory.rglob("*.py"):
            source = path.read_bytes()
            if not any(name.encode() in source for name in helpers):
                continue
            for node in ast.walk(ast.parse(source)):
                if not isinstance(node, ast.Call):
                    continue
                name = getattr(node.func, "id", None) or getattr(node.func, "attr", None)
                if name == "validate_observations" and isinstance(node.func, ast.Name):
                    continue  # tools/workload_cohorts.py has an unrelated standalone function.
                if name in helpers:
                    calls[path.relative_to(root).as_posix(), name] += 1
    assert calls == {
        (file, name): 1
        for file in ("Server/src/cli/utils/verification_pr_replay.py", "tools/prospective_nunit.py")
        for name in helpers
    }

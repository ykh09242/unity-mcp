"""The public trial report keeps the whole paired cohort and its evidence boundaries."""

import hashlib
import json
from pathlib import Path
import sys

import pytest

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))

from tools.experiments import live_agent_report as report
from tools.experiments import live_agent_trial as trial


def test_private_absolute_paths_are_removed_but_the_actual_scene_and_uri_survive():
    answer = "Opened Assets/Scenes/Grove.unity ([machine](C:\\Users\\example\\world.unity))."
    assert (
        report.public_text(answer) == "Opened Assets/Scenes/Grove.unity ([machine]([local path]))."
    )
    assert report.public_text("mcpforunity://editor/state") == "mcpforunity://editor/state"


@pytest.mark.parametrize("suffix", ["", "/family"])
def test_live_registry_observation_is_separate_from_the_claim_that_it_caused_failure(suffix):
    native = {
        "rows": [
            {
                "tool_name": "family",
                "state": "disabled",
                "stage": "native_enablement",
                "reason": "native_disabled",
            }
        ]
    }
    calls = [
        {"name": f"mcpforunity://tool-diagnostics{suffix}", "result": {"data": {"native": native}}}
    ]
    assert report.native_blockers(calls) == [{"index": 0, **native["rows"][0]}]


def test_wire_errors_preserve_both_tool_and_protocol_failures_without_local_paths():
    assert report.wire_error({"success": False, "error": "Unknown action 'set_holes'."}) == {
        "message": "Unknown action 'set_holes'."
    }
    assert report.wire_error({"code": -32602, "message": "Missing C:\\Users\\user\\local"}) == {
        "code": -32602,
        "message": "Missing [local path]",
    }


def test_replacement_registry_review_cannot_use_a_previous_grade(tmp_path):
    for folder in ("reviews-registry", "reviews-catalog"):
        (tmp_path / folder).mkdir()
        (tmp_path / folder / "case.json").write_text(json.dumps({"reviewer": folder}))
    assert report.read_ledger(tmp_path, {"id": "case"}, "registered_package")["review"] == {
        "reviewer": "reviews-registry"
    }
    assert report.read_ledger(tmp_path, {"id": "case"}, "first")["review"] == {
        "reviewer": "reviews-catalog"
    }


def test_published_counts_and_outcomes_match_every_actual_frozen_original():
    data = json.loads((trial.HERE / "live_agent_results.json").read_bytes())
    report.verify(data)
    assert data["summary"]["core"]["scheduled"] == data["summary"]["full"]["scheduled"] == 71
    for name in ("core", "full"):
        assert data["summary"][f"{name}/existing"]["scheduled"] == 59
        assert data["summary"][f"{name}/new"]["scheduled"] == 12
    delivered = next(r for r in data["cases"] if r["delivered"])
    delivered["actor_catalog"] = {"state": "mismatch"}
    with pytest.raises(ValueError, match="actor catalog"):
        report.verify(data)
    del delivered["actor_catalog"]
    for row in data["cases"]:
        row["actor_catalog"] = (
            {
                "state": "matched",
                "count": data["catalogs"][row["profile"]]["tools"],
                "sha256": "a" * 64,
            }
            if row["delivered"]
            else {"state": "undelivered"}
        )
    report.verify(data)
    delivered["actor_catalog"]["sha256"] = "b" * 64
    with pytest.raises(ValueError, match="actor catalog"):
        report.verify(data)
    data["cases"].pop()
    with pytest.raises(ValueError, match="coverage"):
        report.verify(data)


@pytest.mark.parametrize(
    "change",
    ["reordered", "replaced", "partial", "missing", "duplicate", "preflight", "wrong_lane"],
)
def test_comparison_requires_first_actor_catalog_from_the_serving_lane(tmp_path, change):
    from tools.experiments import tool_outcome_comparison as matched
    from tools.experiments import tool_outcome_report as draft

    directory = tmp_path / "receipts"
    folder = directory / "case"
    folder.mkdir(parents=True)
    frozen = {"id": "case", "task": "sample", "profile": "core", "query": "Inspect"}
    inventory = {"core": {"tools": ["one", "two"]}}
    trial.write(directory / "lane-0-inventories.json", inventory)
    preflight = {"core": {"tools": ["one", "other"]}} if change == "preflight" else inventory
    trial.write(tmp_path / "preflight-0.json", {"inventories": preflight})
    listing = {"time_ns": 10, "surface": "tools/list", "names": ["two", "one"], "more": False}
    first = listing.copy()
    if change == "replaced":
        first["names"] = ["one", "other"]
    if change == "duplicate":
        first["names"] = ["one", "one"]
    if change == "partial":
        first["more"] = True
    row = frozen | {
        "lane": "lane-1" if change == "wrong_lane" else "lane-0",
        "inventory": [] if change == "missing" else [listing | {"time_ns": 20}, first],
        "status": "timeout",
        "delivered": True,
        "prompt_sha256": hashlib.sha256(b"Inspect").hexdigest(),
        "answer": "",
        "seconds": 1,
        "calls": [],
    }
    trial.write(folder / "row.json", row)
    if change == "reordered":
        result = matched.observed(tmp_path, frozen, {})
        assert result["actor_catalog"]["state"] == "matched"
        assert result["outcome"] == "incomplete_answer"
    else:
        with pytest.raises(ValueError, match="actor catalog"):
            matched.observed(tmp_path, frozen, {})
    with pytest.MonkeyPatch.context() as patch:
        patch.setattr(draft, "schedule", lambda: [[frozen]])
        summary = draft.summarize(tmp_path, {})
        assert (summary[0]["actor_catalog"]["state"] == "matched") == (change == "reordered")

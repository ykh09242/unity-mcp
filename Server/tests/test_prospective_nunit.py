"""Synthetic same-head controls for the prospective native archive contract."""

import sys

import pytest
import prospective_nunit as native
from services.verification.input_chunks import source_revision
from tests.test_verification_pr_replay import (
    LATE,
    PLAN,
    metadata_change,
    put,
    receipt,
    replay_fixture,
    timing_history,
)


def test_frozen_native_plans_compare_independent_results_and_preserve_missing_full(tmp_path):
    archive = replay_fixture(tmp_path)
    row = {
        **archive["prs"][0],
        "schema": "prospective_nunit_inputs@1",
        "budget_ms": 10000,
        "manual_source": "fixture-human-receipt",
    }
    results = {r: {**row.pop(r), "started_at": LATE} for r in native.ROLES}
    inputs = put(tmp_path, "inputs.json", row)
    plan, *_ = native.prepare(inputs, PLAN)
    assert native.assess(inputs, plan)["state"] == "incomplete"
    inputs = put(tmp_path, "inputs.json", {**row, **results})
    report = native.assess(inputs, plan)
    assert report["state"] == "paired"
    assert report["additional_full_failures_caught_by_automatic"] == report["full_failures"]
    assert report["comparisons"]["manual"]["measured_seconds_saved"] == 32
    results["full"]["started_at"] = PLAN
    inputs = put(tmp_path, "inputs.json", {**row, **results})
    assert native.assess(inputs, plan)["full_failures"] is None
    changed = {**plan, "manual_source": "later human"}
    with pytest.raises(ValueError, match="Frozen"):
        native.assess(inputs, changed)


def test_three_unrelated_native_runs_never_prove_candidate_bytes(tmp_path):
    row = replay_fixture(tmp_path)["prs"][0]
    results = {r: {**row.pop(r), "started_at": LATE} for r in native.ROLES}
    draft_path = tmp_path / row["draft"]["path"]
    draft = native.read_json(draft_path)
    inputs = {"Assets/Unobserved.asset": "1" * 64}
    draft["candidate"].update(inputs=inputs, source_revision=source_revision(inputs))
    row.update(
        draft=receipt(put(tmp_path, draft_path.name, draft)),
        closures=[],
        schema="prospective_nunit_inputs@1",
        budget_ms=10000,
        manual_source="operator",
    )
    path = put(tmp_path, "inputs.json", row)
    plan = native.prepare(path, PLAN)[0]
    report = native.assess(put(tmp_path, "inputs.json", {**row, **results}), plan)
    assert report["state"] == "incomplete" and not report["executions"]
    assert all("lacks declared" in reason for reason in report["gaps"].values())


@pytest.mark.parametrize("packed", [False, True])
@pytest.mark.parametrize("conflict", [None, "draft", "automatic", "manual", "full", "unobserved"])
def test_frozen_candidate_requires_all_hashes_and_matching_asset_guids(
    tmp_path, monkeypatch, packed, conflict
):
    manifest = metadata_change(
        tmp_path,
        packed=packed,
        guid=("3" if conflict == "draft" else "1") * 32,
        observe_meta=conflict != "unobserved",
        conflicting_role=conflict,
    )
    row = manifest["prs"][0]
    row.update(schema="prospective_nunit_inputs@1", budget_ms=10000, manual_source="operator")
    results = {r: {**row.pop(r), "started_at": LATE} for r in native.ROLES}
    inputs = put(tmp_path, "inputs.json", row)
    plan, output = tmp_path / "plan.json", tmp_path / "result.json"
    monkeypatch.setattr(native, "stamp", lambda: PLAN)
    monkeypatch.setattr(sys, "argv", ["prospective_nunit", "freeze", str(inputs), str(plan)])
    native.main()
    put(tmp_path, "inputs.json", {**row, **results})
    monkeypatch.setattr(
        sys, "argv", ["prospective_nunit", "assess", str(inputs), str(plan), str(output)]
    )
    native.main()
    report = native.read_json(output)
    if conflict is None:
        assert report["state"] == "paired" and not report["gaps"]
    else:
        assert report["state"] == "incomplete"
        assert report["additional_full_failures_caught_by_automatic"] is None
        rejected = set(native.ROLES) if conflict in ("draft", "unobserved") else {conflict}
        assert set(report["gaps"]) == rejected
        reason = "lacks declared" if conflict == "unobserved" else "GUID"
        assert all(reason in gap for gap in report["gaps"].values())
        assert not rejected.intersection(report["executions"])


def test_prospective_history_limit_applies_before_reading_any_receipt(tmp_path):
    row = replay_fixture(tmp_path)["prs"][0]
    for role in native.ROLES:
        del row[role]
    row.update(schema="prospective_nunit_inputs@1", budget_ms=10000, manual_source="operator")
    row["history"] = timing_history(tmp_path, 16)
    assert native.prepare(put(tmp_path, "inputs.json", row), PLAN)[0]["plans"]
    row["history"].append({})
    del row["draft"]
    with pytest.raises(ValueError, match="16 entries in history"):
        native.prepare(put(tmp_path, "inputs.json", row), PLAN)

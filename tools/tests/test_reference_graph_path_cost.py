"""Reusing a prior graph transcript requires the same measurement inputs."""

import json
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
from tools.experiments import reference_graph_path_cost as cost


def test_reuse_preserves_current_metadata_and_rechecks_changed_inputs(tmp_path, monkeypatch):
    source = Path(cost.__file__).parents[2] / "Server/src/services/reference_graph/queries.py"
    output = tmp_path / "observations.jsonl"
    verified = tmp_path / "verified.jsonl"
    args = [
        "cost",
        "--quick",
        "--case-index",
        "5",
        "--baseline-source",
        str(source),
        "--scratch",
        str(tmp_path),
        "--output",
        str(output),
    ]
    monkeypatch.setattr(sys, "argv", args)
    calls = []
    actual = cost.run_query

    def query(*a, **kw):
        calls.append(a[3])
        return actual(*a, **kw)

    monkeypatch.setattr(cost, "run_query", query)
    cost.main()
    row = json.loads(output.read_text())
    assert calls == ["verify", "verify"]
    args.extend(["--verified-path", str(verified)])
    for changes in (
        {"benchmark_sha256": "old"},
        {"python": "older"},
        {"sqlite": "old"},
        {"fixture_sha256": "0" * 64},
        {"page_digest": None},
        {"route_edges": 1},
        {},
    ):
        calls.clear()
        verified.write_text(json.dumps({**row, **changes, "foreign": "must not propagate"}) + "\n")
        cost.main()
        result = json.loads(output.read_text().splitlines()[-1])
        assert calls == (["verify", "verify"] if changes else [])
        assert result == row

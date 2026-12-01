"""Keep the public snapshot limits in sync with the native asset search."""

import math
from pathlib import Path
import re

import pytest


ROOT = Path(__file__).resolve().parents[2]
SOURCE = ROOT / "MCPForUnity/Editor/Helpers/AssetSearchSnapshots.cs"
GUIDE = ROOT / "website/docs/guides/asset-search.md"


@pytest.mark.parametrize(
    ("constant", "label", "unit", "scale"),
    [
        ("MaximumSnapshots", "Snapshots per Editor domain", "", 1),
        ("MaximumRows", "Matching rows per snapshot", "", 1),
        ("MaximumPayloadBytes", "Aggregate UTF-8 payload", " MiB", 1024 * 1024),
        ("MaximumStringCharacters", "Characters per string", "", 1),
        ("MaximumRowBytes", "Serialized bytes per row", " KiB", 1024),
        ("LifetimeSeconds", "Lifetime from search start", " seconds", 1),
    ],
)
def test_documented_limit_matches_native_search(constant, label, unit, scale):
    declaration = re.search(rf"\b{constant}\s*=\s*([\d\s*]+);", SOURCE.read_text(encoding="utf-8"))
    assert declaration, f"Unknown native constant expression for {constant}"
    value = math.prod(int(factor) for factor in declaration[1].split("*"))
    assert value % scale == 0
    expected_row = f"| {label} | {value // scale:,}{unit} |"
    assert expected_row in GUIDE.read_text(encoding="utf-8").splitlines()

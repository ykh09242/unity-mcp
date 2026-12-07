"""Every Editor caller of the first-match GameObject resolvers is classified.

The first-match resolvers pick one object for an ambiguous name and can load a
persistent asset. Write paths use GameObjectLookup.FindMutationTarget or
ResolveMutationTarget instead. A new caller of the legacy resolvers must be
added here with the reason its contract differs.
"""

from pathlib import Path
import re

EDITOR = Path(__file__).resolve().parents[2] / "MCPForUnity" / "Editor"
LEGACY_CALL = re.compile(r"\b(?:GameObjectLookup\.FindByTarget|ObjectResolver\.ResolveGameObject)\(")

CLASSIFIED = {
    # The resolver's own implementation.
    "Helpers/ObjectResolver.cs": "defines ResolveGameObject",
    # An explicit instance ID cannot be ambiguous.
    "Tools/ManageComponents.cs": "explicit by_id branch",
    # Read-only binding root for curve paging; asset roots are valid inputs.
    "Tools/Animation/ClipRoundTrip.cs": "read-only curve binding root",
    # Method restricted to by_id/by_name/by_path; writes are bound to a revision holding the IDs.
    "Tools/Terrain/TerrainState.cs": "revision-bound terrain selection",
}


def _callers():
    found = {}
    for path in EDITOR.rglob("*.cs"):
        text = path.read_text(encoding="utf-8-sig")
        count = sum(
            1
            for line in text.splitlines()
            if LEGACY_CALL.search(line) and "public static" not in line and not line.lstrip().startswith("//")
        )
        if count:
            found[path.relative_to(EDITOR).as_posix()] = count
    return found


def test_legacy_first_match_resolver_callers_are_classified():
    callers = _callers()
    assert set(callers) == set(CLASSIFIED), (
        "Classify each new first-match resolver caller or route it through FindMutationTarget: "
        f"{sorted(set(callers) ^ set(CLASSIFIED))}"
    )


def test_classified_callers_keep_a_single_call_site():
    # A second legacy call in a classified file needs its own review.
    assert all(count == 1 for count in _callers().values()), _callers()

"""Every Editor caller of the first-match GameObject resolvers is classified.

The first-match resolvers pick one object for an ambiguous name and can load a
persistent asset. Write paths use GameObjectLookup.FindMutationTarget or
ResolveMutationTarget instead. A new caller of a first-match resolver must be
added here with the reason its contract differs.
"""

from pathlib import Path
import re

EDITOR = Path(__file__).resolve().parents[2] / "MCPForUnity" / "Editor"
FIRST_MATCH_CALL = re.compile(
    r"\b(?:GameObjectLookup\.FindByTarget|ObjectResolver\.ResolveGameObject|Resolve<GameObject>)\("
    r"|typeof\(GameObject\)\)\s+as\s+GameObject"
    r"|SearchGameObjects\([^;]*maxResults:\s*1\)"
)

# Relative path -> (call count, reason the contract differs from a unique write target).
CLASSIFIED = {
    "Helpers/ObjectResolver.cs": (2, "the resolver's own implementation"),
    "Tools/Terrain/TerrainState.cs": (
        1,
        "methods restricted; writes bound to a revision holding the IDs",
    ),
    "Tools/MaterialRenderState.cs": (
        1,
        "read branch; the edit branch uses ResolveRendererMutationTarget",
    ),
    "Tools/ManageMaterial.cs": (1, "explicit Assets/ prefab asset path"),
    "Tools/ManageUI.cs": (3, "explicit Assets/ prefab asset paths and a stored-ID comparison"),
    "Tools/ManageScene.cs": (2, "screenshot camera and view-target reads"),
}


def _callers():
    found = {}
    for path in EDITOR.rglob("*.cs"):
        text = path.read_text(encoding="utf-8-sig")
        count = sum(
            1
            for line in text.splitlines()
            if FIRST_MATCH_CALL.search(line)
            and not line.lstrip().startswith("//")
            and not re.search(r"\b(?:public|internal|private)\s+static\s+\S+\s+\w+\(", line)
        )
        if count:
            found[path.relative_to(EDITOR).as_posix()] = count
    return found


def test_first_match_resolver_callers_are_classified():
    callers = _callers()
    expected = {path: count for path, (count, _) in CLASSIFIED.items()}
    assert callers == expected, (
        "Classify each new first-match resolver caller or route it through FindMutationTarget: "
        f"found {callers}, expected {expected}"
    )


def test_mutation_resolver_receives_the_original_selector_type():
    bad = []
    for path in EDITOR.rglob("*.cs"):
        if re.search(
            r"GameObjectLookup\.ResolveMutationTarget\(\s*\w+\.ToString\(",
            path.read_text(encoding="utf-8-sig"),
        ):
            bad.append(path.relative_to(EDITOR).as_posix())
    assert not bad, f"Pass the original JToken before selecting a mutation target: {bad}"

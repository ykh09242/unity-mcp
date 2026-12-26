from hashlib import sha256
from types import SimpleNamespace

import pytest

from services.reference_graph.analysis import AnalysisIndex, Catalog, parse_csharp
from services.reference_graph.change_evidence import explain_asset_references
from services.verification.evidence_reuse import _references_confirmed
from services.verification.player_runner import _reference_evidence


@pytest.mark.parametrize("defines", [[], ["SHOP_TEXT"]])
def test_default_analysis_leaves_extension_receiver_unresolved_without_a_host(defines):
    source = """class Shop {}
static class Loader {
    public static object Load(this Shop shop, string key) => UnityEngine.Resources.Load(key);
    public static object Load(this Shop shop, int key) => null;
}
class Caller {
    object Open(Shop shop) {
#if SHOP_TEXT
        var key = "Shop";
#else
        var key = 17;
#endif
        return shop.Load(key);
    }
}"""
    context = {
        "state": "available",
        "assembly": "Game",
        "defines": defines,
        "references": [],
        "revision": "candidate",
    }
    facts = parse_csharp("owner", "Assets/Changed.cs", source, context=context)
    result = AnalysisIndex([facts], Catalog([])).analyze("owner")
    assert {"line": 13, "call": "shop.Load", "reason": "unresolved_receiver"} in result.unresolved
    assert not result.edges


def test_prefab_move_preserves_serialized_guid_and_separates_unobserved_dynamic_key():
    guid = "b" * 32
    source = """using UnityEngine;
class Inventory {
    const string Badge = "Inventory/Badge";
    Object Open() { var asset = Resources.Load(Badge); Record("resources", Badge, asset); return asset; }
    Object Preview(string runtimeKey) => Resources.Load(runtimeKey);
}"""
    yaml = f"%YAML 1.1\n--- !u!114 &72\nMonoBehaviour:\n  badge: {{fileID: 1, guid: {guid}, type: 3}}\n"

    def snapshot(key, script):
        return explain_asset_references(
            asset_guid=guid,
            assets=[
                {
                    "guid": guid,
                    "path": f"Assets/Resources/{key}.prefab",
                    "keys": [{"scheme": "resources", "value": key}],
                }
            ],
            scripts={"Assets/Inventory.cs": script},
            serialized={"Assets/Market.unity": yaml},
            previous_keys=["Inventory/Badge"],
        )

    original = snapshot("Inventory/Badge", source)
    broken = snapshot("Market/Badge", source)
    repaired = snapshot("Market/Badge", source.replace("Inventory/Badge", "Market/Badge"))
    for observed, state in [
        (original, "catalog_match"),
        (broken, "key_not_found"),
        (repaired, "catalog_match"),
    ]:
        rows = {row["kind"]: row for row in observed["findings"]}
        assert rows["serialized_guid"]["state"] == "target_guid_retained"
        assert (
            rows["serialized_guid"]["path"] == "Assets/Market.unity"
            and rows["serialized_guid"]["line"] == 4
        )
        assert rows["loader_key"]["state"] == state and rows["loader_key"]["line"] == 4
        assert rows["dynamic_key"]["state"] == "unresolved" and rows["dynamic_key"]["line"] == 5
        assert "guid" not in rows["dynamic_key"]


@pytest.mark.parametrize(
    ("method", "key", "neighbor", "expected"),
    [
        ("Load", "props/barrel", None, "key_not_found"),
        ("LoadAsync", "PROPS/BARREL", "Props/Barrel", "provider_changed"),
        ("LoadAll", "Props", None, "key_not_found"),
        ("LoadAll", "props/", "Props/Nested/Crate", "provider_changed"),
        ("LoadAll", "Props/Barrel", "Props/Barrel", "provider_changed"),
        ("LoadAll", "Pro", None, None),
        ("Load", "Props", None, None),
        ("LoadAsync", "Props", None, None),
        ("LoadAll", "", "Props/Crate", "catalog_match"),
        ("LoadAll", "items", "Items/Crate", "catalog_match"),
        ("Load", "Items/Barrel", None, "catalog_match"),
    ],
)
def test_moved_resources_keep_the_call_location_and_provider(
    tmp_path, method, key, neighbor, expected
):
    script = "Assets/Loader.cs"
    source = f'using UnityEngine;\nclass Loader {{ object Get() => Resources.{method}("{key}"); }}'
    (tmp_path / "Assets").mkdir()
    (tmp_path / script).write_bytes(source.encode())
    guid = "b" * 32
    assets = {"Assets/Resources/Items/Barrel.prefab": guid}
    if neighbor:
        assets[f"Assets/Resources/{neighbor}.prefab"] = "c" * 32
    candidate = SimpleNamespace(inputs={script: sha256(source.encode()).hexdigest()}, assets=assets)
    prepared = SimpleNamespace(
        project=tmp_path,
        root=tmp_path,
        candidate_id="candidate",
        candidate=candidate,
        baseline=SimpleNamespace(assets={"Assets/Resources/Props/Barrel.prefab": guid}),
    )
    evidence = _reference_evidence(prepared)
    findings = evidence["assets"][guid]["findings"]
    if expected is None:
        assert not findings
        return
    (row,) = findings
    assert row["kind"] == "loader_key" and row["state"] == expected
    assert row["line"] == 2 and row["path"] == script and row["key"] == key
    assert row["scheme"] == "resources" and row["guid"] == guid
    assert row["mode"] == ("all" if method == "LoadAll" else "single")
    if expected == "provider_changed":
        assert row["resolved_guids"] == ["c" * 32]
    stage = {"state": "passed", "evidence": evidence}
    assert _references_confirmed(stage, candidate) == (expected == "catalog_match")


def test_wrapper_modes_and_addressables_do_not_borrow_a_resources_provider():
    source = """using UnityEngine;
using UnityEngine.AddressableAssets;
class Loader {
    static void Open(string path) { Resources.Load(path); Resources.LoadAll(path); }
    void Test() {
        Open("Props");
        Addressables.LoadAssetAsync<Object>("Props/Barrel");
        Resources.Load("Props/Barrel");
    }
}"""
    guid = "a" * 32
    result = explain_asset_references(
        asset_guid=guid,
        assets=[{"guid": guid, "path": "Assets/Barrel.prefab"}],
        scripts={"Assets/Loader.cs": source},
        serialized={},
        previous_keys=["Props/Barrel"],
    )
    rows = [row for row in result["findings"] if row["kind"] == "loader_key"]
    assert [(row["line"], row["key"], row["mode"]) for row in rows] == [
        (6, "Props", "all"),
        (8, "Props/Barrel", "single"),
    ]


@pytest.mark.parametrize("provider", ["not_installed", "not_configured"])
def test_absent_addressables_and_reconfigured_catalog_preserve_guid_and_label_evidence(provider):
    guid = "1" * 32
    catalog = Catalog([{"guid": guid, "path": "Assets/Badge.prefab", "addressables": provider}])
    assert catalog.resolve("addressables", "badges") == (set(), "provider_unavailable")
    assert catalog.resolve("guid", guid) == ({"asset:" + guid}, None)
    catalog.update(
        [
            {
                "guid": n * 32,
                "path": f"Assets/{name}.prefab",
                "addressables": "available",
                "keys": [
                    {"scheme": "addressables", "value": name},
                    {"scheme": "addressables_label", "value": "badges"},
                ],
            }
            for n, name in (("1", "InventoryBadge"), ("2", "MarketBadge"))
        ]
    )
    assert catalog.resolve("addressables", "OldBadge") == (set(), "key_not_found")
    assert catalog.resolve("guid", guid) == ({"asset:" + guid}, None)
    assert catalog.resolve("addressables", "badges", "all") == (
        {"asset:" + n * 32 for n in "12"},
        None,
    )
    assert catalog.resolve("addressables", "badges") == (set(), "ambiguous_key")

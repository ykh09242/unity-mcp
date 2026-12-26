"""Explain a candidate asset using explicitly selected source and catalog snapshots."""

import json

from services.reference_graph.analysis import (
    AnalysisIndex,
    Catalog,
    SerializedScanError,
    iter_serialized_references,
    parse_csharp,
)


def explain_asset_references(
    *, asset_guid, assets, scripts, serialized, previous_keys=(), contexts=None
):
    catalog = Catalog(assets)
    target = "asset:" + asset_guid.lower()
    facts = [
        parse_csharp(path, path, source, context=(contexts or {}).get(path))
        for path, source in sorted(scripts.items())
    ]
    index = AnalysisIndex(facts, catalog)
    findings = []
    coverage = {"selected_sources_only", "partial_static"}
    remaining_bytes = 32 * 1024

    def retain(finding):
        nonlocal remaining_bytes
        size = len(json.dumps(finding).encode()) + 1
        if len(findings) >= 128 or size > remaining_bytes:
            coverage.add("finding_limit")
            return
        remaining_bytes -= size
        findings.append(finding)

    targets, _ = catalog.resolve("guid", asset_guid)
    for path, text in sorted(serialized.items()):
        try:
            for ref in iter_serialized_references(text):
                if ref.guid == asset_guid.lower():
                    retain(
                        {
                            "kind": "serialized_guid",
                            "state": "target_guid_retained"
                            if target in targets
                            else "missing_from_catalog",
                            "path": path,
                            "line": ref.line,
                            "guid": ref.guid,
                            "file_id": ref.file_id,
                            "confidence": "possible",
                        }
                    )
        except SerializedScanError:
            coverage.add("serialized_scan_incomplete")
    # Only Resources keys are supplied by the baseline. Resolve the same bound
    # call against both snapshots, including folder descendants and aliases.
    previous = Catalog(
        [
            {
                "guid": asset_guid,
                "path": "",
                "keys": [{"scheme": "resources", "value": key} for key in previous_keys],
            }
        ]
    )
    for path in sorted(scripts):
        item = index.facts[path]
        coverage.update(issue["reason"] for issue in item.diagnostics)
        for call_index, call in enumerate(item.calls):
            site = {"path": path, "line": call.line, "call": call.name}
            seen = set()
            for lookup in index.call_lookups(path, call_index):
                if isinstance(lookup, str):
                    if lookup == "dynamic_key":
                        retain(dict(site, kind="dynamic_key", state="unresolved", reason=lookup))
                    else:
                        coverage.add(lookup)
                    continue
                effect, key = lookup
                identity = (effect.scheme, key, effect.mode)
                if identity in seen:
                    continue
                seen.add(identity)
                providers, reason, _ = catalog.resolve_detail(*identity)
                row = dict(
                    site,
                    kind="loader_key",
                    key=key,
                    scheme=effect.scheme,
                    mode=effect.mode,
                    confidence="possible",
                    guid=asset_guid.lower(),
                )
                if target in providers:
                    retain(dict(row, state="catalog_match"))
                elif effect.scheme == "resources" and target in previous.resolve(*identity)[0]:
                    state = reason or "provider_changed"
                    resolved = sorted(provider.removeprefix("asset:") for provider in providers)
                    retain(dict(row, state=state, reason=state, resolved_guids=resolved))
                elif reason and reason != "excluded":
                    coverage.add(reason)
    return {"findings": findings, "coverage": sorted(coverage)}

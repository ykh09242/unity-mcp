"""A scoped, deterministic directory for agents choosing operations from their declarations."""

from collections import defaultdict
import hashlib
from itertools import zip_longest
import json
from typing import Literal, NotRequired, TypedDict

from pydantic_core import to_jsonable_python

from services.registry.action_catalog import (
    action_card,
    action_guidance,
    concrete_resources,
    declared_actions,
    operation_owner,
    resource_observation,
    resource_templates,
    tool_contract_descriptor,
    tool_description,
)


class FamilyCatalogResponse(TypedDict):
    scope: Literal["mcp_context", "local_catalog"]
    selection: Literal["agent"]
    matching: Literal["catalog"]
    query: str | None
    route_surfaces: str
    readiness: Literal["unobserved"]
    offset: int
    view: NotRequired[Literal["families", "operations"]]
    families: NotRequired[list[dict]]
    family: NotRequired[str]
    operations: NotRequired[list[dict]]
    hint: NotRequired[str]
    total: NotRequired[int]
    next_offset: NotRequired[int | None]
    catalog_fingerprint: NotRequired[str]
    error_code: NotRequired[Literal["catalog_changed"]]
    restart_call: NotRequired[dict]
    next_call: NotRequired[dict]
    open_family: NotRequired[dict]
    selectable_catalog: NotRequired[dict]
    success: NotRequired[Literal[False]]
    error: NotRequired[str]


def _summary(description):
    return (description or "").strip().partition("\n")[0].partition(". ")[0][:240]


def _family_purpose(bindings):
    if len(bindings) == 1:
        entry, action = bindings[0]
        guidance = action_guidance(entry, action)
        if guidance and guidance.purpose:
            return _summary(guidance.purpose)
        return action.replace("_", " ") if action else _summary(tool_description(entry))

    by_tool = defaultdict(list)
    for entry, action in bindings:
        name = entry["name"]
        by_tool[name].append((action or name).replace("_", " "))
    # Surface a visible capability from each facade before adding more of its actions.
    labels = dict.fromkeys(
        label for row in zip_longest(*by_tool.values()) for label in row if label is not None
    )
    summary = ""
    for label in labels:
        candidate = f"{summary}, {label}" if summary else label
        if len(candidate) > 237:
            return summary + "..."
        summary = candidate
    return summary


def _family_directory(entries, resources, route_surfaces, *, visible_names, blocked):
    advertised = True if visible_names is not None else None
    directory = {}
    tools = {}
    reads = {}
    if route_surfaces != "resources":
        owners = defaultdict(list)
        for entry in sorted(entries, key=lambda item: item["name"]):
            name = entry["name"]
            if visible_names is not None and name not in visible_names:
                continue
            for action in list(dict.fromkeys(declared_actions(entry))) or [None]:
                if ("tool", name, action or "") not in blocked:
                    owners[operation_owner(name, action) if action else name].append(
                        (entry, action)
                    )
        for owner, bindings in owners.items():
            purpose = _family_purpose(bindings)
            bindings.sort(key=lambda binding: (binding[0]["name"], binding[1] or ""))
            source = next((e for e, _ in bindings if e["name"] == owner), None)
            entry, selector = bindings[0]
            # A public binding identifies the family even when its native owner is hidden.
            family = owner if source else f"action:{entry['name']}/{selector}"
            tools[family] = bindings
            directory[family] = {
                "family": family,
                "kind": "tool",
                "purpose": purpose,
                "tools": list(dict.fromkeys(e["name"] for e, _ in bindings)),
                "count": len(bindings),
            }
    if route_surfaces != "tools":
        for item in [*concrete_resources(resources), *resource_templates(resources)]:
            template = "uri_template" in item
            kind = "resource_template" if template else "resource"
            key = item["uri_template"] if template else item["uri"]
            if (kind, key, "") in blocked:
                continue
            directory[key] = {
                "family": key,
                "kind": kind,
                "purpose": _summary(item["description"]),
                "count": 1,
            }
            reads[key] = {
                "kind": kind,
                "uri_template" if template else "uri": key,
                "name": item["name"],
                "purpose": item["description"],
                "intent": "observe",
                "required_parameters": item.get("required_parameters", []),
                **({"optional_parameters": item["optional_parameters"]} if template else {}),
                **(
                    {"observation": item["observation"]}
                    if item.get("observation")
                    else resource_observation(item)
                ),
                "advertised": advertised,
                "readiness": "unobserved",
            }
    return directory, tools, reads


def local_family_directory(entries, resources, route_surfaces):
    """Collect the complete offline directory in the same order as agent browsing."""
    directory, _, _ = _family_directory(
        entries, resources, route_surfaces, visible_names=None, blocked=set()
    )
    return [directory[key] for key in sorted(directory)]


def browse_families(
    request, entries, resources, *, visible_names, blocked
) -> FamilyCatalogResponse:
    directory, tools, reads = _family_directory(
        entries, resources, request.route_surfaces, visible_names=visible_names, blocked=blocked
    )
    advertised = True if visible_names is not None else None
    # Rebuild from visible bindings on every call so a continuation cannot retain revoked access.
    # Hash each effective descriptor once; materialize only the requested page's cards.
    descriptors = {}
    families = []
    for key in sorted(directory):
        bindings = []
        for entry, action in tools.get(key, ()):
            name = entry["name"]
            if name not in descriptors:
                descriptors[name] = tool_contract_descriptor(entry)
            bindings.append((name, action))
        families.append((directory[key], bindings if bindings else reads[key]))
    encoded = json.dumps(
        (families, descriptors), sort_keys=True, separators=(",", ":"), default=to_jsonable_python
    ).encode("ascii")
    fingerprint = hashlib.sha256(encoded).hexdigest()
    response = {
        "scope": "mcp_context" if visible_names is not None else "local_catalog",
        "selection": "agent",
        "matching": "catalog",
        "query": request.query,
        "route_surfaces": request.route_surfaces,
        "readiness": "unobserved",
        "offset": request.offset,
    }
    if request.catalog_fingerprint is not None and request.catalog_fingerprint != fingerprint:
        return {
            **response,
            "success": False,
            "error_code": "catalog_changed",
            "error": "The visible catalog changed. Restart the directory without offset, family or catalog_fingerprint.",
        }
    response["catalog_fingerprint"] = fingerprint
    start, end = request.offset, request.offset + request.limit
    if request.family is None:
        keys = sorted(directory)
        total = len(keys)
        response.update(
            view="families",
            families=[directory[k] for k in keys[start:end]],
            hint="Continue with next_offset and catalog_fingerprint. Compare each family's purpose with the user's request, then open relevant IDs with selection=agent.",
        )
    elif request.family in directory:
        family = request.family
        total = directory[family]["count"]
        if family in tools:
            operations = [
                {
                    "kind": "tool",
                    **action_card(entry, selector),
                    "advertised": advertised,
                    "readiness": "unobserved",
                }
                for entry, selector in tools[family][start:end]
            ]
        else:
            operations = [reads[family]][start:end]
        response.update(
            view="operations",
            family=family,
            operations=operations,
            hint="Read all pages of each chosen family. Compare what each binding returns or changes, its inputs and effects, then select an exact offered binding.",
        )
    else:
        return {
            **response,
            "success": False,
            "error": "Unknown family in this scope. Read the current family directory.",
        }
    return {**response, "total": total, "next_offset": end if end < total else None}

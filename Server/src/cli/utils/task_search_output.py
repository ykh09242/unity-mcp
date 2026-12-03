"""Bounded human-readable discovery with support and next-inspection context."""

from __future__ import annotations

import json

from collections.abc import Mapping
from typing import TYPE_CHECKING

from cli.utils.followup import followup_command

if TYPE_CHECKING:
    from cli.utils.config import CLIConfig
    from services.registry.task_search import SearchResponse, SearchRoute


def _summary(value: str, limit: int = 240) -> str:
    compact = " ".join(value.split())
    return compact if len(compact) <= limit else compact[:limit] + "..."


def _route_target(route: SearchRoute) -> str:
    return (
        route.get("uri")
        or route.get("uri_template")
        or ".".join(value for value in (route.get("tool"), route.get("operation")) if value)
    )


def _resource_continuation(route: Mapping) -> list[str]:
    call = route.get("read_call") or route.get("native_read_after_expansion")
    if not call:
        return []
    target = route["read_target"]
    lines = [
        f"    In the authorized MCP client for {target['host']}:{target['port']}: "
        + json.dumps(call, ensure_ascii=False)
    ]
    if root := target.get("expected_project_root"):
        lines.append("    Expected project root: " + json.dumps(root, ensure_ascii=False))
    for label, key in (("Required", "required_parameters"), ("Optional", "optional_parameters")):
        if values := route.get(key):
            lines.append(f"    {label} URI variables: " + ", ".join(values))
    if guidance := route.get("read_guidance"):
        lines.append("    " + guidance)
    return lines


def _group_summary(result: SearchResponse) -> list[str]:
    groups = result["route_groups"]
    lines = [f"Route groups: {len(groups)} shown of {result['total_route_groups']} matches"]
    if groups and result["recommended_action"] == "browse_catalog":
        lines.append("Weak lexical evidence. Browse by purpose before choosing an action.")
    return lines


def format_task_search_table(result: SearchResponse, config: CLIConfig) -> str:
    """Render each route with identifiers that can be copied into the next call."""
    groups = result["route_groups"]
    if not groups:
        return format_task_search(result, config)

    headings = ("Group", "Kind", "Tool or URI", "Action", "Purpose")
    rows = [
        (
            str(index),
            route["kind"],
            route.get("tool") or _route_target(route),
            route.get("operation") or "",
            _summary(route["purpose"], 80),
        )
        for index, group in enumerate(groups, 1)
        for route in (group["representative"], *group["alternatives"])
    ]
    widths = [max(map(len, column)) for column in zip(headings, *rows, strict=True)]
    lines = [
        *_group_summary(result),
        " | ".join(
            cell.ljust(width) for cell, width in zip(headings, widths, strict=True)
        ).rstrip(),
        "-+-".join("-" * width for width in widths),
    ]
    lines.extend(
        " | ".join(cell.ljust(width) for cell, width in zip(row, widths, strict=True)).rstrip()
        for row in rows
    )
    for group in groups:
        for route in (group["representative"], *group["alternatives"]):
            continuation = _resource_continuation(route)
            if continuation:
                lines.extend(("", _route_target(route), *continuation))
    lines.extend(("", result["note"]))
    return "\n".join(lines)


def format_task_search(result: SearchResponse, config: CLIConfig) -> str:
    """Show useful suggestions without implying runtime availability or permission."""
    entries = result["results"]
    groups = result["route_groups"]
    lines = _group_summary(result)
    for group in groups:
        route = group["representative"]
        lines.append(f"  {route['kind']} {_route_target(route)} — {_summary(route['purpose'])}")
        if route.get("evidence_limit") and route["kind"] != "resource_template":
            lines.append("    " + _summary(route["evidence_limit"]))
        lines.extend(_resource_continuation(route))
        for alternative in group["alternatives"]:
            lines.append(f"    Alternative {alternative['kind']} {_route_target(alternative)}")
            lines.extend(_resource_continuation(alternative))
    if diagnosis := result.get("no_match"):
        lines.append(
            f"No matching tools or resources ({diagnosis['reason']}). {diagnosis['explanation']}"
        )
        for alternative in diagnosis["alternatives"]:
            obs = alternative["observation"]
            lines.append(
                f"  Alternative {_route_target(alternative)} [{obs['source']}]: "
                + ", ".join(obs["values"])
            )
            if alternative.get("arguments"):
                lines.append(
                    "    Arguments: " + json.dumps(alternative["arguments"], sort_keys=True)
                )
            if alternative.get("required_parameters"):
                lines.append("    Requires: " + ", ".join(alternative["required_parameters"]))
            if obs.get("conditions"):
                lines.append("    " + obs["conditions"])
            lines.append("    Readiness: " + alternative["readiness"])
            lines.extend(_resource_continuation(alternative))
        if diagnosis["alternatives_truncated"]:
            lines.append("  More declared alternatives exist within this scope.")
    elif not groups:
        lines.append("No matching tools or resources. Browse the catalog to select by purpose.")
    for group in result["navigation"]["groups"]:
        lines.append(f"  {group['group']}: {group['purpose']}")
    if result["navigation"]["resources"]["total"]:
        lines.append("  resources: " + result["navigation"]["resources"]["purpose"])
    if result["navigation"]["resource_templates"]["total"]:
        lines.append(
            "  resource_templates: " + result["navigation"]["resource_templates"]["purpose"]
        )
        lines.append(
            "  " + followup_command(config, ["tool", "catalog", "--group", "resource_templates"])
        )
    lines.append("  " + followup_command(config, ["tool", "catalog"]))
    for entry in entries:
        lines.append(f"\n{entry['name']} [{entry['maturity']}] — {_summary(entry['title'])}")
        if entry["description"]:
            lines.append("  " + _summary(entry["description"]))
        actions = entry["actions"]
        if actions:
            labels = [
                _summary(action, 128)
                + (
                    " [experimental]"
                    if entry["action_maturity"].get(action) == "experimental"
                    else ""
                )
                for action in actions[:8]
            ]
            lines.append("  Actions: " + ", ".join(labels))
            if len(actions) > 8:
                lines.append(
                    f"  {len(actions) - 8} more actions; use --format json for all details."
                )
        requirements = entry["requirements"]
        for requirement in requirements[:3]:
            lines.append("  Requires: " + _summary(requirement))
        if len(requirements) > 3:
            lines.append("  More requirements omitted; use --format json for all details.")
        skills = entry["official_skills"]
        for skill in skills[:2]:
            lines.append(f"  Skill: {_summary(skill['name'], 128)} — {_summary(skill['url'], 512)}")
        if len(skills) > 2:
            lines.append("  More skill links omitted; use --format json for all details.")
        lines.append("  Readiness: unobserved; inspect the selected Editor before execution.")
        lines.append("  Inspect: " + followup_command(config, ["tool", "describe", entry["name"]]))
    if result["route_groups_truncated"] or result["truncated"]:
        lines.append("\nMore matches exist; narrow the query or increase --limit (maximum 20).")
    lines.append("\n" + result["note"])
    return "\n".join(lines)

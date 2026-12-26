"""Output formatting utilities for CLI."""

from typing import Any

import click
from unity_mcp_evidence.formatting import (
    format_as_json,
    format_as_table,
    format_as_text,
    format_output as _format_output,
)


_CONTINUATION_KEYS = ("next_cursor", "nextCursor", "next_offset", "nextOffset")


def _has_continuation(value: Any, depth: int = 0) -> bool:
    """Detect a cursor, offset or has-more continuation in a payload or its nested pages."""
    if not isinstance(value, dict) or depth > 3:
        return False
    if any(key in value for key in _CONTINUATION_KEYS):
        return True
    if isinstance(value.get("has_more"), bool) or isinstance(value.get("hasMore"), bool):
        return True
    return any(_has_continuation(item, depth + 1) for item in value.values())


def format_output(
    data: Any,
    format_type: str = "text",
    *,
    show_success_message: bool = False,
    detailed_lists: bool = False,
    complete_lists: bool = False,
) -> str:
    """Render a bounded summary and keep reusable identifiers outside truncated cells."""
    # A printed continuation must not skip rows that the bounded summary would elide.
    if _has_continuation(data):
        complete_lists = True
    summary = _format_output(
        data,
        format_type,
        show_success_message=show_success_message,
        detailed_lists=detailed_lists,
        complete_lists=complete_lists,
    )
    if format_type == "json" or not isinstance(data, dict):
        return summary
    lines = []
    if format_type == "table" and isinstance(data.get("instances"), list):
        lines.extend(
            format_instance_line(row) for row in data["instances"] if isinstance(row, dict)
        )
    payload = data.get("data", data.get("result", data))
    if not isinstance(payload, dict) or data.get("success") is False:
        return "\n".join([summary, *lines])
    if format_type == "table" and payload.get("next_cursor") is not None:
        for key in ("next_cursor", "revision"):
            if payload.get(key) is not None:
                lines.append(f"{key}: {payload[key]}")
    # A refresh table abbreviates the entire data object to a single cell.
    # Keep the final job and the validated next call usable outside that cell.
    if format_type == "table" and isinstance(payload.get("compilation"), dict):
        job = payload["compilation"]
        if job.get("compile_id") and isinstance(payload.get("compilation_goal_satisfied"), bool):
            lines.append(f"compile_id: {job['compile_id']}")
            lines.append(f"compilation_goal_satisfied: {payload['compilation_goal_satisfied']}")
            if isinstance(payload.get("follow_up"), dict):
                lines.append(f"follow_up: {format_as_json(payload['follow_up'])}")
    return "\n".join([summary, *lines])


def format_search_output(
    result: dict[str, Any], format_type: str, *, continuation: str, show_handles: bool = False
) -> str:
    """Keep follow-up arguments outside the bounded human-readable summaries."""
    if (
        format_type == "json"
        or not result.get("success")
        or not isinstance(result.get("data"), dict)
    ):
        return format_output(result, format_type)

    data = dict(result["data"])
    token = data.pop(continuation, None)
    lines = []
    if show_handles:
        projection = data.pop("projection", [])
        lines.extend(
            f"Handle for {row['instanceID']}: {row.get('handle') or '(unavailable)'}"
            for row in projection
        )
    if token is not None:
        lines.append(f"{continuation}: {token}")
    summary = format_output({**result, "data": data}, format_type, complete_lists=True)
    return "\n".join([summary, *lines])


def format_instance_line(instance: dict[str, Any]) -> str:
    """Show the full instance selector in human-readable discovery output."""
    project = instance.get("project", "Unknown")
    version = instance.get("unity_version", "Unknown")
    hash_id = instance.get("hash", "")
    display_id = f"{project}@{hash_id}" if hash_id else project
    return f"  • {display_id} (Unity {version})"


def print_success(message: str) -> None:
    """Print a success message."""
    click.echo(f"✅ {message}")


def print_error(message: str) -> None:
    """Print an error message to stderr."""
    click.echo(f"❌ {message}", err=True)


def print_warning(message: str) -> None:
    """Print a warning message."""
    click.echo(f"⚠️  {message}")


def print_info(message: str, *, err: bool = False) -> None:
    """Print an info message."""
    click.echo(f"ℹ️  {message}", err=err)


__all__ = [
    "format_as_json",
    "format_as_table",
    "format_as_text",
    "format_instance_line",
    "format_output",
    "print_error",
    "print_info",
    "print_success",
    "print_warning",
]

"""Shared formatting for retained evidence and full CLI output."""

import json
from itertools import islice
from typing import Any

import click


class ConfigurationFormat(click.Choice):
    """Output-format errors describe the allowed values without echoing rejected input."""

    def convert(
        self,
        value: str | None,
        param: click.Parameter | None,
        ctx: click.Context | None,
    ) -> str:
        try:
            return super().convert(value, param, ctx)
        except click.BadParameter:
            raise click.BadParameter(
                "Choose text, json, or table (input omitted).", ctx=ctx, param=param
            ) from None


OUTPUT_FORMAT_TYPE = ConfigurationFormat(["text", "json", "table"])
_TABLE_ROW_LIMIT = 50


def format_output(
    data: Any,
    format_type: str = "text",
    *,
    show_success_message: bool = False,
    detailed_lists: bool = False,
    complete_lists: bool = False,
) -> str:
    """Format output based on requested format type.

    Args:
        data: Data to format
        format_type: One of 'text', 'json', 'table'
        show_success_message: Opt in when the formatter owns success acknowledgements.
            Existing commands that print their own success text leave this disabled.
        detailed_lists: Render nested list fields instead of compact name/id summaries.
        complete_lists: Render every list row. Callers set it when they print a continuation
            cursor, so following that cursor never skips rows this page did not display.

    Returns:
        Formatted string
    """
    if format_type == "json":
        return format_as_json(data)
    elif format_type == "table":
        return format_as_table(data, complete_lists=complete_lists)
    else:
        return format_as_text(
            data,
            show_success_message=show_success_message,
            detailed_lists=detailed_lists,
            complete_lists=complete_lists,
        )


def format_as_json(data: Any) -> str:
    """Format data as pretty-printed JSON."""
    try:
        return json.dumps(data, indent=2, default=str)
    except (TypeError, ValueError) as e:
        return json.dumps({"error": f"JSON serialization failed: {e}", "raw": str(data)})


def format_as_text(
    data: Any,
    indent: int = 0,
    *,
    show_success_message: bool = True,
    detailed_lists: bool = False,
    complete_lists: bool = False,
) -> str:
    """Format data as human-readable text."""
    prefix = "  " * indent

    if data is None:
        return f"{prefix}(none)"

    if isinstance(data, dict):
        # Check for error response
        if "success" in data and not data.get("success"):
            error = data.get("error") or data.get("message") or "Unknown error"
            lines = [f"{prefix}❌ Error: {_bounded_detail(error)}"]
            details = {key: value for key, value in data.items() if key not in ("success", "error")}
            rendered = list(islice(_failure_detail_lines(details, indent), 81))
            lines.extend(rendered[:80])
            if len(rendered) > 80:
                lines.append(f"{prefix}... (more details omitted; use --format json)")
            text = "\n".join(lines)
            if len(text) > 12000:
                text = text[:12000] + "\n... (more details omitted; use --format json)"
            return text

        # Check for success response with data
        if "success" in data and data.get("success"):
            result = data.get("data") or data.get("result") or data
            if result != data:
                return format_as_text(
                    result,
                    indent,
                    show_success_message=show_success_message,
                    detailed_lists=detailed_lists,
                    complete_lists=complete_lists,
                )
            if (
                show_success_message
                and data.get("message")
                and not any(
                    key not in ("success", "error", "message", "data", "result") for key in data
                )
            ):
                return f"{prefix}{data['message']}"

        lines = []
        for key, value in data.items():
            if key in ("success", "error", "message") and "success" in data:
                continue  # Skip meta fields
            if isinstance(value, dict):
                lines.append(f"{prefix}{key}:")
                lines.append(
                    format_as_text(
                        value,
                        indent + 1,
                        detailed_lists=detailed_lists,
                        complete_lists=complete_lists,
                    )
                )
            elif isinstance(value, list):
                lines.append(f"{prefix}{key}: [{len(value)} items]")
                if complete_lists or len(value) <= 10:
                    for i, item in enumerate(value):
                        lines.append(
                            f"{prefix}  [{i}] {_format_list_item(item, detailed=detailed_lists, indent=indent + 2, complete=complete_lists)}"
                        )
                else:
                    for i, item in enumerate(value[:5]):
                        lines.append(
                            f"{prefix}  [{i}] {_format_list_item(item, detailed=detailed_lists, indent=indent + 2, complete=complete_lists)}"
                        )
                    lines.append(f"{prefix}  ... ({len(value) - 10} more)")
                    for i, item in enumerate(value[-5:], len(value) - 5):
                        lines.append(
                            f"{prefix}  [{i}] {_format_list_item(item, detailed=detailed_lists, indent=indent + 2, complete=complete_lists)}"
                        )
            else:
                lines.append(f"{prefix}{key}: {value}")
        return "\n".join(lines)

    if isinstance(data, list):
        if not data:
            return f"{prefix}(empty list)"
        lines = [f"{prefix}[{len(data)} items]"]
        shown = data if complete_lists else data[:20]
        for i, item in enumerate(shown):
            lines.append(
                f"{prefix}  [{i}] {_format_list_item(item, detailed=detailed_lists, indent=indent + 2, complete=complete_lists)}"
            )
        if len(data) > len(shown):
            lines.append(f"{prefix}  ... ({len(data) - 20} more)")
        return "\n".join(lines)

    return f"{prefix}{data}"


def _bounded_detail(value: Any) -> str:
    """Keep human-readable diagnostic values finite; JSON stays lossless."""
    text = str(value)
    return text if len(text) <= 300 else text[:300] + "... (truncated; use --format json)"


def _failure_detail_lines(value: Any, indent: int, depth: int = 0):
    """Render structured outcomes with indices instead of list-item summaries."""
    prefix = "  " * indent
    if depth >= 8:
        yield f"{prefix}... (nested details omitted; use --format json)"
    elif isinstance(value, dict):
        # Keep execution/rollback summaries visible before large collections.
        items = sorted(
            value.items(),
            key=lambda pair: isinstance(pair[1], dict) + 2 * isinstance(pair[1], list),
        )
        for key, item in islice(items, 30):
            label = _bounded_detail(key)
            if isinstance(item, (dict, list)):
                yield f"{prefix}{label}:"
                yield from _failure_detail_lines(item, indent + 1, depth + 1)
            else:
                yield f"{prefix}{label}: {_bounded_detail(item)}"
        if len(value) > 30:
            yield f"{prefix}... ({len(value) - 30} fields omitted; use --format json)"
    elif isinstance(value, list):
        for index, item in enumerate(value[:20]):
            if isinstance(item, (dict, list)):
                yield f"{prefix}[{index}]:"
                yield from _failure_detail_lines(item, indent + 1, depth + 1)
            else:
                yield f"{prefix}[{index}]: {_bounded_detail(item)}"
        if len(value) > 20:
            yield f"{prefix}... ({len(value) - 20} items omitted; use --format json)"
    else:
        yield f"{prefix}{_bounded_detail(value)}"


def _format_list_item(
    item: Any, *, detailed: bool = False, indent: int = 0, complete: bool = False
) -> str:
    """Format a single list item."""
    if detailed and isinstance(item, (dict, list)):
        return "\n" + format_as_text(item, indent, detailed_lists=True, complete_lists=complete)
    if isinstance(item, dict):
        # Try to find a name/id field for display
        name = item.get("name") or item.get("Name") or item.get("id") or item.get("Id")
        if name:
            extra = ""
            if complete and item.get("path"):
                extra = f" ({item['path']})"
                instance_id = item.get("instanceID") or item.get("instanceId")
                if instance_id:
                    extra += f" (ID: {instance_id})"
            elif "instanceID" in item:
                extra = f" (ID: {item['instanceID']})"
            elif "path" in item:
                extra = f" ({item['path']})"
            if complete:
                remaining = {
                    key: value
                    for key, value in item.items()
                    if key not in {"name", "Name", "path", "instanceID", "instanceId"}
                }
                if remaining:
                    extra += " " + json.dumps(remaining, ensure_ascii=False, default=str)
            return f"{name}{extra}"
        # Fallback to compact representation
        return json.dumps(item, default=str, ensure_ascii=False)[: None if complete else 80]
    return str(item)[: None if complete else 80]


def format_as_table(data: Any, *, complete_lists: bool = False) -> str:
    """Format data as an ASCII table."""
    row_limit = None if complete_lists else _TABLE_ROW_LIMIT
    if isinstance(data, dict):
        result = data
        # Check for success response with data
        if "success" in data and data.get("success"):
            # Empty page summaries are legitimate values. Falling back to the
            # enclosing response would wrap the same empty object forever.
            result = next(
                (data[key] for key in ("data", "result", "items") if data.get(key) is not None),
                data,
            )
            if isinstance(result, list):
                return _build_table(
                    result, row_limit=row_limit, cell_limit=None if complete_lists else 40
                )
            if (
                complete_lists
                and isinstance(result, dict)
                and result is not data
                and "success" in result
            ):
                return format_as_table(result, complete_lists=True)
        if complete_lists and isinstance(result, dict) and data.get("success") is not False:
            # A page with a continuation lists every row in full; scalars stay in a
            # key/value table and nested objects (such as a nested page) render the same way.
            scalars = [
                [str(k), str(v)] for k, v in result.items() if not isinstance(v, (list, dict))
            ]
            sections = (
                [_build_table(scalars, headers=["Key", "Value"], row_limit=None, cell_limit=None)]
                if scalars
                else []
            )
            for key, value in result.items():
                if isinstance(value, list):
                    sections.append(
                        f"{key}:\n" + _build_table(value, row_limit=None, cell_limit=None)
                    )
                elif isinstance(value, dict):
                    sections.append(
                        f"{key}:\n"
                        + format_as_table({"success": True, "data": value}, complete_lists=True)
                    )
            return "\n\n".join(sections)

        # Single dict as key-value table
        rows = [[str(k), str(v)[:60]] for k, v in islice(data.items(), _TABLE_ROW_LIMIT)]
        rendered = _build_table(rows, headers=["Key", "Value"], total_rows=len(data))
        if data.get("success") is False:
            rendered += "\n\n" + format_as_text(data)
        return rendered

    if isinstance(data, list):
        return _build_table(data, row_limit=row_limit, cell_limit=None if complete_lists else 40)

    return str(data)


def _build_table(
    data: list[Any],
    headers: list[str] | None = None,
    *,
    total_rows: int | None = None,
    row_limit: int | None = _TABLE_ROW_LIMIT,
    cell_limit: int | None = 40,
) -> str:
    """Build an ASCII table from list data."""
    if not data:
        return "(no data)"

    total_rows = len(data) if total_rows is None else total_rows
    data = data if row_limit is None else data[:row_limit]

    # Convert list of dicts to rows
    if all(isinstance(item, dict) for item in data):
        if headers is None:
            headers = list(dict.fromkeys(key for item in data for key in item))
        rows = [[str(item.get(h, ""))[:cell_limit] for h in headers] for item in data]
    elif all(isinstance(item, (list, tuple)) for item in data):
        rows = [[str(cell)[:cell_limit] for cell in row] for row in data]
        if headers is None:
            headers = [f"Col{i}" for i in range(max(len(row) for row in data))]
    else:
        rows = [[str(item)[: 60 if cell_limit is not None else None]] for item in data]
        headers = headers or ["Value"]

    # Calculate column widths
    col_widths = [len(h) for h in headers]
    for row in rows:
        for i, cell in enumerate(row):
            if i < len(col_widths):
                padding = min(len(cell), 64) if cell_limit is None else len(cell)
                col_widths[i] = max(col_widths[i], padding)

    # Build table
    lines = []

    # Header
    header_line = " | ".join(h.ljust(col_widths[i]) for i, h in enumerate(headers))
    lines.append(header_line)
    lines.append("-+-".join("-" * w for w in col_widths))

    # Rows
    for row in rows:
        row_line = " | ".join(
            (row[i] if i < len(row) else "").ljust(col_widths[i]) for i in range(len(headers))
        )
        lines.append(row_line)

    if total_rows > len(rows):
        lines.append(f"... ({total_rows - len(rows)} more rows)")

    return "\n".join(lines)

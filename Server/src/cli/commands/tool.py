"""Tool listing and inspection of actual server-advertised schemas."""

from __future__ import annotations

from typing import TYPE_CHECKING, get_args

import click

from services.registry.action_catalog import ObservationSource, ObservationValue
from services.registry.task_search import RouteSurfaces

from cli.commands.custom_tool_scaffold import scaffold_command

from cli.utils.config import get_config
from cli.utils.output import format_output, print_error
from cli.utils.connection import run_list_custom_tools, handle_unity_errors

if TYPE_CHECKING:
    from services.registry.action_catalog import CatalogEntry, CatalogResource


def _load_offline_catalog() -> tuple[list[CatalogEntry], list[CatalogResource]]:
    from pathlib import Path

    import services.resources as resources_package
    import services.tools as tools_package
    from services.registry import get_registered_resources, get_registered_tools
    from utils.module_discovery import discover_modules

    list(discover_modules(Path(tools_package.__file__).parent, tools_package.__name__))
    list(discover_modules(Path(resources_package.__file__).parent, resources_package.__name__))
    return get_registered_tools(), get_registered_resources()


def _list_custom_tools() -> None:
    config = get_config()
    result = run_list_custom_tools(config)
    if config.format != "text":
        click.echo(format_output(result, config.format))
        return

    if not isinstance(result, dict) or not result.get("success", True):
        click.echo(format_output(result, config.format))
        return

    tools = result.get("tools")
    if tools is None:
        data = result.get("data", {})
        tools = data.get("tools") if isinstance(data, dict) else None
    if not isinstance(tools, list):
        click.echo(format_output(result, config.format))
        return

    click.echo(f"Custom tools ({len(tools)}):")
    for i, t in enumerate(tools):
        name = t.get("name") if isinstance(t, dict) else str(t)
        click.echo(f"  [{i}] {name}")


@click.group("tool")
def tool():
    """List project tools or inspect a named server-advertised tool."""
    pass


@tool.command("list")
@click.option(
    "--advertised", is_flag=True, help="Read all tools advertised by the connected MCP server."
)
@handle_unity_errors
def list_tools(advertised: bool) -> None:
    """List project custom tools, or the live MCP inventory with --advertised."""
    if not advertised:
        _list_custom_tools()
        return

    import anyio
    from cli.utils.advertised_tools import list_advertised_tools

    config = get_config()
    result = anyio.run(list_advertised_tools, config)
    if config.format == "json":
        click.echo(format_output(result, config.format))
        return
    click.echo(f"Advertised tools ({result['total']}):")
    if config.format == "table":
        click.echo(f"Scope: {result['scope']}")
        if instance := result["requested_instance"]:
            click.echo(f"Requested instance: {instance}")
        click.echo(f"Protocol: {result['observed_protocol']}")
        click.echo(f"Consistency: {result['consistency']}")
    if result["consistency"] == "unverified_multi_page":
        click.echo(
            "Page consistency could not be verified because change notifications were unavailable."
        )
    names = [entry["name"] for entry in result["tools"]]
    if config.format == "table":
        click.echo()
        click.echo("Name")
        click.echo("-" * max(map(len, ["Name", *names])))
        for name in names:
            click.echo(name)
    else:
        for name in names:
            click.echo(f"  {name}")


def _validate_query(_ctx, _param, value):
    if value is None:
        return None
    if not value.strip() or len(value) > 512:
        raise click.BadParameter("use 1..512 characters including a non-whitespace character")
    return value


@tool.command("search")
@click.argument("query", required=False, callback=_validate_query)
@click.option("--limit", type=click.IntRange(1, 20), default=5, show_default=True)
@click.option(
    "--selection",
    type=click.Choice(["ranked", "agent"]),
    default="ranked",
    show_default=True,
    help="Use agent for exhaustive browsing or ranked for lexical and required evidence search.",
)
@click.option("--family", help="Agent browse only. An exact family ID. QUERY is optional.")
@click.option(
    "--offset", type=click.IntRange(min=0), default=0, help="Agent selection page offset."
)
@click.option(
    "--catalog-fingerprint", help="Agent selection fingerprint returned by the preceding page."
)
@click.option(
    "--catalog-query",
    callback=_validate_query,
    help="Ranked search only. Alternate terms such as a known API identifier.",
)
@click.option(
    "--intent",
    type=click.Choice(["observe", "interact", "edit"]),
    help="Ranked search only. Filter routes by the requested outcome.",
)
@click.option(
    "--observation-source",
    type=click.Choice(get_args(ObservationSource)),
    help="Ranked search only. Require this evidence source. QUERY is optional.",
)
@click.option(
    "--required-value",
    multiple=True,
    type=click.Choice(get_args(ObservationValue)),
    help="Ranked search only. Repeat to require every listed result field.",
)
@click.option(
    "--route-surfaces",
    type=click.Choice(get_args(RouteSurfaces)),
    default="both",
    show_default=True,
    help="Select which invocation surfaces can appear in grouped routes.",
)
def search(
    query: str | None,
    limit: int,
    catalog_query: str | None,
    intent: str | None,
    observation_source: str | None,
    required_value: tuple[str, ...],
    route_surfaces: RouteSurfaces,
    selection: str,
    family: str | None,
    offset: int,
    catalog_fingerprint: str | None,
) -> None:
    """Search the offline local catalog by task purpose, without a Unity connection.

    Open the directory with --selection agent. Use --family for an exact family page.
    QUERY is optional for agent browsing. Omit it for requests over 512 characters.
    Advertisement and project readiness remain unobserved in this offline scope.
    """
    from pydantic import ValidationError
    from services.registry.task_search import SearchRequest, search_catalog

    try:
        request = SearchRequest(
            selection=selection,
            family=family,
            offset=offset,
            catalog_fingerprint=catalog_fingerprint,
            query=query,
            catalog_query=catalog_query,
            limit=limit,
            intent=intent,
            observation_source=observation_source,
            required_values=list(required_value) or None,
            route_surfaces=route_surfaces,
        )
    except ValidationError as error:
        detail = error.errors(include_input=False)[0]
        raise click.UsageError(detail["msg"]) from error
    entries, resources = _load_offline_catalog()
    result = search_catalog(request, entries, resources=resources)
    config = get_config()
    from cli.utils.resource_guidance import add_resource_guidance

    add_resource_guidance(result, config)
    if selection == "agent":
        import json
        from cli.utils.followup import followup_command

        if (next_offset := result.get("next_offset")) is not None:
            arguments = [
                "tool",
                "search",
                "--selection",
                "agent",
                "--limit",
                str(request.limit),
                "--offset",
                str(next_offset),
                "--route-surfaces",
                request.route_surfaces,
                "--catalog-fingerprint",
                result["catalog_fingerprint"],
            ]
            if request.family is not None:
                arguments.extend(["--family", request.family])
            if request.query is not None:
                arguments.extend(["--", request.query])
            result["next_command"] = followup_command(config, arguments)
        click.echo(json.dumps(result, ensure_ascii=False, indent=2))
        if result.get("success") is False:
            raise click.exceptions.Exit(2)
    elif config.format == "text":
        from cli.utils.task_search_output import format_task_search

        click.echo(format_task_search(result, config))
    elif config.format == "table":
        from cli.utils.task_search_output import format_task_search_table

        click.echo(format_task_search_table(result, config))
    else:
        click.echo(format_output(result, config.format))


@tool.command("families")
@click.option(
    "--route-surfaces",
    type=click.Choice(get_args(RouteSurfaces)),
    default="both",
    show_default=True,
    help="Select which invocation surfaces to include.",
)
def families(route_surfaces: RouteSurfaces) -> None:
    """Print the complete offline family directory as compact JSON in one call."""
    import json
    from services.registry.family_catalog import local_family_directory

    entries, resources = _load_offline_catalog()
    directory = local_family_directory(entries, resources, route_surfaces)
    result = {
        "scope": "local_catalog",
        "route_surfaces": route_surfaces,
        "readiness": "unobserved",
        "total": len(directory),
        "families": [
            {field: row[field] for field in ("family", "kind", "purpose", "count")}
            for row in directory
        ],
        "hint": "Open a family with tool search --selection agent --family ID.",
    }
    click.echo(json.dumps(result, ensure_ascii=False, separators=(",", ":")))


@tool.command("catalog")
@click.option(
    "--group",
    help="Select a tool group, resources, resource_templates or skills.",
)
@click.option("--tool", "tool_name", help="List actions of one exact tool.")
@click.option("--operation", help="Select one declared action of --tool.")
@click.option("--query", help="Filter public catalog metadata within --group or --tool.")
@click.option("--offset", type=click.IntRange(min=0), default=0, show_default=True)
@click.option("--limit", type=click.IntRange(1, 20), default=20, show_default=True)
@click.option(
    "--intent",
    type=click.Choice(["observe", "interact", "edit"]),
    help="Browse classified actions of the selected tool or group.",
)
def catalog(
    group: str | None,
    tool_name: str | None,
    operation: str | None,
    query: str | None,
    offset: int,
    limit: int,
    intent: str | None,
) -> None:
    """Browse the complete offline catalog for agent semantic selection.

    Start with the group index, then compare tool purposes and actions. Use
    tool describe NAME for the live schema before execution. Use --group skills
    to browse the skill files shipped with this Python package.
    """
    import json
    from pathlib import Path

    import services.resources as resources_package
    import services.tools as tools_package
    from services.registry import get_registered_resources, get_registered_tools
    from services.registry.action_catalog import CatalogRequest, browse_catalog
    from utils.module_discovery import discover_modules

    try:
        request = CatalogRequest(
            group=group,
            tool=tool_name,
            operation=operation,
            query=query,
            offset=offset,
            limit=limit,
            intent=intent,
        )
        list(discover_modules(Path(tools_package.__file__).parent, tools_package.__name__))
        if request.includes_resources:
            list(
                discover_modules(
                    Path(resources_package.__file__).parent, resources_package.__name__
                )
            )
        resources = get_registered_resources()
        if request.tool is None and request.group in (None, "skills"):
            from transport.skills_extension import packaged_skill_catalog

            resources = [*resources, *packaged_skill_catalog()]
        result = browse_catalog(request, get_registered_tools(), resources=resources)
    except ValueError as error:
        raise click.UsageError(str(error)) from error
    from cli.utils.resource_guidance import add_resource_guidance

    add_resource_guidance(result, get_config())
    # Catalog nesting and exact continuation offsets must survive text/table modes.
    click.echo(json.dumps(result, ensure_ascii=False, indent=2))


@tool.command("read-skill")
@click.argument("uri")
def read_skill(uri: str) -> None:
    """Print an offline packaged skill file by its exact skill:// URI."""
    from transport.skills_extension import read_packaged_skill

    try:
        content = read_packaged_skill(uri)
    except KeyError:
        raise click.BadParameter(
            "choose an exact URI from tool catalog --group skills", param_hint="URI"
        ) from None
    except (OSError, ValueError, TypeError, RecursionError):
        raise click.ClickException(
            "The installed skill bundle is unavailable or invalid."
        ) from None
    click.echo(content.encode("utf-8") if isinstance(content, str) else content, nl=False)


def _validate_name(_ctx, _param, value):
    if not 1 <= len(value) <= 128 or not all(
        character.isalnum() or character in "_.-" for character in value
    ):
        raise click.BadParameter("use 1..128 letters, digits, underscores, dots or hyphens")
    return value


def _inspect(name, protocol, *, schema_only=False):
    import json
    from functools import partial

    import anyio
    from cli.utils.tool_description import inspect_tool

    config = get_config()
    receipt = anyio.run(partial(inspect_tool, config, name, protocol=protocol))
    payload = receipt.model_dump(mode="json")
    if schema_only:
        click.echo(json.dumps(payload, ensure_ascii=False, indent=2))
    else:
        click.echo(format_output(payload, config.format))
    raise click.exceptions.Exit(receipt.exit_code)


@tool.command("describe")
@click.argument("name", callback=_validate_name)
@click.option(
    "--protocol", type=click.Choice(["auto", "legacy"]), default="auto", show_default=True
)
def describe(name, protocol):
    """Describe NAME for this CLI connection; hidden-tool causes may be unknown."""
    _inspect(name, protocol)


@tool.command("schema")
@click.argument("name", callback=_validate_name)
@click.option(
    "--protocol", type=click.Choice(["auto", "legacy"]), default="auto", show_default=True
)
def schema(name, protocol):
    """Print NAME's complete schema receipt as JSON, regardless of --format.

    Project-declared metadata is distinct from an advertised callable schema.
    """
    _inspect(name, protocol, schema_only=True)


@click.group("custom_tool")
def custom_tool():
    """Alias for tool management (custom tools)."""
    pass


@custom_tool.command("list")
@handle_unity_errors
def list_custom_tools():
    """List custom tools registered for the active Unity project."""
    _list_custom_tools()


tool.add_command(scaffold_command)
custom_tool.add_command(scaffold_command)

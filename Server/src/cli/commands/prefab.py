"""Prefab CLI commands."""

import json
import sys
import click
from cli.utils.parsers import admit_json_inputs
from typing import Optional, Any

from cli.utils.config import get_config
from cli.utils.output import format_output, print_error, print_success
from cli.utils.connection import run_command, handle_unity_errors
from cli.utils.parsers import parse_value_safe, refuse_blank
from cli.utils.key_values import reject_repeated_key
from services.animator_actions import unique_input_fields


@click.group()
def prefab():
    """Prefab operations - info, hierarchy, open, save, close, create prefabs."""
    pass


@prefab.command("overrides")
@click.argument("target")
@click.option(
    "--object-id",
    type=click.IntRange(-(2**31), 2**31 - 1),
    help="Filter by GameObject/component instance ID",
)
@click.option("--property-filter", help="Case-insensitive property-path substring")
@click.option("--offset", default=0, type=click.IntRange(min=0))
@click.option("--page-size", default=100, type=click.IntRange(1, 500))
@handle_unity_errors
def overrides(
    target: str, object_id: int | None, property_filter: str | None, offset: int, page_size: int
) -> None:
    """List scene prefab instance overrides and IDs for explicit apply/revert selection."""
    config = get_config()
    params = {"action": "list_overrides", "target": target, "offset": offset, "pageSize": page_size}
    if object_id is not None:
        params["objectId"] = object_id
    if property_filter is not None:
        params["propertyFilter"] = property_filter
    result = run_command("manage_prefabs", params, config)
    click.echo(_format_override_page(result, config.format))


def _format_override_page(result: dict, fmt: str) -> str:
    response = result.get("result", result)
    if fmt == "json" or not isinstance(response, dict) or response.get("success") is not True:
        return format_output(result, fmt)
    data = response.get("data")
    if not isinstance(data, dict) or not isinstance(entries := data.get("entries"), list):
        return format_output(result, fmt)

    def fields(record):
        for key, value in record.items():
            if (
                not isinstance(value, str)
                or not value.isprintable()
                or key in ("currentValue", "prefabValue")
            ):
                value = json.dumps(value)
            yield f"{key:<29} | {value}" if fmt == "table" else f"{key}: {value}"

    summary = {key: value for key, value in data.items() if key not in ("entries", "groups")}
    lines = ["Field                         | Value"] if fmt == "table" else []
    lines.extend(fields(summary))
    lines.extend(("", f"Overrides on this page: {len(entries)}"))
    for entry in entries:
        lines.extend(("", *fields(entry)))
    return "\n".join(lines)


@prefab.command("revert-overrides")
@click.argument("target")
@click.option(
    "--override-id",
    multiple=True,
    required=True,
    help="Exact overrideId from prefab overrides; repeat to select properties",
)
@click.option(
    "--expected-fingerprint",
    multiple=True,
    type=(str, str),
    metavar="OVERRIDE_ID FINGERPRINT",
    help="Guard every selected property with its listed reviewFingerprint; repeat per ID",
)
@handle_unity_errors
def revert_overrides(
    target: str, override_id: tuple[str, ...], expected_fingerprint: tuple[tuple[str, str], ...]
) -> None:
    """Revert explicitly selected scene prefab instance overrides with Undo."""
    config = get_config()
    params = {"action": "revert_overrides", "target": target, "overrideIds": list(override_id)}
    _add_reviewed_fingerprints(params, override_id, expected_fingerprint)
    click.echo(format_output(run_command("manage_prefabs", params, config), config.format))


@prefab.command("apply-overrides")
@click.argument("target")
@click.option(
    "--prefab-path", required=True, help="Destination prefabPath returned by prefab overrides"
)
@click.option(
    "--override-id",
    multiple=True,
    required=True,
    help="Exact overrideId; repeat to select properties",
)
@click.option(
    "--expected-fingerprint",
    multiple=True,
    type=(str, str),
    metavar="OVERRIDE_ID FINGERPRINT",
    help="Guard every selected property with its listed reviewFingerprint; repeat per ID",
)
@handle_unity_errors
def apply_overrides(
    target: str,
    prefab_path: str,
    override_id: tuple[str, ...],
    expected_fingerprint: tuple[tuple[str, str], ...],
) -> None:
    """Apply selected scene instance overrides to its nearest prefab asset."""
    config = get_config()
    params = {
        "action": "apply_overrides",
        "target": target,
        "prefabPath": prefab_path,
        "overrideIds": list(override_id),
    }
    _add_reviewed_fingerprints(params, override_id, expected_fingerprint)
    click.echo(format_output(run_command("manage_prefabs", params, config), config.format))


def _add_reviewed_fingerprints(params, ids, pairs):
    if pairs:
        expected = dict(pairs)
        if len(expected) != len(pairs) or expected.keys() != set(ids):
            raise click.BadParameter("Supply one expected fingerprint per selected override ID.")
        params["expectedFingerprints"] = expected


@prefab.command("open")
@click.argument("path")
@handle_unity_errors
def open_stage(path: str):
    """Open a prefab in the prefab stage for editing.

    \b
    Examples:
        unity-mcp prefab open "Assets/Prefabs/Player.prefab"
    """
    config = get_config()

    params: dict[str, Any] = {
        "action": "open_prefab_stage",
        "prefabPath": path,
    }

    result = run_command("manage_prefabs", params, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success(f"Opened prefab: {path}")


@prefab.command("close")
@click.option("--save", "-s", is_flag=True, help="Save the prefab before closing.")
@handle_unity_errors
def close_stage(save: bool):
    """Close the current prefab stage.

    \b
    Examples:
        unity-mcp prefab close
        unity-mcp prefab close --save
    """
    config = get_config()

    params: dict[str, Any] = {
        "action": "close_prefab_stage",
    }
    if save:
        params["saveBeforeClose"] = True

    result = run_command("manage_prefabs", params, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success("Closed prefab stage")


@prefab.command("save")
@handle_unity_errors
def save_stage():
    """Save the currently open prefab stage.

    \b
    Examples:
        unity-mcp prefab save
    """
    config = get_config()

    params: dict[str, Any] = {
        "action": "save_prefab_stage",
    }

    result = run_command("manage_prefabs", params, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success("Saved prefab stage")


@prefab.command("info")
@click.argument("path")
@click.option("--compact", "-c", is_flag=True, help="Show compact output (key values only).")
@handle_unity_errors
def info(path: str, compact: bool):
    """Get information about a prefab asset.

    \b
    Examples:
        unity-mcp prefab info "Assets/Prefabs/Player.prefab"
        unity-mcp prefab info "Assets/Prefabs/UI.prefab" --compact
    """
    config = get_config()

    params: dict[str, Any] = {
        "action": "get_info",
        "prefabPath": path,
    }

    result = run_command("manage_prefabs", params, config)
    # Get the actual response data from the wrapped result structure
    response_data = result.get("result", result)
    if (
        config.format != "json"
        and compact
        and response_data.get("success")
        and response_data.get("data")
    ):
        data = response_data["data"]
        click.echo(f"Prefab: {data.get('assetPath', path)}")
        click.echo(f"  Type: {data.get('prefabType', 'Unknown')}")
        click.echo(f"  Root: {data.get('rootObjectName', 'N/A')}")
        click.echo(f"  GUID: {data.get('guid', 'N/A')}")
        click.echo(f"  Components: {len(data.get('rootComponentTypes', []))}")
        click.echo(f"  Children: {data.get('childCount', 0)}")
        if data.get("isVariant"):
            click.echo(f"  Variant of: {data.get('parentPrefab', 'N/A')}")
    else:
        click.echo(format_output(result, config.format))


@prefab.command("hierarchy")
@click.argument("path")
@click.option("--compact", "-c", is_flag=True, help="Show compact output (names and paths only).")
@click.option("--show-prefab-info", "-p", is_flag=True, help="Show prefab nesting information.")
@click.option("--page-size", default=50, show_default=True, type=click.IntRange(1, 500))
@click.option("--cursor", help="Opaque next_cursor; keep identical path/page-size/max-depth.")
@click.option("--max-depth", default=64, show_default=True, type=click.IntRange(0, 128))
@handle_unity_errors
def hierarchy(
    path: str,
    compact: bool,
    show_prefab_info: bool,
    page_size: int,
    cursor: str | None,
    max_depth: int,
) -> None:
    """Get one bounded page of a prefab hierarchy; follow next_cursor to continue.

    \b
    Examples:
        unity-mcp prefab hierarchy "Assets/Prefabs/Player.prefab"
        unity-mcp prefab hierarchy "Assets/Prefabs/UI.prefab" --compact
        unity-mcp prefab hierarchy "Assets/Prefabs/Complex.prefab" --show-prefab-info
        unity-mcp prefab hierarchy "Assets/Prefabs/Player.prefab" --page-size 50 --cursor TOKEN
    """
    if cursor is not None and (
        len(cursor) != 32 or any(c not in "0123456789abcdef" for c in cursor)
    ):
        raise click.BadParameter(
            "Use the opaque 32-character next_cursor or omit it to restart.", param_hint="--cursor"
        )
    config = get_config()

    params: dict[str, Any] = {
        "action": "get_hierarchy",
        "prefabPath": path,
        "page_size": page_size,
        "max_depth": max_depth,
    }
    if cursor is not None:
        params["cursor"] = cursor

    result = run_command("manage_prefabs", params, config)
    # Get the actual response data from the wrapped result structure
    response_data = result.get("result", result)
    if (
        config.format != "json"
        and (compact or show_prefab_info)
        and response_data.get("success")
        and response_data.get("data")
    ):
        data = response_data["data"]
        items = data.get("items", [])
        for item in items:
            prefab_info = ""
            prefab = item.get("prefab", {})
            if compact:
                indent = "  " * item.get("path", "").count("/")
                if show_prefab_info and prefab.get("isNestedRoot"):
                    prefab_info = f" [nested: {prefab['assetPath']}]"
                identity = item.get("instanceId", item.get("instanceID"))
                label = f" (ID: {identity})" if identity is not None else ""
                click.echo(f"{indent}{item.get('path') or item.get('name')}{label}{prefab_info}")
            else:
                if prefab.get("isRoot"):
                    prefab_info = " [root]"
                elif prefab.get("isNestedRoot"):
                    prefab_info = f" [nested: {prefab.get('nestingDepth', 0)}]"
                identity = item.get("instanceId", item.get("instanceID"))
                label = f" (ID: {identity})" if identity is not None else ""
                click.echo(f"{item.get('path')}{label}{prefab_info}")
        click.echo(f"\nPage: {len(items)} objects")
        total = data.get("total")
        if total is None:
            click.echo("Total: unknown")
        else:
            click.echo(f"Total: {total} objects")
        if data.get("truncated"):
            click.echo("Incomplete page (truncated).")
        if data.get("next_cursor"):
            click.echo(
                f"Continue with --cursor {data['next_cursor']} "
                f"--page-size {page_size} --max-depth {max_depth} using the same path."
            )
        if data.get("depth_limited"):
            click.echo(f"Depth limited: descendants below max_depth={max_depth} are excluded.")
    else:
        click.echo(format_output(result, config.format, complete_lists=True))


@prefab.command("create")
@click.argument("target")
@click.argument("path")
@click.option("--overwrite", is_flag=True, help="Overwrite existing prefab at path.")
@click.option(
    "--include-inactive", is_flag=True, help="Include inactive objects when finding target."
)
@click.option(
    "--unlink-if-instance",
    is_flag=True,
    help="Create an independent prefab from the outermost instance root.",
)
@handle_unity_errors
def create(
    target: str, path: str, overwrite: bool, include_inactive: bool, unlink_if_instance: bool
):
    """Create a prefab from a scene GameObject.

    \b
    Examples:
        unity-mcp prefab create "Player" "Assets/Prefabs/Player.prefab"
        unity-mcp prefab create "Enemy" "Assets/Prefabs/Enemy.prefab" --overwrite
        unity-mcp prefab create "EnemyInstance" "Assets/Prefabs/BossEnemy.prefab" --unlink-if-instance
    """
    config = get_config()

    params: dict[str, Any] = {
        "action": "create_from_gameobject",
        "target": target,
        "prefabPath": path,
    }

    if overwrite:
        params["allowOverwrite"] = True
    if include_inactive:
        params["searchInactive"] = True
    if unlink_if_instance:
        params["unlinkIfInstance"] = True

    result = run_command("manage_prefabs", params, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success(f"Created prefab: {path}")


def _parse_vector3(value: str) -> list[float]:
    """Parse 'x,y,z' string to list of floats."""
    parts = value.split(",")
    if len(parts) != 3:
        raise click.BadParameter("Must be 'x,y,z' format")
    try:
        return [float(p.strip()) for p in parts]
    except ValueError as e:
        raise click.BadParameter(f"All components must be numeric, got: '{value}'") from e


def _parse_property(prop_str: str, text: bool = False) -> tuple[str, str, Any]:
    """Parse explicit 'Component::path=value' or legacy 'Component.prop=value'."""
    if "=" not in prop_str:
        raise click.BadParameter(
            "Must be 'Component::property.path=value' or 'Component.prop=value'"
        )
    comp_prop, val_str = prop_str.split("=", 1)
    if "::" in comp_prop:
        component, prop = comp_prop.split("::", 1)
        if "::" in prop:
            raise click.BadParameter("Use exactly one '::' component/property separator")
    elif "." in comp_prop:
        component, prop = comp_prop.rsplit(".", 1)
    else:
        raise click.BadParameter(
            "Must be 'Component::property.path=value' or 'Component.prop=value'"
        )
    if not component.strip() or not prop.strip():
        raise click.BadParameter(f"Component and property must be non-empty in '{comp_prop}'")
    if text:
        return component.strip(), prop.strip(), val_str

    val_str = val_str.strip()

    # Parse booleans
    if val_str.lower() == "true":
        parsed_value: Any = True
    elif val_str.lower() == "false":
        parsed_value = False
    else:
        # The member's type is unknown here, so text that is not JSON is left for the Editor.
        parsed_value = parse_value_safe(val_str, float_fallback=False)

    return component.strip(), prop.strip(), parsed_value


@prefab.command("modify")
@click.argument("path")
@click.option("--target", "-t", help="Target object name/path within prefab (default: root)")
@click.option("--position", "-p", callback=refuse_blank, help="New local position as 'x,y,z'")
@click.option("--rotation", "-r", callback=refuse_blank, help="New local rotation as 'x,y,z'")
@click.option("--scale", "-s", callback=refuse_blank, help="New local scale as 'x,y,z'")
@click.option("--name", "-n", help="New name for target")
@click.option("--tag", help="New tag")
@click.option("--layer", help="New layer")
@click.option("--active/--inactive", default=None, help="Set active state")
@click.option("--parent", help="New parent object name/path")
@click.option("--add-component", multiple=True, help="Component type to add (repeatable)")
@click.option("--remove-component", multiple=True, help="Component type to remove (repeatable)")
@click.option(
    "--set-property",
    multiple=True,
    help="Property as 'Component::property.path=value'; legacy 'Component.prop=value' also accepted (repeatable). "
    "A JSON value is typed (5, true, null); other text is sent as text (007). "
    "Quote JSON-looking text as a JSON string: 'Label::m_text=\"1.10\"'.",
)
@click.option(
    "--set-text-property",
    multiple=True,
    help="Same form as --set-property; the value is sent as text, unchanged (repeatable).",
)
@click.option("--delete-child", multiple=True, help="Child name/path to remove (repeatable)")
@click.option("--create-child", help="JSON object for child creation Accepts @file or -/@- stdin.")
@click.option("--preview-only", is_flag=True, help="Inspect serialized changes without saving.")
@click.option(
    "--preview-scope",
    type=click.Choice(["prefab", "components"]),
    help="Requires --preview-only. components covers only the components receiving property edits.",
)
@handle_unity_errors
def modify(
    path: str,
    target: Optional[str],
    position: Optional[str],
    rotation: Optional[str],
    scale: Optional[str],
    name: Optional[str],
    tag: Optional[str],
    layer: Optional[str],
    active: Optional[bool],
    parent: Optional[str],
    add_component: tuple,
    remove_component: tuple,
    set_property: tuple,
    set_text_property: tuple,
    delete_child: tuple,
    create_child: Optional[str],
    preview_only: bool = False,
    preview_scope: str | None = None,
):
    """Modify a prefab's contents (headless, no UI).

    \b
    Examples:
        unity-mcp prefab modify "Assets/Prefabs/Player.prefab" --delete-child Child1
        unity-mcp prefab modify "Assets/Prefabs/Player.prefab" --delete-child "Turret/Barrel" --delete-child Bullet
        unity-mcp prefab modify "Assets/Prefabs/Player.prefab" --target Weapon --position "0,1,2"
        unity-mcp prefab modify "Assets/Prefabs/Player.prefab" --set-property "Rigidbody.mass=5"
        unity-mcp prefab modify "Assets/Prefabs/Player.prefab" --set-property "RectTransform::m_AnchoredPosition.x=42"
        unity-mcp prefab modify "Assets/Prefabs/Player.prefab" --set-text-property "Label::m_text=1.10"
        unity-mcp prefab modify "Assets/Prefabs/Player.prefab" --create-child '{"name":"Spawn","primitive_type":"Sphere"}'
    """
    create_child = admit_json_inputs(create_child=create_child)["create_child"]
    if preview_scope is not None and not preview_only:
        raise click.BadParameter("--preview-scope requires --preview-only")
    if preview_scope == "components" and (
        not (set_property or set_text_property)
        or any(
            value is not None
            for value in (position, rotation, scale, name, tag, layer, active, parent, create_child)
        )
        or add_component
        or remove_component
        or delete_child
    ):
        raise click.BadParameter(
            "--preview-scope components accepts only --set-property and --set-text-property "
            "edits and an optional --target"
        )

    config = get_config()

    params: dict[str, Any] = {
        "action": "modify_contents",
        "prefabPath": path,
    }
    if preview_only:
        params["previewOnly"] = True
    if preview_scope is not None:
        params["previewScope"] = preview_scope

    if target is not None:
        if not target.strip():
            raise click.BadParameter("Cannot be blank.", param_hint="--target")
        params["target"] = target
    if position is not None:
        params["position"] = _parse_vector3(position)
    if rotation is not None:
        params["rotation"] = _parse_vector3(rotation)
    if scale is not None:
        params["scale"] = _parse_vector3(scale)
    if name:
        params["name"] = name
    if tag is not None:
        params["tag"] = tag
    if layer:
        params["layer"] = layer
    if active is not None:
        params["setActive"] = active
    if parent is not None:
        params["parent"] = parent
    if add_component:
        params["componentsToAdd"] = list(add_component)
    if remove_component:
        params["componentsToRemove"] = list(remove_component)
    if set_property or set_text_property:
        component_properties: dict[str, dict[str, Any]] = {}
        for text, properties in ((False, set_property), (True, set_text_property)):
            for prop in properties:
                comp, name_p, val = _parse_property(prop, text)
                members = component_properties.setdefault(comp, {})
                option = "--set-text-property" if text else "--set-property"
                reject_repeated_key(name_p, members, option)
                members[name_p] = val
        params["componentProperties"] = component_properties
    if delete_child:
        params["deleteChild"] = list(delete_child)
    if create_child is not None:
        try:
            parsed = json.loads(create_child, object_pairs_hook=unique_input_fields)
        except (ValueError, RecursionError) as e:
            raise click.BadParameter(f"Invalid JSON for --create-child: {e}") from e
        if not isinstance(parsed, dict):
            raise click.BadParameter(
                f"--create-child must be a JSON object, got {type(parsed).__name__}"
            )
        params["createChild"] = parsed

    result = run_command("manage_prefabs", params, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        data = result.get("data")
        if preview_only:
            print_success(f"Previewed prefab: {path}")
        elif isinstance(data, dict) and data.get("modified") is False:
            print_success(f"Prefab already up to date: {path}")
        else:
            print_success(f"Modified prefab: {path}")

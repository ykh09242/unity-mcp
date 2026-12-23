"""GameObject CLI commands."""

import sys
import json
import re
import click
from typing import Optional, Tuple, Any

from cli.utils.config import get_config
from cli.utils.output import format_output, format_search_output, print_error, print_success
from cli.utils.connection import run_command, handle_unity_errors
from cli.utils.constants import SEARCH_METHOD_CHOICE_FULL, SEARCH_METHOD_CHOICE_TAGGED
from cli.utils.confirmation import confirm_destructive_action
from cli.utils.parsers import refuse_blank


@click.group()
def gameobject():
    """GameObject operations - create, find, modify, delete GameObjects."""
    pass


@gameobject.command("find")
@click.argument("search_term")
@click.option(
    "--method", "-m", type=SEARCH_METHOD_CHOICE_FULL, default="by_name", help="Search method."
)
@click.option("--include-inactive", "-i", is_flag=True, help="Include inactive GameObjects.")
@click.option("--limit", "-l", default=50, type=int, help="Maximum results to return.")
@click.option(
    "--scene-scope",
    type=click.Choice(["legacy", "active", "all_loaded", "exact"]),
    default="legacy",
    show_default=True,
    help="Scene selection; scoped modes use opaque continuation cursors.",
)
@click.option(
    "--scene-path", help="Exact loaded Assets/ or Packages/ scene path with --scene-scope exact."
)
@click.option(
    "--include-handle", is_flag=True, help="Project session handles for up to 64 returned IDs."
)
@click.option(
    "--cursor",
    "-c",
    default=None,
    help="Legacy numeric offset or scoped opaque 32-hex continuation token.",
)
@handle_unity_errors
def find(
    search_term: str,
    method: str,
    include_inactive: bool,
    limit: int,
    cursor: str | None,
    scene_scope: str,
    scene_path: str | None,
    include_handle: bool,
):
    """Find GameObjects by search criteria.

    \b
    Examples:
        unity-mcp gameobject find "Player"
        unity-mcp gameobject find "Enemy" --method by_tag
        unity-mcp gameobject find --method by_id -- "-81840"
        unity-mcp gameobject find "Rigidbody" --method by_component
        unity-mcp gameobject find "/Canvas/Panel" --method by_path
        unity-mcp gameobject find "Door" --scene-scope exact --scene-path Assets/Levels/East.unity --include-handle
    """
    params: dict[str, Any] = {
        "searchMethod": method,
        "searchTerm": search_term,
        "includeInactive": include_inactive,
        "pageSize": limit,
    }
    if scene_scope == "exact":
        from services.tools.find_gameobjects import validate_exact_scene_path

        try:
            validate_exact_scene_path(scene_path)
        except ValueError as exc:
            raise click.BadParameter(str(exc), param_hint="--scene-path") from exc
        params["scene_path"] = scene_path
    elif scene_path is not None:
        raise click.BadParameter("requires --scene-scope exact", param_hint="--scene-path")
    if include_handle:
        if not 1 <= limit <= 64:
            raise click.BadParameter(
                "must be between 1 and 64 with --include-handle", param_hint="--limit"
            )
        params["projection"] = ["handle"]
    if scene_scope == "legacy":
        params["cursor"] = click.INT.convert(cursor if cursor is not None else "0", None, None)
    else:
        if not 1 <= limit <= 500:
            raise click.BadParameter(
                "must be between 1 and 500 for scoped searches", param_hint="--limit"
            )
        params["scene_scope"] = scene_scope
        if cursor is not None:
            if re.fullmatch(r"[0-9a-fA-F]{32}", cursor) is None:
                raise click.BadParameter(
                    "must be an opaque 32-hex token for scoped searches", param_hint="--cursor"
                )
            params["cursor"] = cursor
    config = get_config()
    result = run_command("find_gameobjects", params, config)
    click.echo(
        format_search_output(
            result, config.format, continuation="nextCursor", show_handles=include_handle
        )
    )


@gameobject.command("create")
@click.argument("name")
@click.option(
    "--primitive",
    "-p",
    type=click.Choice(["Cube", "Sphere", "Cylinder", "Plane", "Capsule", "Quad"]),
    help="Create a primitive type.",
)
@click.option("--position", "-pos", nargs=3, type=float, default=None, help="Position as X Y Z.")
@click.option(
    "--rotation",
    "-rot",
    nargs=3,
    type=float,
    default=None,
    help="Rotation as X Y Z (euler angles).",
)
@click.option("--scale", "-s", nargs=3, type=float, default=None, help="Scale as X Y Z.")
@click.option("--parent", default=None, help="Parent GameObject name or path.")
@click.option(
    "--space",
    type=click.Choice(["local", "world"]),
    default=None,
    help="Position/rotation space (local default); scale is local only.",
)
@click.option(
    "--world-position-stays/--no-world-position-stays",
    default=None,
    help="Preserve world transform while parenting (true default).",
)
@click.option(
    "--sibling-index",
    type=click.IntRange(min=0),
    default=None,
    help="Final zero-based sibling index.",
)
@click.option("--tag", "-t", default=None, help="Tag to assign.")
@click.option("--layer", default=None, help="Layer to assign.")
@click.option(
    "--components",
    default=None,
    callback=refuse_blank,
    help="Comma-separated list of components to add.",
)
@click.option("--save-prefab", is_flag=True, help="Save as prefab after creation.")
@click.option(
    "--prefab-path", default=None, help="Path for prefab (e.g., Assets/Prefabs/MyPrefab.prefab)."
)
@handle_unity_errors
def create(
    name: str,
    primitive: Optional[str],
    position: Optional[Tuple[float, float, float]],
    rotation: Optional[Tuple[float, float, float]],
    scale: Optional[Tuple[float, float, float]],
    parent: Optional[str],
    tag: Optional[str],
    layer: Optional[str],
    components: Optional[str],
    save_prefab: bool,
    prefab_path: Optional[str],
    space: Optional[str],
    world_position_stays: Optional[bool],
    sibling_index: Optional[int],
):
    """Create a new GameObject.

    \b
    Examples:
        unity-mcp gameobject create "MyCube" --primitive Cube
        unity-mcp gameobject create "Player" --position 0 1 0
        unity-mcp gameobject create "Enemy" --primitive Sphere --tag Enemy
        unity-mcp gameobject create "Child" --parent "ParentObject"
        unity-mcp gameobject create "Item" --components "Rigidbody,BoxCollider"
    """
    config = get_config()

    params: dict[str, Any] = {
        "action": "create",
        "name": name,
    }

    if primitive:
        params["primitiveType"] = primitive
    if position:
        params["position"] = list(position)
    if rotation:
        params["rotation"] = list(rotation)
    if scale:
        params["scale"] = list(scale)
    if parent:
        params["parent"] = parent
    if tag:
        params["tag"] = tag
    if layer:
        params["layer"] = layer
    if save_prefab:
        params["saveAsPrefab"] = True
    if prefab_path:
        params["prefabPath"] = prefab_path
    if components is not None:
        params["componentsToAdd"] = [c.strip() for c in components.split(",")]

    _explicit_transform_options(params, space, world_position_stays, sibling_index, scale)

    result = run_command("manage_gameobject", params, config)
    click.echo(format_output(result, config.format))
    if (result.get("success") or result.get("result")) and config.format != "json":
        print_success(f"Created GameObject '{name}'")


@gameobject.command("modify")
@click.argument("target")
@click.option("--name", "-n", default=None, help="New name for the GameObject.")
@click.option(
    "--position", "-pos", nargs=3, type=float, default=None, help="New position as X Y Z."
)
@click.option(
    "--rotation",
    "-rot",
    nargs=3,
    type=float,
    default=None,
    help="New rotation as X Y Z (euler angles).",
)
@click.option("--scale", "-s", nargs=3, type=float, default=None, help="New scale as X Y Z.")
@click.option("--parent", default=None, help="New parent GameObject.")
@click.option(
    "--space",
    type=click.Choice(["local", "world"]),
    default=None,
    help="Position/rotation space (local default); scale is local only.",
)
@click.option(
    "--world-position-stays/--no-world-position-stays",
    default=None,
    help="Preserve world transform while parenting (true default).",
)
@click.option(
    "--sibling-index",
    type=click.IntRange(min=0),
    default=None,
    help="Final zero-based sibling index.",
)
@click.option("--detach", is_flag=True, help="Remove the parent explicitly.")
@click.option("--tag", "-t", default=None, help="New tag.")
@click.option("--layer", default=None, help="New layer.")
@click.option("--active/--inactive", default=None, help="Set active state.")
@click.option(
    "--static/--no-static", default=None, help="Set static flag (all StaticEditorFlags on/off)."
)
@click.option(
    "--add-components",
    default=None,
    callback=refuse_blank,
    help="Comma-separated list of components to add.",
)
@click.option(
    "--remove-components",
    default=None,
    callback=refuse_blank,
    help="Comma-separated list of components to remove.",
)
@click.option(
    "--search-method",
    type=SEARCH_METHOD_CHOICE_TAGGED,
    default=None,
    help="How to find the target GameObject.",
)
@handle_unity_errors
def modify(
    target: str,
    name: Optional[str],
    position: Optional[Tuple[float, float, float]],
    rotation: Optional[Tuple[float, float, float]],
    scale: Optional[Tuple[float, float, float]],
    parent: Optional[str],
    tag: Optional[str],
    layer: Optional[str],
    active: Optional[bool],
    static: Optional[bool],
    add_components: Optional[str],
    remove_components: Optional[str],
    search_method: Optional[str],
    space: Optional[str],
    world_position_stays: Optional[bool],
    sibling_index: Optional[int],
    detach: bool,
):
    """Modify an existing GameObject.

    TARGET can be a name, path, instance ID, or tag depending on --search-method.

    \b
    Examples:
        unity-mcp gameobject modify "Player" --position 0 5 0
        unity-mcp gameobject modify "Enemy" --name "Boss" --tag "Boss"
        unity-mcp gameobject modify --search-method by_id --active -- -81840
        unity-mcp gameobject modify "/Canvas/Panel" --search-method by_path --inactive
        unity-mcp gameobject modify "Cube" --add-components "Rigidbody,BoxCollider"
        unity-mcp gameobject modify "Ground" --static
    """
    config = get_config()

    params: dict[str, Any] = {
        "action": "modify",
        "target": target,
    }

    if name:
        params["name"] = name
    if position:
        params["position"] = list(position)
    if rotation:
        params["rotation"] = list(rotation)
    if scale:
        params["scale"] = list(scale)
    if parent is not None:
        params["parent"] = parent
    if tag is not None:
        params["tag"] = tag
    if layer:
        params["layer"] = layer
    if active is not None:
        params["setActive"] = active
    if static is not None:
        params["isStatic"] = static
    if add_components is not None:
        params["componentsToAdd"] = [c.strip() for c in add_components.split(",")]
    if remove_components is not None:
        params["componentsToRemove"] = [c.strip() for c in remove_components.split(",")]
    if search_method:
        params["searchMethod"] = search_method

    _explicit_transform_options(params, space, world_position_stays, sibling_index, scale)
    if detach:
        if parent:
            raise click.UsageError("--detach conflicts with --parent.")
        params["detach"] = True

    result = run_command("manage_gameobject", params, config)
    click.echo(format_output(result, config.format))


def _explicit_transform_options(params, space, world_position_stays, sibling_index, scale):
    """Add only explicitly supplied transform policy while preserving legacy wire defaults."""
    if space == "world" and scale is not None:
        raise click.UsageError("World scale is unsupported; --scale is local only.")
    for key, value in (
        ("space", space),
        ("world_position_stays", world_position_stays),
        ("sibling_index", sibling_index),
    ):
        if value is not None:
            params[key] = value


@gameobject.command("placement")
@click.argument("targets", nargs=-1, required=True)
@click.option(
    "--mode", "placement_mode", type=click.Choice(["align", "distribute"]), default="align"
)
@click.option("--axis", type=click.Choice(["x", "y", "z"]), default="x")
@click.option("--space", type=click.Choice(["local", "world"]), default="local")
@click.option(
    "--apply-token", default=None, help="Apply an unchanged preview using its single-use token."
)
@handle_unity_errors
def placement(
    targets: tuple[str, ...], placement_mode: str, axis: str, space: str, apply_token: str | None
):
    """Preview ordered positions; first selector anchors align, first/last bound distribute.

    Supply the same options and ordered targets with --apply-token to apply the preview.
    Local placement requires a common parent. Use -- before negative instance IDs.
    """
    if not 2 <= len(targets) <= 128 or len(set(targets)) != len(targets):
        raise click.UsageError("Provide 2–128 unique ordered targets.")
    params = {
        "action": "placement",
        "targets": list(targets),
        "placement_mode": placement_mode,
        "axis": axis,
        "space": space,
        "preview": apply_token is None,
    }
    if apply_token is not None:
        params["preview_token"] = apply_token
    config = get_config()
    result = run_command("manage_gameobject", params, config)
    click.echo(format_output(result, config.format))


@gameobject.command("delete")
@click.argument("target")
@click.option(
    "--search-method",
    type=SEARCH_METHOD_CHOICE_TAGGED,
    default=None,
    help="How to find the target GameObject.",
)
@click.option("--force", "-f", is_flag=True, help="Skip confirmation prompt.")
@handle_unity_errors
def delete(target: str, search_method: Optional[str], force: bool):
    """Delete all matching GameObjects, including inactive matches.

    Names, paths, tags and layers select all matches in the current editing scope.
    Use --search-method by_id to delete only the exact instance ID.

    \b
    Examples:
        unity-mcp gameobject delete "OldObject"
        unity-mcp gameobject delete --search-method by_id -- -81840
        unity-mcp gameobject delete "TempObjects" --search-method by_tag --force
    """
    config = get_config()

    exact_id = search_method == "by_id"
    if search_method is None:
        try:
            instance_id = int(target)
        except ValueError:
            exact_id = False
        else:
            exact_id = (
                re.fullmatch(r"[+-]?[0-9]+", target.strip()) is not None
                and -(2**31) <= instance_id < 2**31
            )
    scope = (
        "GameObject with exact instance ID"
        if exact_id
        else (
            "all matching GameObjects (including inactive matches in the current editing scope) for"
        )
    )
    confirm_destructive_action("Delete", scope, target, force)

    params = {
        "action": "delete",
        "target": target,
    }

    if search_method:
        params["searchMethod"] = search_method

    result = run_command("manage_gameobject", params, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        if exact_id:
            print_success(f"Deleted GameObject with exact instance ID '{target}'")
        else:
            print_success(
                f"Deleted all matching GameObjects for '{target}' (including inactive matches)"
            )


@gameobject.command("duplicate")
@click.argument("target")
@click.option(
    "--name", "-n", default=None, help="Name for the duplicate (default: OriginalName_Copy)."
)
@click.option(
    "--offset", nargs=3, type=float, default=None, help="Position offset from original as X Y Z."
)
@click.option(
    "--search-method",
    type=SEARCH_METHOD_CHOICE_TAGGED,
    default=None,
    help="How to find the target GameObject.",
)
@handle_unity_errors
def duplicate(
    target: str,
    name: Optional[str],
    offset: Optional[Tuple[float, float, float]],
    search_method: Optional[str],
):
    """Duplicate a GameObject.

    \b
    Examples:
        unity-mcp gameobject duplicate "Player"
        unity-mcp gameobject duplicate "Enemy" --name "Enemy2" --offset 5 0 0
        unity-mcp gameobject duplicate --search-method by_id -- -81840
    """
    config = get_config()

    params: dict[str, Any] = {
        "action": "duplicate",
        "target": target,
    }

    if name:
        params["new_name"] = name
    if offset:
        params["offset"] = list(offset)
    if search_method:
        params["searchMethod"] = search_method

    result = run_command("manage_gameobject", params, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success(f"Duplicated GameObject '{target}'")


@gameobject.command("move")
@click.argument("target")
@click.option("--reference", "-r", required=True, help="Reference object for relative movement.")
@click.option(
    "--direction",
    "-d",
    type=click.Choice(
        ["left", "right", "up", "down", "forward", "back", "front", "backward", "behind"]
    ),
    required=True,
    help="Direction to move.",
)
@click.option("--distance", type=float, default=1.0, help="Distance to move (default: 1.0).")
@click.option(
    "--local", is_flag=True, help="Use reference object's local space instead of world space."
)
@click.option(
    "--search-method",
    type=SEARCH_METHOD_CHOICE_TAGGED,
    default=None,
    help="How to find the target GameObject.",
)
@handle_unity_errors
def move(
    target: str,
    reference: str,
    direction: str,
    distance: float,
    local: bool,
    search_method: Optional[str],
):
    """Move a GameObject relative to another object.

    \b
    Examples:
        unity-mcp gameobject move "Chair" --reference "Table" --direction right --distance 2
        unity-mcp gameobject move "Light" --reference "Player" --direction up --distance 3
        unity-mcp gameobject move "NPC" --reference "Player" --direction forward --local
    """
    config = get_config()

    params: dict[str, Any] = {
        "action": "move_relative",
        "target": target,
        "reference_object": reference,
        "direction": direction,
        "distance": distance,
        "world_space": not local,
    }

    if search_method:
        params["searchMethod"] = search_method

    result = run_command("manage_gameobject", params, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success(f"Moved '{target}' {direction} of '{reference}' by {distance} units")

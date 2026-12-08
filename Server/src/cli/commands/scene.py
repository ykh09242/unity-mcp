"""Scene CLI commands."""

import re

import click
from typing import Optional, Any

from cli.utils.config import get_config
from cli.utils.followup import followup_command
from cli.utils.output import format_output, print_success, print_warning
from cli.utils.input_errors import CLIInputError
from cli.utils.connection import run_command, handle_unity_errors


@click.group()
def scene():
    """Scene operations - hierarchy, load, save, create, multi-scene, validation."""
    pass


@scene.command("hierarchy")
@click.option(
    "--parent",
    default=None,
    help="Parent GameObject to list children of (name, path, or instance ID).",
)
@click.option("--max-depth", "-d", default=None, type=int, help="Only one level is supported (1).")
@click.option(
    "--include-transform", "-t", is_flag=True, help="Include transform data for each node."
)
@click.option("--limit", "-l", default=50, type=int, help="Maximum nodes to return.")
@click.option("--cursor", "-c", default=0, type=int, help="Use next_cursor for the same parent.")
@handle_unity_errors
def hierarchy(
    parent: Optional[str],
    max_depth: Optional[int],
    include_transform: bool,
    limit: int,
    cursor: int,
):
    """List one page of roots, or the direct children of --parent.

    Use a returned instance ID as --parent to descend one level. For more
    siblings, pass next_cursor to --cursor with the same parent.

    \b
    Examples:
        unity-mcp scene hierarchy
        unity-mcp scene hierarchy --parent 1234 --limit 20
        unity-mcp scene hierarchy --parent "Canvas" --include-transform
        unity-mcp --format json scene hierarchy
    """
    if max_depth not in (None, 1):
        raise click.BadParameter(
            "Only one level is supported. Use --parent to descend and --cursor with "
            "next_cursor to list more siblings.",
            param_hint="--max-depth",
        )
    config = get_config()

    params: dict[str, Any] = {
        "action": "get_hierarchy",
        "pageSize": limit,
        "cursor": cursor,
    }

    if parent:
        params["parent"] = parent
    if max_depth is not None:
        params["maxDepth"] = max_depth
    if include_transform:
        params["includeTransform"] = True

    result = run_command("manage_scene", params, config)
    click.echo(format_output(result, config.format, detailed_lists=include_transform))
    data = result.get("data", result)
    # A page with next_cursor already prints every row in its table.
    if (
        config.format == "table"
        and result.get("success")
        and isinstance(data, dict)
        and data.get("next_cursor") is None
    ):
        for row in data.get("items", []):
            if isinstance(row, dict):
                click.echo(f"{row.get('instanceID', '(unavailable)')}  {row.get('name', '')}")


@scene.command("active")
@handle_unity_errors
def active():
    """Get information about the active scene."""
    config = get_config()
    result = run_command("manage_scene", {"action": "get_active"}, config)
    click.echo(format_output(result, config.format))


@scene.command("load")
@click.argument("scene")
@click.option("--by-index", "-i", is_flag=True, help="Load by build index instead of path/name.")
@handle_unity_errors
def load(scene: str, by_index: bool):
    """Load a scene.

    \b
    Examples:
        unity-mcp scene load "Assets/Scenes/Main.unity"
        unity-mcp scene load "MainScene"
        unity-mcp scene load 0 --by-index
    """
    config = get_config()

    params: dict[str, Any] = {"action": "load"}

    if by_index:
        try:
            params["buildIndex"] = int(scene)
        except ValueError:
            raise CLIInputError("invalid_scene_index", f"Invalid build index: {scene}") from None
    else:
        if scene.endswith(".unity"):
            params["path"] = scene
        else:
            params["name"] = scene

    result = run_command("manage_scene", params, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success(f"Loaded scene: {scene}")


@scene.command("save")
@click.option("--path", default=None, help="Path to save the scene to (Save As).")
@click.option(
    "--allow-overwrite", is_flag=True, help="Allow Save As to replace another existing scene."
)
@handle_unity_errors
def save(path: Optional[str], allow_overwrite: bool):
    """Save the current scene.

    \b
    Examples:
        unity-mcp scene save
        unity-mcp scene save --path "Assets/Scenes/NewScene.unity"
        unity-mcp scene save --path "Assets/Scenes/Existing.unity" --allow-overwrite
    """
    config = get_config()

    params: dict[str, Any] = {"action": "save"}
    if path:
        params["path"] = path
    if allow_overwrite:
        params["allow_overwrite"] = True

    result = run_command("manage_scene", params, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success("Scene saved")


@scene.command("create")
@click.argument("name")
@click.option("--path", default=None, help="Path to create the scene at.")
@click.option(
    "--template",
    "-t",
    default=None,
    type=click.Choice(["empty", "default", "3d_basic", "2d_basic"]),
    help="Scene template (omit for empty scene).",
)
@handle_unity_errors
def create(name: str, path: Optional[str], template: Optional[str]):
    """Create a new scene, optionally from a template.

    \b
    Templates:
        empty     - Empty scene, no default objects
        default   - Camera + Directional Light (Unity default)
        3d_basic  - Default + ground plane
        2d_basic  - Default + orthographic camera

    \b
    Examples:
        unity-mcp scene create "NewLevel"
        unity-mcp scene create "Level1" --template 3d_basic
        unity-mcp scene create "Level1" --template 2d_basic --path "Assets/Scenes"
    """
    config = get_config()

    params: dict[str, Any] = {
        "action": "create",
        "name": name,
    }
    if path:
        params["path"] = path
    if template:
        params["template"] = template

    result = run_command("manage_scene", params, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        label = f" from template '{template}'" if template else ""
        print_success(f"Created scene{label}: {name}")


@scene.command("build-settings")
@handle_unity_errors
def build_settings():
    """Get scenes in build settings."""
    config = get_config()
    result = run_command("manage_scene", {"action": "get_build_settings"}, config)
    click.echo(format_output(result, config.format))


# ── Multi-scene editing ──────────────────────────────────────────────


@scene.command("loaded")
@handle_unity_errors
def loaded():
    """List all currently loaded scenes.

    \b
    Examples:
        unity-mcp scene loaded
    """
    config = get_config()
    result = run_command("manage_scene", {"action": "get_loaded_scenes"}, config)
    click.echo(format_output(result, config.format))


@scene.command("open-additive")
@click.argument("scene_path")
@handle_unity_errors
def open_additive(scene_path: str):
    """Open a scene additively (keeps current scene loaded).

    \b
    Examples:
        unity-mcp scene open-additive "Assets/Scenes/Level2.unity"
    """
    config = get_config()
    result = run_command(
        "manage_scene",
        {
            "action": "load",
            "path": scene_path,
            "additive": True,
        },
        config,
    )
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success(f"Opened additively: {scene_path}")


def _loaded_scene_selector(scene_name: str | None, scene_path: str | None) -> tuple[str, str]:
    if (scene_name is None) != (scene_path is None):
        if scene_path is not None and scene_path.strip():
            return "scenePath", scene_path
        if scene_name is not None and scene_name.strip():
            return "sceneName", scene_name
    raise click.UsageError("Provide either SCENE_NAME or --scene-path with a non-empty value.")


_scene_path_option = click.option(
    "--scene-path", help="Select a loaded scene by its exact asset path."
)


@scene.command("close")
@click.argument("scene_name", required=False)
@_scene_path_option
@click.option("--remove", is_flag=True, help="Fully remove scene instead of just unloading.")
@handle_unity_errors
def close(scene_name: str | None, scene_path: str | None, remove: bool):
    """Close/unload a loaded scene.

    \b
    Examples:
        unity-mcp scene close "Level2"
        unity-mcp scene close --scene-path "Assets/Scenes/Level2.unity" --remove
    """
    key, selection = _loaded_scene_selector(scene_name, scene_path)
    config = get_config()
    params: dict[str, Any] = {
        "action": "close_scene",
        key: selection,
    }
    if remove:
        params["removeScene"] = True
    result = run_command("manage_scene", params, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success(f"Closed scene: {selection}")


@scene.command("set-active")
@click.argument("scene_name", required=False)
@_scene_path_option
@handle_unity_errors
def set_active(scene_name: str | None, scene_path: str | None):
    """Set a loaded scene as the active scene.

    \b
    Examples:
        unity-mcp scene set-active "Level2"
        unity-mcp scene set-active --scene-path "Assets/Scenes/Level2.unity"
    """
    key, selection = _loaded_scene_selector(scene_name, scene_path)
    config = get_config()
    result = run_command(
        "manage_scene",
        {
            "action": "set_active_scene",
            key: selection,
        },
        config,
    )
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success(f"Set active: {selection}")


@scene.command("move-to")
@click.argument("target")
@click.argument("scene_name", required=False)
@_scene_path_option
@click.option("--by-id", is_flag=True, help="Treat target as a signed 32-bit instance ID.")
@handle_unity_errors
def move_to(target: str, scene_name: str | None, scene_path: str | None, by_id: bool):
    """Move a root GameObject to another loaded scene.

    \b
    Examples:
        unity-mcp scene move-to "Player" "Level2"
        unity-mcp scene move-to "Player" --scene-path "Assets/Scenes/Level2.unity"
        unity-mcp scene move-to --by-id -- -123 "Level2"
    """
    key, selection = _loaded_scene_selector(scene_name, scene_path)
    config = get_config()
    resolved_target: str | int = target
    if by_id:
        digits = target.lstrip("+-").lstrip("0")
        valid = re.fullmatch(r"[+-]?[0-9]+", target) is not None and len(digits) <= 10
        value = int(("-" if target.startswith("-") else "") + (digits or "0")) if valid else 0
        if value == 0 or not -(2**31) <= value < 2**31:
            raise CLIInputError(
                "invalid_scene_target_id", "Target ID must be a nonzero signed 32-bit integer."
            )
        resolved_target = value
    result = run_command(
        "manage_scene",
        {
            "action": "move_to_scene",
            "target": resolved_target,
            key: selection,
        },
        config,
    )
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success(f"Moved '{target}' to scene '{selection}'")


# ── Scene validation ─────────────────────────────────────────────────


@scene.command("validate")
@click.option("--repair", is_flag=True, help="Remove missing scripts. This cannot be undone.")
@click.option("--continuation", help="Resume a partial scan with its returned token.")
@handle_unity_errors
def validate(repair: bool, continuation: Optional[str]):
    """Validate the active scene for issues (missing scripts, broken prefabs).

    \b
    Examples:
        unity-mcp scene validate
        unity-mcp scene validate --repair
    """
    config = get_config()
    params: dict[str, Any] = {"action": "validate"}
    if continuation is not None:
        if repair or not re.fullmatch(r"[0-9a-fA-F]{32}", continuation):
            raise click.BadParameter(
                "Use a returned scan token without --repair.", param_hint="--continuation"
            )
        params["continuation"] = continuation
    if repair:
        params["autoRepair"] = True
    result = run_command("manage_scene", params, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        data = result.get("data")
        if not isinstance(data, dict):
            return
        if data.get("scanComplete") is not True:
            token = data.get("continuation")
            if data.get("scanComplete") is False:
                print_warning("Scene validation is incomplete.")
                if isinstance(token, str) and re.fullmatch(r"[0-9a-fA-F]{32}", token):
                    click.echo(
                        followup_command(config, ["scene", "validate", "--continuation", token])
                    )
            return
        total = data.get("totalIssues")
        repaired = data.get("repaired")
        # The optional summary needs the native integer counts; keep other payloads as printed.
        if type(total) is not int or type(repaired) is not int:
            return
        if total == 0:
            print_success("Scene is clean")
        elif repaired > 0:
            print_success(f"Found {total} issue(s), repaired {repaired}")
        else:
            print_warning(f"Found {total} issue(s), none repaired")

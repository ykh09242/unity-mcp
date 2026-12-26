import math
import struct

import click
from cli.utils.connection import handle_unity_errors, run_command, get_config
from cli.utils.key_values import reject_repeated_key
from cli.utils.output import format_output
from cli.utils.parsers import load_finite_json, NonFiniteJsonError, refuse_blank
from services.physics_graphics_inputs import alias_write_error


@click.group("graphics")
def graphics():
    """Manage rendering graphics: volumes, effects, and pipeline settings."""
    pass


def _coerce_cli_value(val: str):
    """Convert a CLI string value to bool/float/int/str."""
    if val.lower() in ("true", "false"):
        return val.lower() == "true"
    try:
        return float(val) if "." in val else int(val)
    except ValueError:
        return val


def _volume_parameter_value(value: str):
    """Accept structured finite JSON and unquoted enum, path and hex strings."""
    try:
        return load_finite_json(value)
    except NonFiniteJsonError:
        raise click.BadParameter("JSON numbers must be finite.", param_hint="--param") from None
    except (ValueError, RecursionError):
        if value.lstrip().startswith(("[", "{", '"')):
            raise click.BadParameter("Malformed JSON value.", param_hint="--param") from None
        return value


def _key_values(option, pairs, convert, *, text_option=None, text_pairs=()):
    values = {}
    for key, value in pairs:
        reject_repeated_key(key, values, option)
        values[key] = convert(value)
    for key, value in text_pairs:
        reject_repeated_key(key, values, text_option)
        values[key] = value
    return values


def _skybox_value(value: str):
    if not value.lstrip().startswith('"'):
        path = value.replace("\\", "/")
        suffix = path.rpartition(".")[2]
        # Let Unity canonicalize project-relative paths and asset root case.
        # A comma in an unquoted texture name is not a vector separator.
        if "/" in path or ("." in path and suffix[:1].isalpha() and suffix.isalnum()):
            return path
        if "," in value and not value.lstrip().startswith(("[", "{")):
            value = "[" + value + "]"
    try:
        result = load_finite_json(value)
    except (ValueError, RecursionError) as exc:
        raise click.BadParameter(
            "Expected a finite number or a JSON or CSV vector.", param_hint="--prop"
        ) from exc
    if isinstance(result, list):
        if not 2 <= len(result) <= 4 or not all(type(v) in (int, float) for v in result):
            raise click.BadParameter("Expected two to four vector components.", param_hint="--prop")
    elif result is not None and type(result) not in (int, float, str):
        raise click.BadParameter("Expected a number, vector or texture path.", param_hint="--prop")
    return result


def _parse_color_csv(value: str, parameter: str) -> list[float]:
    """Parse RGB/RGBA with the receiver's minimum size and consumed float range."""
    try:
        components = [float(component) for component in value.split(",")]
    except ValueError as exc:
        raise click.BadParameter(
            "Expected comma-separated color numbers.", param_hint=f"--{parameter}"
        ) from exc
    if len(components) < 3:
        raise click.BadParameter(
            "Expected at least three color components.", param_hint=f"--{parameter}"
        )
    if not all(math.isfinite(component) for component in components):
        raise click.BadParameter("Color components must be finite.", param_hint=f"--{parameter}")
    try:
        for component in components[:4]:
            if not math.isfinite(struct.unpack("f", struct.pack("f", component))[0]):
                raise OverflowError
    except OverflowError as exc:
        raise click.BadParameter(
            "Color components exceed the Unity float range.", param_hint=f"--{parameter}"
        ) from exc
    return components


@graphics.command("ping")
@handle_unity_errors
def ping():
    """Check graphics system status."""
    config = get_config()
    params = {"action": "ping"}
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


@graphics.command("volume-create")
@click.option(
    "--name", "-n", default=None, callback=refuse_blank, help="Name for the Volume GameObject."
)
@click.option("--global/--local", "is_global", default=True, help="Global or local Volume.")
@click.option("--weight", "-w", type=float, default=None, help="Volume weight (0-1).")
@click.option("--priority", "-p", type=float, default=None, help="Volume priority.")
@click.option("--profile-path", default=None, help="Existing VolumeProfile asset path to assign.")
@handle_unity_errors
def volume_create(name, is_global, weight, priority, profile_path):
    """Create a Volume GameObject with a profile."""
    config = get_config()
    params = {"action": "volume_create", "is_global": is_global}
    if name is not None:
        params["name"] = name
    if weight is not None:
        params["weight"] = weight
    if priority is not None:
        params["priority"] = priority
    if profile_path:
        params["profile_path"] = profile_path
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


@graphics.command("volume-add-effect")
@click.option("--target", "-t", required=True, help="Volume name or instance ID.")
@click.option("--effect", "-e", required=True, help="Effect type (e.g., Bloom, Vignette).")
@handle_unity_errors
def volume_add_effect(target, effect):
    """Add an effect override to a Volume."""
    config = get_config()
    params = {"action": "volume_add_effect", "target": target, "effect": effect}
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


@graphics.command("volume-set-effect")
@click.option("--target", "-t", required=True, help="Volume name or instance ID.")
@click.option("--effect", "-e", required=True, help="Effect type (e.g., Bloom).")
@click.option(
    "--param",
    "-p",
    multiple=True,
    type=(str, str),
    help="Parameter key-value pair; accepts JSON values or literal enum/path/hex strings.",
)
@handle_unity_errors
def volume_set_effect(target, effect, param):
    """Set parameters on a Volume effect."""
    config = get_config()
    parameters = _key_values("--param", param, _volume_parameter_value)
    params = {
        "action": "volume_set_effect",
        "target": target,
        "effect": effect,
        "parameters": parameters,
    }
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


@graphics.command("volume-remove-effect")
@click.option("--target", "-t", required=True, help="Volume name or instance ID.")
@click.option("--effect", "-e", required=True, help="Effect type to remove.")
@handle_unity_errors
def volume_remove_effect(target, effect):
    """Remove an effect from a Volume."""
    config = get_config()
    params = {"action": "volume_remove_effect", "target": target, "effect": effect}
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


@graphics.command("volume-info")
@click.option("--target", "-t", required=True, help="Volume name or instance ID.")
@handle_unity_errors
def volume_info(target):
    """Get all effects and parameters on a Volume."""
    config = get_config()
    params = {"action": "volume_get_info", "target": target}
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


@graphics.command("volume-set-properties")
@click.option("--target", "-t", required=True, help="Volume name or instance ID.")
@click.option("--weight", "-w", type=float, default=None, help="Volume weight (0-1).")
@click.option("--priority", "-p", type=float, default=None, help="Volume priority.")
@click.option("--global/--local", "is_global", default=None, help="Global or local Volume.")
@handle_unity_errors
def volume_set_properties(target, weight, priority, is_global):
    """Set Volume properties (weight, priority, is_global)."""
    config = get_config()
    params = {"action": "volume_set_properties", "target": target}
    if weight is not None:
        params["weight"] = weight
    if priority is not None:
        params["priority"] = priority
    if is_global is not None:
        params["is_global"] = is_global
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


@graphics.command("volume-list-effects")
@handle_unity_errors
def volume_list_effects():
    """List available VolumeComponent effect types."""
    config = get_config()
    params = {"action": "volume_list_effects"}
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


@graphics.command("volume-create-profile")
@click.option(
    "--path",
    "-p",
    required=True,
    help="Asset path for the VolumeProfile (e.g., Assets/Profiles/MyProfile.asset).",
)
@handle_unity_errors
def volume_create_profile(path):
    """Create a standalone VolumeProfile asset."""
    config = get_config()
    params = {"action": "volume_create_profile", "path": path}
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


@graphics.command("pipeline-info")
@handle_unity_errors
def pipeline_info():
    """Get active render pipeline, quality level, and settings."""
    config = get_config()
    params = {"action": "pipeline_get_info"}
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


@graphics.command("pipeline-diagnostics")
@click.option("--target", default=None, help="Camera name/ID or renderer data asset path/name/ID.")
@click.option(
    "--renderer-index",
    type=click.IntRange(min=-1),
    default=None,
    help="Pipeline renderer index; -1 uses its default.",
)
@handle_unity_errors
def pipeline_diagnostics(target, renderer_index):
    """Observe renderer routing and RenderGraph compatibility without modifying assets (experimental)."""
    config = get_config()
    params = {"action": "pipeline_get_diagnostics"}
    if target is not None:
        params["target"] = target
    if renderer_index is not None:
        params["renderer_index"] = renderer_index
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


@graphics.command("pipeline-set-quality")
@click.option("--level", "-l", required=True, help="Quality level name or index.")
@handle_unity_errors
def pipeline_set_quality(level):
    """Switch quality level."""
    config = get_config()
    params = {"action": "pipeline_set_quality", "level": level}
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


@graphics.command("pipeline-settings")
@handle_unity_errors
def pipeline_settings():
    """Get detailed pipeline settings."""
    config = get_config()
    result = run_command("manage_graphics", {"action": "pipeline_get_settings"}, config)
    click.echo(format_output(result, config.format))


@graphics.command("pipeline-set-settings")
@click.option(
    "--setting",
    "-s",
    multiple=True,
    type=(str, str),
    help="Setting key-value pair (e.g., -s renderScale 0.5 -s supportsHDR true). "
    "The value is read as a boolean or a number when it looks like one.",
)
@click.option(
    "--text-setting",
    multiple=True,
    type=(str, str),
    help="Setting key-value pair whose value is sent as text, unchanged (e.g. 007 or 1.10).",
)
@handle_unity_errors
def pipeline_set_settings(setting, text_setting):
    """Set pipeline asset settings."""
    if not setting and not text_setting:
        raise click.UsageError("Provide --setting or --text-setting.")
    config = get_config()
    settings = _key_values(
        "--setting",
        setting,
        _coerce_cli_value,
        text_option="--text-setting",
        text_pairs=text_setting,
    )
    params = {"action": "pipeline_set_settings", "settings": settings}
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


# --- Bake commands ---


@graphics.command("bake-start")
@click.option("--sync", is_flag=True, help="Synchronous bake (blocks until done).")
@handle_unity_errors
def bake_start(sync):
    """Start lightmap bake."""
    config = get_config()
    params = {"action": "bake_start", "async": not sync}
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


@graphics.command("bake-cancel")
@handle_unity_errors
def bake_cancel():
    """Cancel running bake."""
    config = get_config()
    result = run_command("manage_graphics", {"action": "bake_cancel"}, config)
    click.echo(format_output(result, config.format))


@graphics.command("bake-status")
@handle_unity_errors
def bake_status():
    """Get bake progress/status."""
    config = get_config()
    result = run_command("manage_graphics", {"action": "bake_status"}, config)
    click.echo(format_output(result, config.format))


@graphics.command("bake-clear")
@handle_unity_errors
def bake_clear():
    """Clear all baked lighting data."""
    config = get_config()
    result = run_command("manage_graphics", {"action": "bake_clear"}, config)
    click.echo(format_output(result, config.format))


@graphics.command("bake-settings")
@handle_unity_errors
def bake_settings():
    """Get current lighting/bake settings."""
    config = get_config()
    result = run_command("manage_graphics", {"action": "bake_get_settings"}, config)
    click.echo(format_output(result, config.format))


@graphics.command("bake-reflection-probe")
@click.option(
    "--target", "-t", required=True, help="Name or instance ID of GameObject with ReflectionProbe."
)
@handle_unity_errors
def bake_reflection_probe(target):
    """Bake a specific reflection probe."""
    config = get_config()
    params = {"action": "bake_reflection_probe", "target": target}
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


@graphics.command("bake-set-settings")
@click.option(
    "--setting",
    "-s",
    multiple=True,
    type=(str, str),
    required=True,
    help="Lighting setting key-value pair.",
)
@handle_unity_errors
def bake_set_settings(setting):
    """Set lighting/bake settings."""
    config = get_config()
    settings = _key_values("--setting", setting, _coerce_cli_value)
    if reason := alias_write_error("bake_set_settings", settings):
        raise click.BadParameter(reason, param_hint="--setting")
    params = {"action": "bake_set_settings", "settings": settings}
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


@graphics.command("bake-create-probes")
@click.option("--name", "-n", default=None, callback=refuse_blank, help="Name for the probe group.")
@click.option("--spacing", "-s", type=float, default=None, help="Grid spacing.")
@handle_unity_errors
def bake_create_probes(name, spacing):
    """Create a light probe group with grid layout."""
    config = get_config()
    params = {"action": "bake_create_light_probe_group"}
    if name is not None:
        params["name"] = name
    if spacing is not None:
        params["spacing"] = spacing
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


@graphics.command("bake-create-reflection")
@click.option(
    "--name", "-n", default=None, callback=refuse_blank, help="Name for the reflection probe."
)
@click.option("--resolution", "-r", type=int, default=None, help="Probe resolution.")
@click.option("--mode", "-m", default=None, callback=refuse_blank, help="Baked/Realtime/Custom.")
@handle_unity_errors
def bake_create_reflection(name, resolution, mode):
    """Create a reflection probe."""
    config = get_config()
    params = {"action": "bake_create_reflection_probe"}
    if name is not None:
        params["name"] = name
    if resolution is not None:
        params["resolution"] = resolution
    if mode is not None:
        params["mode"] = mode
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


# --- Stats commands ---


@graphics.command("stats")
@handle_unity_errors
def stats():
    """Get rendering performance stats."""
    config = get_config()
    result = run_command("manage_graphics", {"action": "stats_get"}, config)
    click.echo(format_output(result, config.format))


@graphics.command("stats-memory")
@handle_unity_errors
def stats_memory():
    """Get memory allocation stats."""
    config = get_config()
    result = run_command("manage_graphics", {"action": "stats_get_memory"}, config)
    click.echo(format_output(result, config.format))


@graphics.command("stats-debug-mode")
@click.option(
    "--mode", "-m", required=True, help="Debug mode (Overdraw, Wireframe, Mipmaps, etc.)."
)
@handle_unity_errors
def stats_debug_mode(mode):
    """Set Scene view debug visualization mode."""
    config = get_config()
    params = {"action": "stats_set_scene_debug", "mode": mode}
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


# --- Feature commands ---


@graphics.command("feature-list")
@click.option(
    "--target",
    default=None,
    help="Renderer data asset path/name/ID (exclusive with --renderer-index).",
)
@click.option(
    "--renderer-index",
    type=click.IntRange(min=-1),
    default=None,
    help="Pipeline renderer index; -1 uses its default.",
)
@handle_unity_errors
def feature_list(target, renderer_index):
    """List URP renderer features."""
    config = get_config()
    params = {"action": "feature_list"}
    if target is not None:
        params["target"] = target
    if renderer_index is not None:
        params["renderer_index"] = renderer_index
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


@graphics.command("feature-add")
@click.option(
    "--target",
    default=None,
    help="Renderer data asset path/name/ID (exclusive with --renderer-index).",
)
@click.option(
    "--renderer-index",
    type=click.IntRange(min=-1),
    default=None,
    help="Pipeline renderer index; -1 uses its default.",
)
@click.option(
    "--type",
    "-t",
    "feature_type",
    required=True,
    help="Feature type (e.g., FullScreenPassRendererFeature).",
)
@click.option("--name", "-n", default=None, callback=refuse_blank, help="Display name.")
@handle_unity_errors
def feature_add(feature_type, name, target, renderer_index):
    """Add a renderer feature."""
    config = get_config()
    params = {"action": "feature_add", "type": feature_type}
    if name is not None:
        params["name"] = name
    if target is not None:
        params["target"] = target
    if renderer_index is not None:
        params["renderer_index"] = renderer_index
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


@graphics.command("feature-remove")
@click.option(
    "--target",
    default=None,
    help="Renderer data asset path/name/ID (exclusive with --renderer-index).",
)
@click.option(
    "--renderer-index",
    type=click.IntRange(min=-1),
    default=None,
    help="Pipeline renderer index; -1 uses its default.",
)
@click.option("--index", "-i", type=int, default=None, help="Feature index.")
@click.option("--name", "-n", default=None, callback=refuse_blank, help="Feature name.")
@handle_unity_errors
def feature_remove(index, name, target, renderer_index):
    """Remove a renderer feature."""
    config = get_config()
    params = {"action": "feature_remove"}
    if index is not None:
        params["index"] = index
    if name is not None:
        params["name"] = name
    if target is not None:
        params["target"] = target
    if renderer_index is not None:
        params["renderer_index"] = renderer_index
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


@graphics.command("feature-configure")
@click.option(
    "--target",
    default=None,
    help="Renderer data asset path/name/ID (exclusive with --renderer-index).",
)
@click.option(
    "--renderer-index",
    type=click.IntRange(min=-1),
    default=None,
    help="Pipeline renderer index; -1 uses its default.",
)
@click.option("--index", "-i", type=int, default=None, help="Feature index.")
@click.option("--name", "-n", default=None, callback=refuse_blank, help="Feature name.")
@click.option(
    "--prop",
    "-p",
    multiple=True,
    type=(str, str),
    help="Property key-value pair. The value is read as a boolean or a number when it looks like one.",
)
@click.option(
    "--text-prop",
    multiple=True,
    type=(str, str),
    help="Property key-value pair whose value is sent as text, unchanged (e.g. 007 or 1.10).",
)
@handle_unity_errors
def feature_configure(index, name, prop, text_prop, target, renderer_index):
    """Configure properties on a renderer feature."""
    if not prop and not text_prop:
        raise click.UsageError("Provide --prop or --text-prop.")
    config = get_config()
    properties = _key_values(
        "--prop", prop, _coerce_cli_value, text_option="--text-prop", text_pairs=text_prop
    )
    params = {"action": "feature_configure", "properties": properties}
    if index is not None:
        params["index"] = index
    if name is not None:
        params["name"] = name
    if target is not None:
        params["target"] = target
    if renderer_index is not None:
        params["renderer_index"] = renderer_index
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


@graphics.command("feature-reorder")
@click.option(
    "--target",
    default=None,
    help="Renderer data asset path/name/ID (exclusive with --renderer-index).",
)
@click.option(
    "--renderer-index",
    type=click.IntRange(min=-1),
    default=None,
    help="Pipeline renderer index; -1 uses its default.",
)
@click.option(
    "--order", "-o", required=True, help="Comma-separated list of indices (e.g., '2,0,1')."
)
@handle_unity_errors
def feature_reorder(order, target, renderer_index):
    """Reorder renderer features."""
    config = get_config()
    try:
        order_list = [int(x.strip()) for x in order.split(",")]
    except ValueError as exc:
        raise click.BadParameter(
            "Expected comma-separated integer indices.", param_hint="--order"
        ) from exc
    if sorted(order_list) != list(range(len(order_list))):
        raise click.BadParameter(
            "Order must contain each index exactly once from 0 to N-1.", param_hint="--order"
        )
    params = {"action": "feature_reorder", "order": order_list}
    if target is not None:
        params["target"] = target
    if renderer_index is not None:
        params["renderer_index"] = renderer_index
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


@graphics.command("feature-toggle")
@click.option(
    "--target",
    default=None,
    help="Renderer data asset path/name/ID (exclusive with --renderer-index).",
)
@click.option(
    "--renderer-index",
    type=click.IntRange(min=-1),
    default=None,
    help="Pipeline renderer index; -1 uses its default.",
)
@click.option("--index", "-i", type=int, default=None, help="Feature index.")
@click.option("--name", "-n", default=None, callback=refuse_blank, help="Feature name.")
@click.option("--active/--inactive", default=True, help="Enable or disable.")
@handle_unity_errors
def feature_toggle(index, name, active, target, renderer_index):
    """Enable/disable a renderer feature."""
    config = get_config()
    params = {"action": "feature_toggle", "active": active}
    if index is not None:
        params["index"] = index
    if name is not None:
        params["name"] = name
    if target is not None:
        params["target"] = target
    if renderer_index is not None:
        params["renderer_index"] = renderer_index
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


# --- Skybox / Environment commands ---


@graphics.command("skybox-info")
@handle_unity_errors
def skybox_info():
    """Get all environment settings (skybox, ambient, fog, reflection, sun)."""
    config = get_config()
    result = run_command("manage_graphics", {"action": "skybox_get"}, config)
    click.echo(format_output(result, config.format))


@graphics.command("skybox-set-material")
@click.option("--material", "-m", required=True, help="Asset path to skybox material.")
@handle_unity_errors
def skybox_set_material(material):
    """Set the skybox material by asset path."""
    config = get_config()
    params = {"action": "skybox_set_material", "material": material}
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


@graphics.command("skybox-set-properties")
@click.option(
    "--prop",
    "-p",
    multiple=True,
    type=(str, str),
    required=True,
    help="Material property key-value pair (e.g., -p _Exposure 1.3).",
)
@handle_unity_errors
def skybox_set_properties(prop):
    """Set properties on the current skybox material."""
    config = get_config()
    properties = _key_values("--prop", prop, _skybox_value)
    params = {"action": "skybox_set_properties", "properties": properties}
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


@graphics.command("skybox-set-ambient")
@click.option("--mode", "-m", default=None, help="Ambient mode: Skybox, Trilight, Flat, Custom.")
@click.option("--intensity", "-i", type=float, default=None, help="Ambient intensity.")
@click.option("--color", "-c", default=None, help="Sky/ambient color as 'r,g,b[,a]'.")
@click.option("--equator-color", default=None, help="Equator color as 'r,g,b[,a]' (Trilight mode).")
@click.option("--ground-color", default=None, help="Ground color as 'r,g,b[,a]' (Trilight mode).")
@handle_unity_errors
def skybox_set_ambient(mode, intensity, color, equator_color, ground_color):
    """Set ambient lighting mode and colors."""
    config = get_config()
    params = {"action": "skybox_set_ambient"}
    if mode:
        params["ambient_mode"] = mode
    if intensity is not None:
        params["intensity"] = intensity
    if color is not None:
        params["color"] = _parse_color_csv(color, "color")
    if equator_color is not None:
        params["equator_color"] = _parse_color_csv(equator_color, "equator-color")
    if ground_color is not None:
        params["ground_color"] = _parse_color_csv(ground_color, "ground-color")
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


@graphics.command("skybox-set-fog")
@click.option("--enable/--disable", "fog_enabled", default=None, help="Enable or disable fog.")
@click.option(
    "--mode", "-m", default=None, help="Fog mode: Linear, Exponential, ExponentialSquared."
)
@click.option("--color", "-c", default=None, help="Fog color as 'r,g,b[,a]'.")
@click.option("--density", "-d", type=float, default=None, help="Fog density.")
@click.option("--start", type=float, default=None, help="Fog start distance (Linear).")
@click.option("--end", type=float, default=None, help="Fog end distance (Linear).")
@handle_unity_errors
def skybox_set_fog(fog_enabled, mode, color, density, start, end):
    """Enable and configure fog."""
    config = get_config()
    params = {"action": "skybox_set_fog"}
    if fog_enabled is not None:
        params["fog_enabled"] = fog_enabled
    if mode:
        params["fog_mode"] = mode
    if color is not None:
        params["fog_color"] = _parse_color_csv(color, "color")
    if density is not None:
        params["fog_density"] = density
    if start is not None:
        params["fog_start"] = start
    if end is not None:
        params["fog_end"] = end
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


@graphics.command("skybox-set-reflection")
@click.option("--intensity", "-i", type=float, default=None, help="Reflection intensity.")
@click.option("--bounces", "-b", type=int, default=None, help="Reflection bounces.")
@click.option("--mode", "-m", default=None, help="Reflection mode: Skybox, Custom.")
@click.option("--resolution", "-r", type=int, default=None, help="Default reflection resolution.")
@click.option("--cubemap", default=None, help="Custom cubemap asset path.")
@handle_unity_errors
def skybox_set_reflection(intensity, bounces, mode, resolution, cubemap):
    """Configure environment reflection settings."""
    config = get_config()
    params = {"action": "skybox_set_reflection"}
    if intensity is not None:
        params["intensity"] = intensity
    if bounces is not None:
        params["bounces"] = bounces
    if mode:
        params["reflection_mode"] = mode
    if resolution is not None:
        params["resolution"] = resolution
    if cubemap:
        params["path"] = cubemap
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))


@graphics.command("skybox-set-sun")
@click.option("--target", "-t", required=True, help="Light GameObject name or instance ID.")
@handle_unity_errors
def skybox_set_sun(target):
    """Set the sun source light for the environment."""
    config = get_config()
    params = {"action": "skybox_set_sun", "target": target}
    result = run_command("manage_graphics", params, config)
    click.echo(format_output(result, config.format))

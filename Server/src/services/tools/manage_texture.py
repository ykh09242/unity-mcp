"""
Defines the manage_texture tool for procedural texture generation in Unity.
"""

import base64
from pathlib import PureWindowsPath
from typing import Annotated, Any, Literal, get_args

from fastmcp import Context
from mcp.types import ToolAnnotations
from pydantic import Field

from core.config import config
from services.batch_member_checks import unsupported_key_error
from services.registry.action_contracts import used_by_actions
from services.registry import mcp_for_unity_tool
from services.texture_actions import IMAGE_GENERATORS, checked_texture_parameters
from services.texture_import_settings import (
    integer_pixel,
    IMPORT_FIELD_NAMES as _IMPORT_FIELD_NAMES,
    finalize_import_settings,
)
from services.tools import get_unity_instance_from_context
from services.tools.utils import (
    parse_json_payload,
    coerce_bool,
    coerce_int,
    coerce_float,
    normalize_color,
)
from transport.unity_transport import send_with_unity_instance
from transport.legacy.unity_connection import async_send_command_with_retry
from services.tools.preflight import RefreshIfDirty, preflight

MAX_TEXTURE_DIMENSION = 8192
MAX_TEXTURE_PIXELS = 8192 * 8192
MAX_NOISE_WORK = 512 * 1024 * 1024
MAX_NOISE_OCTAVES = 16


def _validate_dimensions(width: int, height: int) -> str | None:
    if width <= 0 or height <= 0:
        return "width and height must be positive integers"
    if width > MAX_TEXTURE_DIMENSION or height > MAX_TEXTURE_DIMENSION:
        return f"width and height must not exceed {MAX_TEXTURE_DIMENSION}"
    if width * height > MAX_TEXTURE_PIXELS:
        return f"texture must not exceed {MAX_TEXTURE_PIXELS} pixels"
    return None


def _validate_encoded_pixels(value: str, width: int, height: int) -> str | None:
    prefix = 7 if value.startswith("base64:") else 0
    if len(value) - prefix > ((width * height * 4 + 2) // 3) * 4:
        return "encoded pixels exceed the region's RGBA byte budget"
    try:
        # Convert.FromBase64String accepts whitespace; retain that behavior.
        decoded = base64.b64decode("".join(value[prefix:].split()), validate=True)
    except (ValueError, base64.binascii.Error):
        return "pixels must contain valid base64 RGBA32 data"
    if len(decoded) != width * height * 4:
        return f"encoded pixels must contain exactly {width * height * 4} RGBA32 bytes"
    return None


def _normalize_dimension(value: Any, name: str, default: int = 64) -> tuple[int | None, str | None]:
    if value is None:
        return default, None
    coerced, error = _normalize_integer_setting(value, name)
    if error:
        return None, error
    if coerced is None:
        return None, f"{name} must be an integer"
    if coerced <= 0:
        return None, f"{name} must be positive"
    return coerced, None


def _normalize_positive_int(value: Any, name: str) -> tuple[int | None, str | None]:
    if value is None:
        return None, None
    coerced, error = _normalize_integer_setting(value, name)
    if error:
        return None, error
    if coerced is None or coerced <= 0:
        return None, f"{name} must be a positive integer"
    return coerced, None


def _normalize_integer_setting(value: Any, name: str) -> tuple[int | None, str | None]:
    """Return an ordinary validation error for invalid legacy integer input."""
    try:
        return coerce_int(value), None
    except ValueError:
        return None, f"{name} must be an integer"


def _normalize_pivot(value: Any, name: str) -> tuple[list[float] | None, str | None]:
    """Parse a supplied pivot as two finite numeric coordinates."""
    if value is None:
        return None, None
    if not isinstance(value, (list, tuple)) or len(value) != 2:
        return None, f"{name} must be [x, y]"
    try:
        parsed = [coerce_float(component) for component in value]
    except ValueError:
        return None, f"{name} must contain finite numeric values"
    if any(component is None for component in parsed):
        return None, f"{name} must contain finite numeric values"
    return parsed, None


def _normalize_color_int(value: Any) -> tuple[list[int] | None, str | None]:
    """Thin wrapper for normalize_color with int output for texture operations."""
    return normalize_color(value, output_range="int")


def _normalize_palette(value: Any) -> tuple[list[list[int]] | None, str | None]:
    """
    Normalize color palette to list of [r, g, b, a] colors (0-255).
    Returns (parsed_palette, error_message).
    """
    if value is None:
        return None, None

    # Try parsing as string first
    if isinstance(value, str):
        if value in ("[object Object]", "undefined", "null", ""):
            return None, f"palette received invalid value: '{value}'"
        parsed = parse_json_payload(value)
        # If parsing succeeded and result is a list, normalize and return
        if isinstance(parsed, list):
            value = parsed
        # If parsing returned the original string (invalid JSON), treat as error
        elif parsed == value:
            return None, f"palette must be a list of colors, got invalid string: '{value}'"
        else:
            return (
                None,
                f"palette must be a list of colors (list), got string that parsed to {type(parsed).__name__}",
            )

    # Validate and normalize each color in the palette
    if not isinstance(value, list):
        return None, f"palette must be a list of colors, got {type(value).__name__}"

    normalized = []
    for i, color in enumerate(value):
        color_normalized, error = _normalize_color_int(color)
        if error:
            return None, f"palette[{i}]: {error}"
        normalized.append(color_normalized)

    return normalized, None


def _normalize_pixels(
    value: Any, width: int, height: int
) -> tuple[list[list[int]] | str | None, str | None]:
    """
    Normalize pixel data to list of [r, g, b, a] colors or base64 string.
    Returns (pixels, error_message).
    """
    if value is None:
        return None, None

    # Base64 string
    if isinstance(value, str):
        if value.startswith("base64:"):
            error = _validate_encoded_pixels(value, width, height)
            return (None, error) if error else (value, None)
        # Try parsing as JSON array
        parsed = parse_json_payload(value)
        if isinstance(parsed, list):
            value = parsed
        else:
            # Assume it's raw base64
            error = _validate_encoded_pixels(value, width, height)
            return (None, error) if error else (f"base64:{value}", None)

    if isinstance(value, list):
        expected_count = width * height
        if len(value) != expected_count:
            return (
                None,
                f"pixels array must have {expected_count} entries for {width}x{height} texture, got {len(value)}",
            )

        normalized = []
        for i, pixel in enumerate(value):
            try:
                byte_pixel = integer_pixel(pixel)
            except ValueError as exc:
                return None, f"pixels[{i}]: {exc}"
            if byte_pixel is not None:
                normalized.append(byte_pixel)
                continue
            parsed, error = _normalize_color_int(pixel)
            if error:
                return None, f"pixels[{i}]: {error}"
            normalized.append(parsed)
        return normalized, None

    return None, f"pixels must be a list or base64 string, got {type(value).__name__}"


def _normalize_sprite_settings(value: Any) -> tuple[dict | None, str | None]:
    """
    Normalize sprite settings.
    Returns (settings, error_message).
    """
    if value is None:
        return None, None

    if isinstance(value, str):
        value = parse_json_payload(value)

    if isinstance(value, dict):
        if reason := unsupported_key_error(
            value, ("pivot", "pixels_per_unit", "pixelsPerUnit", "spritePixelsPerUnit")
        ):
            return None, f"as_sprite has {reason}"
        result = {}
        if "pivot" in value:
            pivot, error = _normalize_pivot(value["pivot"], "sprite pivot")
            if error:
                return None, error
            if pivot is not None:
                result["pivot"] = pivot
        ppu = [
            value[key]
            for key in ("pixels_per_unit", "pixelsPerUnit", "spritePixelsPerUnit")
            if key in value
        ]
        if ppu:
            try:
                values = [coerce_float(raw) for raw in ppu]
            except (TypeError, ValueError):
                return None, "sprite pixels_per_unit must be a number"
            if any(entry != values[0] for entry in values[1:]):
                return None, "Conflicting sprite pixels_per_unit aliases"
            result["pixelsPerUnit"] = values[0]
        return {key: entry for key, entry in result.items() if entry is not None}, None

    if isinstance(value, bool):
        if not value:
            return None, None
        # Just enable sprite mode with defaults
        return {"pivot": [0.5, 0.5], "pixelsPerUnit": 100}, None

    return None, f"as_sprite must be a dict or boolean, got {type(value).__name__}"


# Valid values for import settings enums
_TEXTURE_TYPES = {
    "default": "Default",
    "normal_map": "NormalMap",
    "editor_gui": "GUI",
    "sprite": "Sprite",
    "cursor": "Cursor",
    "cookie": "Cookie",
    "lightmap": "Lightmap",
    "directional_lightmap": "DirectionalLightmap",
    "shadow_mask": "Shadowmask",
    "single_channel": "SingleChannel",
}

_TEXTURE_SHAPES = {"2d": "Texture2D", "cube": "TextureCube"}

_ALPHA_SOURCES = {
    "none": "None",
    "from_input": "FromInput",
    "from_gray_scale": "FromGrayScale",
}

_WRAP_MODES = {
    "repeat": "Repeat",
    "clamp": "Clamp",
    "mirror": "Mirror",
    "mirror_once": "MirrorOnce",
}

_FILTER_MODES = {"point": "Point", "bilinear": "Bilinear", "trilinear": "Trilinear"}

_COMPRESSIONS = {
    "none": "Uncompressed",
    "low_quality": "CompressedLQ",
    "normal_quality": "Compressed",
    "high_quality": "CompressedHQ",
}

_SPRITE_MODES = {"single": "Single", "multiple": "Multiple", "polygon": "Polygon"}

_SPRITE_MESH_TYPES = {"full_rect": "FullRect", "tight": "Tight"}

_MIPMAP_FILTERS = {"box": "BoxFilter", "kaiser": "KaiserFilter"}


def _normalize_bool_setting(value: Any, name: str) -> tuple[bool | None, str | None]:
    """
    Normalize boolean settings.
    Returns (bool_value, error_message).
    """
    if value is None:
        return None, None

    try:
        return coerce_bool(value, default=None), None
    except ValueError:
        return None, f"{name} must be a boolean"


def _normalize_import_settings(value: Any) -> tuple[dict | None, str | None]:
    """
    Normalize TextureImporter settings.
    Converts documented keys, retaining other native fields for explicit outcome reporting.
    Returns (settings, error_message).
    """
    if value is None:
        return None, None

    if isinstance(value, str):
        value = parse_json_payload(value)

    if not isinstance(value, dict):
        return None, f"import_settings must be a dict, got {type(value).__name__}"

    result = {}

    for key, raw in value.items():
        if key in ("platform_settings", "platformSettings"):
            # The shared key handler diagnoses the required platform container shape.
            continue
        if raw is None and (key in _IMPORT_FIELD_NAMES or key in _IMPORT_FIELD_NAMES.values()):
            return None, f"import_settings.{key} cannot be null; omit the setting to preserve it."

    # Texture type
    if "texture_type" in value:
        tt = (
            value["texture_type"].lower()
            if isinstance(value["texture_type"], str)
            else value["texture_type"]
        )
        if not isinstance(tt, str) or tt not in _TEXTURE_TYPES:
            return None, f"Invalid texture_type '{tt}'. Valid: {list(_TEXTURE_TYPES.keys())}"
        result["textureType"] = _TEXTURE_TYPES[tt]

    # Texture shape
    if "texture_shape" in value:
        ts = (
            value["texture_shape"].lower()
            if isinstance(value["texture_shape"], str)
            else value["texture_shape"]
        )
        if not isinstance(ts, str) or ts not in _TEXTURE_SHAPES:
            return None, f"Invalid texture_shape '{ts}'. Valid: {list(_TEXTURE_SHAPES.keys())}"
        result["textureShape"] = _TEXTURE_SHAPES[ts]

    # Boolean settings
    for snake, camel in [
        ("srgb", "sRGBTexture"),
        ("alpha_is_transparency", "alphaIsTransparency"),
        ("readable", "isReadable"),
        ("generate_mipmaps", "mipmapEnabled"),
        ("compression_crunched", "crunchedCompression"),
    ]:
        if snake in value:
            bool_value, bool_error = _normalize_bool_setting(value[snake], snake)
            if bool_error:
                return None, bool_error
            if bool_value is not None:
                result[camel] = bool_value

    # Alpha source
    if "alpha_source" in value:
        alpha = (
            value["alpha_source"].lower()
            if isinstance(value["alpha_source"], str)
            else value["alpha_source"]
        )
        if not isinstance(alpha, str) or alpha not in _ALPHA_SOURCES:
            return None, f"Invalid alpha_source '{alpha}'. Valid: {list(_ALPHA_SOURCES.keys())}"
        result["alphaSource"] = _ALPHA_SOURCES[alpha]

    # Wrap modes
    for snake, camel in [
        ("wrap_mode", "wrapMode"),
        ("wrap_mode_u", "wrapModeU"),
        ("wrap_mode_v", "wrapModeV"),
    ]:
        if snake in value:
            wm = value[snake].lower() if isinstance(value[snake], str) else value[snake]
            if not isinstance(wm, str) or wm not in _WRAP_MODES:
                return None, f"Invalid {snake} '{wm}'. Valid: {list(_WRAP_MODES.keys())}"
            result[camel] = _WRAP_MODES[wm]

    # Filter mode
    if "filter_mode" in value:
        fm = (
            value["filter_mode"].lower()
            if isinstance(value["filter_mode"], str)
            else value["filter_mode"]
        )
        if not isinstance(fm, str) or fm not in _FILTER_MODES:
            return None, f"Invalid filter_mode '{fm}'. Valid: {list(_FILTER_MODES.keys())}"
        result["filterMode"] = _FILTER_MODES[fm]

    # Mipmap filter
    if "mipmap_filter" in value:
        mf = (
            value["mipmap_filter"].lower()
            if isinstance(value["mipmap_filter"], str)
            else value["mipmap_filter"]
        )
        if not isinstance(mf, str) or mf not in _MIPMAP_FILTERS:
            return None, f"Invalid mipmap_filter '{mf}'. Valid: {list(_MIPMAP_FILTERS.keys())}"
        result["mipmapFilter"] = _MIPMAP_FILTERS[mf]

    # Compression
    if "compression" in value:
        comp = (
            value["compression"].lower()
            if isinstance(value["compression"], str)
            else value["compression"]
        )
        if not isinstance(comp, str) or comp not in _COMPRESSIONS:
            return None, f"Invalid compression '{comp}'. Valid: {list(_COMPRESSIONS.keys())}"
        result["textureCompression"] = _COMPRESSIONS[comp]

    # Integer settings
    if "aniso_level" in value:
        raw = value["aniso_level"]
        level, error = _normalize_integer_setting(raw, "aniso_level")
        if error:
            return None, error
        if level is None:
            if raw is not None:
                return None, f"aniso_level must be an integer, got {raw}"
        else:
            if not 0 <= level <= 16:
                return None, f"aniso_level must be 0-16, got {level}"
            result["anisoLevel"] = level

    if "max_texture_size" in value:
        raw = value["max_texture_size"]
        size, error = _normalize_integer_setting(raw, "max_texture_size")
        if error:
            return None, error
        if size is None:
            if raw is not None:
                return None, f"max_texture_size must be an integer, got {raw}"
        else:
            valid_sizes = [32, 64, 128, 256, 512, 1024, 2048, 4096, 8192, 16384]
            if size not in valid_sizes:
                return None, f"max_texture_size must be one of {valid_sizes}, got {size}"
            result["maxTextureSize"] = size

    if "compression_quality" in value:
        raw = value["compression_quality"]
        quality, error = _normalize_integer_setting(raw, "compression_quality")
        if error:
            return None, error
        if quality is None:
            if raw is not None:
                return None, f"compression_quality must be an integer, got {raw}"
        else:
            if not 0 <= quality <= 100:
                return None, f"compression_quality must be 0-100, got {quality}"
            result["compressionQuality"] = quality

    # Sprite-specific settings
    if "sprite_mode" in value:
        sm = (
            value["sprite_mode"].lower()
            if isinstance(value["sprite_mode"], str)
            else value["sprite_mode"]
        )
        if not isinstance(sm, str) or sm not in _SPRITE_MODES:
            return None, f"Invalid sprite_mode '{sm}'. Valid: {list(_SPRITE_MODES.keys())}"
        result["spriteImportMode"] = _SPRITE_MODES[sm]

    if "sprite_pixels_per_unit" in value:
        raw = value["sprite_pixels_per_unit"]
        try:
            parsed = coerce_float(raw)
            if parsed is not None:
                result["spritePixelsPerUnit"] = parsed
        except (TypeError, ValueError):
            return None, f"sprite_pixels_per_unit must be a number, got {raw}"

    if "sprite_pivot" in value:
        pivot, error = _normalize_pivot(value["sprite_pivot"], "sprite_pivot")
        if error:
            return None, error
        if pivot is not None:
            result["spritePivot"] = pivot

    if "sprite_mesh_type" in value:
        mt = (
            value["sprite_mesh_type"].lower()
            if isinstance(value["sprite_mesh_type"], str)
            else value["sprite_mesh_type"]
        )
        if not isinstance(mt, str) or mt not in _SPRITE_MESH_TYPES:
            return (
                None,
                f"Invalid sprite_mesh_type '{mt}'. Valid: {list(_SPRITE_MESH_TYPES.keys())}",
            )
        result["spriteMeshType"] = _SPRITE_MESH_TYPES[mt]

    if "sprite_extrude" in value:
        raw = value["sprite_extrude"]
        extrude, error = _normalize_integer_setting(raw, "sprite_extrude")
        if error:
            return None, error
        if extrude is None:
            if raw is not None:
                return None, f"sprite_extrude must be an integer, got {raw}"
        else:
            if not 0 <= extrude <= 32:
                return None, f"sprite_extrude must be 0-32, got {extrude}"
            result["spriteExtrude"] = extrude

    return finalize_import_settings(value, result)


_TEXTURE_CONSUMED = {
    "create": {"width", "height", "fill_color", "pattern", "palette", "pattern_size", "pixels"},
    "modify": {"set_pixels"},
    "delete": set(),
    "apply_gradient": {"width", "height", "gradient_type", "gradient_angle", "palette"},
    "apply_noise": {"width", "height", "noise_scale", "octaves", "palette"},
    "set_import_settings": set(),
}
_TEXTURE_CONSUMED["create_sprite"] = _TEXTURE_CONSUMED["apply_pattern"] = _TEXTURE_CONSUMED[
    "create"
]
# The Editor reads sprite settings everywhere but delete, and import settings only where it reimports.
_TEXTURE_IMPORT_ACTIONS = {
    "create",
    "create_sprite",
    "apply_pattern",
    "modify",
    "set_import_settings",
}


def _ignored_texture_inputs(
    action: str, supplied: set[str], image_path: str | None, gradient_type: str | None
) -> str | None:
    """Name inputs the Editor would not apply for this action, or None."""
    consumed = set(_TEXTURE_CONSUMED.get(action, supplied))
    if action != "delete":
        consumed.add("as_sprite")
    if action in _TEXTURE_IMPORT_ACTIONS:
        consumed.add("import_settings")
    if action in {"create", "create_sprite", "apply_pattern"}:
        if "pattern" not in supplied:
            consumed -= {"palette", "pattern_size"}
        if image_path is not None:
            consumed -= {"width", "height"}
    if action == "apply_gradient" and gradient_type == "radial":
        consumed.discard("gradient_angle")
    ignored = sorted(supplied - consumed)
    if ignored:
        return f"{action} does not apply " + ", ".join(ignored) + "."
    # A pattern repaints every pixel and pixels replace the whole texture.
    if "pixels" in supplied and supplied & {"fill_color", "pattern"}:
        return "pixels replace the whole texture; omit fill_color and pattern."
    if {"fill_color", "pattern"} <= supplied:
        return "a pattern repaints every pixel; omit fill_color."
    return None


TextureAction = Literal[
    "create",
    "modify",
    "delete",
    "create_sprite",
    "apply_pattern",
    "apply_gradient",
    "apply_noise",
    "set_import_settings",
]


@mcp_for_unity_tool(
    group="vfx",
    description=(
        "Procedural texture generation for Unity. Creates textures with solid fills, "
        "patterns (checkerboard, stripes, dots, grid, brick), gradients, and noise. "
        "Actions: create, modify, delete, create_sprite, apply_pattern, apply_gradient, apply_noise, "
        "set_import_settings"
    ),
    annotations=ToolAnnotations(
        title="Manage Texture",
        destructiveHint=True,
    ),
)
async def manage_texture(
    ctx: Context,
    action: Annotated[
        TextureAction,
        "Action to perform.",
    ],
    # Required for most actions
    path: Annotated[str, "Output texture path (e.g., 'Assets/Textures/MyTexture.png')"]
    | None = None,
    # Dimensions (defaults to 64x64)
    width: Annotated[int, "Texture width in pixels (1-8192, default: 64)"] | None = None,
    height: Annotated[int, "Texture height in pixels (1-8192, default: 64)"] | None = None,
    # Solid fill (accepts both 0-255 integers and 0.0-1.0 normalized floats)
    fill_color: Annotated[
        list[int | float] | dict[str, int | float] | str,
        "Fill color as [r, g, b] or [r, g, b, a] array, {r, g, b, a} object, or hex string. Accepts both 0-255 range (e.g., [255, 0, 0]) or 0.0-1.0 normalized range (e.g., [1.0, 0, 0])",
    ]
    | None = None,
    # Pattern-based generation
    pattern: Annotated[
        Literal[
            "checkerboard",
            "stripes",
            "stripes_h",
            "stripes_v",
            "stripes_diag",
            "dots",
            "grid",
            "brick",
        ],
        "Pattern type for apply_pattern action",
    ]
    | None = None,
    palette: Annotated[
        list[list[int | float]] | str,
        "Color palette as [[r,g,b,a], ...]. Accepts both 0-255 range or 0.0-1.0 normalized range",
    ]
    | None = None,
    pattern_size: Annotated[int, "Pattern cell size in pixels (default: 8)"] | None = None,
    # Direct pixel data
    pixels: Annotated[
        list[list[int]] | str, "Pixel data as JSON array of [r,g,b,a] values or base64 string"
    ]
    | None = None,
    image_path: Annotated[
        str,
        "Source PNG/JPG/JPEG for create/create_sprite (up to 8192 per side and 512 MiB encoded).",
    ]
    | None = None,
    # Gradient settings
    gradient_type: Annotated[Literal["linear", "radial"], "Gradient type (default: linear)"]
    | None = None,
    gradient_angle: Annotated[float, "Gradient angle in degrees for linear gradient (default: 0)"]
    | None = None,
    # Noise settings
    noise_scale: Annotated[float, "Noise scale/frequency (default: 0.1)"] | None = None,
    octaves: Annotated[
        int,
        "Number of noise octaves (1-16, default: 1); width * height * octaves must not exceed 536,870,912 samples. Noise generation yields between cancellable Editor slices; native allocation, encoding and import remain indivisible.",
    ]
    | None = None,
    # Modify action
    set_pixels: Annotated[dict, "Region to modify: {x, y, width, height, color or pixels}"]
    | None = None,
    # Sprite creation (legacy, prefer import_settings)
    as_sprite: Annotated[
        dict | bool,
        "Configure as sprite: {pivot: [x,y], pixels_per_unit: 100} or true for defaults",
    ]
    | None = None,
    # TextureImporter settings
    import_settings: Annotated[
        dict | None,
        Field(
            description=(
                "TextureImporter settings dict. Keys: texture_type (default/normal_map/sprite/etc), "
                "texture_shape (2d/cube), srgb (bool), alpha_source (none/from_input/from_gray_scale), "
                "alpha_is_transparency (bool), readable (bool), generate_mipmaps (bool), "
                "wrap_mode/wrap_mode_u/wrap_mode_v (repeat/clamp/mirror/mirror_once), "
                "filter_mode (point/bilinear/trilinear), aniso_level (0-16), max_texture_size (32-16384), "
                "compression (none/low_quality/normal_quality/high_quality), compression_quality (0-100), "
                "sprite_mode (single/multiple/polygon), sprite_pixels_per_unit, sprite_pivot, "
                "sprite_mesh_type (full_rect/tight), sprite_extrude (0-32). "
                "platform_settings (alias platformSettings) is {platformName: {overridden: bool, "
                "maxTextureSize: int, format: Unity TextureImporterFormat name, "
                "textureCompression: Unity TextureImporterCompression name, compressionQuality: int, "
                "crunchedCompression: bool, allowsAlphaSplitting: bool}}. "
                "Native platform profiles: Standalone, Android, iPhone, WebGL. Nested keys use native "
                "camelCase. Native reports accepted/rejected settings and stored/effective readbacks; "
                "unknown fields are forwarded for explicit partial outcomes, conflicting aliases reject "
                "before Editor IO. Omit settings to preserve them; explicit null is invalid for "
                "recognized importer fields. Effective importer settings do not validate a target build."
            )
        ),
    ] = None,
    refresh_if_dirty: Annotated[RefreshIfDirty, used_by_actions(*get_args(TextureAction))] = True,
) -> dict[str, Any]:
    # --- Normalize parameters ---
    if not path:
        return {"success": False, "message": "path is required."}
    supplied = {
        name
        for name, value in (
            ("width", width),
            ("height", height),
            ("fill_color", fill_color),
            ("pattern", pattern),
            ("palette", palette),
            ("pattern_size", pattern_size),
            ("pixels", pixels),
            ("gradient_type", gradient_type),
            ("gradient_angle", gradient_angle),
            ("noise_scale", noise_scale),
            ("octaves", octaves),
            ("set_pixels", set_pixels),
            ("as_sprite", as_sprite),
            ("import_settings", import_settings),
        )
        if value is not None
    }
    ignored_error = _ignored_texture_inputs(action.lower(), supplied, image_path, gradient_type)
    if ignored_error:
        return {"success": False, "message": ignored_error}
    try:
        gradient_angle = coerce_float(gradient_angle)
        noise_scale = coerce_float(noise_scale)
    except ValueError as exc:
        return {"success": False, "message": str(exc)}
    fill_color, fill_error = _normalize_color_int(fill_color)
    if fill_error:
        return {"success": False, "message": fill_error}

    action_lower = action.lower()
    if action_lower in IMAGE_GENERATORS or (action_lower == "modify" and set_pixels is not None):
        if PureWindowsPath(path).suffix.lower() not in {".png", ".jpg", ".jpeg"}:
            return {"success": False, "message": "Texture output must use .png, .jpg or .jpeg."}

    if image_path is not None and not image_path.strip():
        return {"success": False, "message": "image_path must not be blank."}

    if image_path is not None and action_lower not in ("create", "create_sprite"):
        return {
            "success": False,
            "message": "image_path is only supported for create/create_sprite.",
        }

    if image_path is not None and (
        fill_color is not None or pattern is not None or pixels is not None
    ):
        return {
            "success": False,
            "message": "image_path cannot be combined with fill_color, pattern, or pixels.",
        }

    # Default to white for create action if nothing else specified
    if (
        action == "create"
        and fill_color is None
        and pattern is None
        and pixels is None
        and image_path is None
    ):
        fill_color = [255, 255, 255, 255]

    palette, palette_error = _normalize_palette(palette)
    if palette_error:
        return {"success": False, "message": palette_error}

    if image_path is None:
        # Normalize dimensions
        width, width_error = _normalize_dimension(width, "width")
        if width_error:
            return {"success": False, "message": width_error}
        height, height_error = _normalize_dimension(height, "height")
        if height_error:
            return {"success": False, "message": height_error}
        dimension_error = _validate_dimensions(width, height)
        if dimension_error:
            return {"success": False, "message": dimension_error}
        pattern_size, pattern_error = _normalize_positive_int(pattern_size, "pattern_size")
        if pattern_error:
            return {"success": False, "message": pattern_error}

        octaves, octaves_error = _normalize_positive_int(octaves, "octaves")
        if octaves_error:
            return {"success": False, "message": octaves_error}
        if action_lower == "apply_noise" and (octaves or 1) > MAX_NOISE_OCTAVES:
            return {"success": False, "message": f"octaves must not exceed {MAX_NOISE_OCTAVES}."}
        if action_lower == "apply_noise" and (octaves or 1) > MAX_NOISE_WORK // (width * height):
            return {
                "success": False,
                "message": f"noise workload must not exceed {MAX_NOISE_WORK} samples",
            }
    else:
        width = None
        height = None

    # Normalize pixels if provided
    pixels_normalized = None
    if pixels is not None:
        pixels_normalized, pixels_error = _normalize_pixels(pixels, width, height)
        if pixels_error:
            return {"success": False, "message": pixels_error}

    # Normalize sprite settings
    sprite_settings, sprite_error = _normalize_sprite_settings(as_sprite)
    if sprite_error:
        return {"success": False, "message": sprite_error}

    # Normalize import settings
    import_settings_normalized, import_error = _normalize_import_settings(import_settings)
    if import_error:
        return {"success": False, "message": import_error}
    if (
        action_lower == "set_import_settings"
        and not import_settings_normalized
        and sprite_settings is None
    ):
        return {"success": False, "message": "Either import_settings or as_sprite is required."}

    # Normalize set_pixels for modify action
    set_pixels_normalized = None
    if set_pixels is not None:
        if isinstance(set_pixels, str):
            parsed = parse_json_payload(set_pixels)
            if not isinstance(parsed, dict):
                return {"success": False, "message": "set_pixels must be a JSON object"}
            set_pixels = parsed
        if not isinstance(set_pixels, dict):
            return {"success": False, "message": "set_pixels must be a JSON object"}
        if set_pixels.get("color") is None and set_pixels.get("pixels") is None:
            return {"success": False, "message": "set_pixels requires color or pixels."}

        set_pixels_normalized = set_pixels.copy()
        for field in ("x", "y"):
            coordinate, error = _normalize_integer_setting(
                set_pixels_normalized.get(field), f"set_pixels.{field}"
            )
            if error:
                return {"success": False, "message": error}
            coordinate = 0 if coordinate is None else coordinate
            set_pixels_normalized[field] = coordinate
        region_width, region_width_error = _normalize_dimension(
            set_pixels_normalized.get("width"), "set_pixels.width", 1
        )
        region_height, region_height_error = _normalize_dimension(
            set_pixels_normalized.get("height"), "set_pixels.height", 1
        )
        region_error = region_width_error or region_height_error
        if not region_error:
            region_error = _validate_dimensions(region_width, region_height)
        if region_error:
            return {"success": False, "message": region_error}
        set_pixels_normalized["width"] = region_width
        set_pixels_normalized["height"] = region_height
        if "color" in set_pixels_normalized:
            color, error = _normalize_color_int(set_pixels_normalized["color"])
            if error:
                return {"success": False, "message": f"set_pixels.color: {error}"}
            set_pixels_normalized["color"] = color
        if "pixels" in set_pixels_normalized:
            region_pixels, pixels_error = _normalize_pixels(
                set_pixels_normalized["pixels"], region_width, region_height
            )
            if pixels_error:
                return {"success": False, "message": f"set_pixels.pixels: {pixels_error}"}
            set_pixels_normalized["pixels"] = region_pixels

    # --- Build params for Unity ---
    params_dict = {
        "action": action.lower(),
        "path": path,
        "width": width,
        "height": height,
        "fillColor": fill_color,
        "pattern": pattern,
        "palette": palette,
        "patternSize": pattern_size,
        "pixels": pixels_normalized,
        "imagePath": image_path,
        "gradientType": gradient_type,
        "gradientAngle": gradient_angle,
        "noiseScale": noise_scale,
        "octaves": octaves,
        "setPixels": set_pixels_normalized,
        "spriteSettings": sprite_settings,
        "importSettings": import_settings_normalized,
    }

    if "width" not in _TEXTURE_CONSUMED.get(action_lower, {"width"}):
        # The default size is for generated pixels; other actions keep the existing texture.
        params_dict["width"] = params_dict["height"] = None
    # Remove None values
    params_dict = {k: v for k, v in params_dict.items() if v is not None}
    if config.http_remote_hosted:
        params_dict = checked_texture_parameters(params_dict)

    unity_instance = await get_unity_instance_from_context(ctx)
    gate = await preflight(ctx, wait_for_no_compile=True, refresh_if_dirty=refresh_if_dirty)
    if gate is not None:
        return gate.model_dump()

    # Send to Unity
    result = await send_with_unity_instance(
        async_send_command_with_retry,
        unity_instance,
        "manage_texture",
        params_dict,
    )

    return result if isinstance(result, dict) else {"success": False, "message": str(result)}

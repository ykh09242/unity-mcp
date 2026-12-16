"""
Defines the manage_material tool for interacting with Unity materials.
"""

import json
from typing import Annotated, Any, Literal

from fastmcp import Context
from mcp.types import ToolAnnotations

from services.registry import mcp_for_unity_tool
from services.registry.action_contracts import required_for_actions, used_by_actions
from services.tools import get_unity_instance_from_context
from services.tools.utils import (
    parse_json_payload,
    coerce_int,
    normalize_properties,
    normalize_color,
)
from transport.unity_transport import send_with_unity_instance
from transport.legacy.unity_connection import async_send_command_with_retry


@mcp_for_unity_tool(
    description=(
        "Manages Unity materials (properties, colors, shaders, render state). Read-only actions: "
        "ping, get_material_info, get_render_state. Modifying actions: create, set_material_shader_property, "
        "set_material_color, assign_material_to_renderer, set_renderer_color, set_render_state. "
        "Material color and shader-property edits, including shared renderer color, save the "
        "material file and require its existing edits to be saved or reverted first. "
        "Render-state edits require explicit shared/instance mode. With material_path, a clean standalone "
        "material is saved and disk_verified confirms the patch. Renderer targets report loaded_only. "
        "Explicit render_mode presets support Built-in Standard shaders; URP/HDRP/custom presets are unsupported."
    ),
    annotations=ToolAnnotations(
        title="Manage Material",
        destructiveHint=True,
    ),
)
async def manage_material(
    ctx: Context,
    action: Annotated[
        Literal[
            "ping",
            "create",
            "set_material_shader_property",
            "set_material_color",
            "assign_material_to_renderer",
            "set_renderer_color",
            "get_material_info",
            "get_render_state",
            "set_render_state",
        ],
        "Action to perform.",
    ],
    # Common / Shared
    material_path: Annotated[
        str | None,
        used_by_actions("get_render_state", "set_render_state"),
        "Path to material asset (Assets/...)",
    ] = None,
    property: Annotated[str, "Shader property name (e.g., _BaseColor, _MainTex)"] | None = None,
    # create
    shader: Annotated[
        str,
        "Shader name or alias for create. Omit for the pipeline default. An unavailable name fails.",
    ]
    | None = None,
    properties: Annotated[dict[str, Any] | str, "Initial properties to set as {name: value} dict."]
    | None = None,
    # set_material_shader_property
    value: Annotated[
        list | dict[str, Any] | float | int | str | bool | None,
        "Value to set: scalar, color/vector array or object, texture path or "
        '{"find": "Assets/...", "method": "by_path"} instruction. JSON-encoded strings remain supported. '
        "The native shader-property type validates the value shape.",
    ]
    | None = None,
    # set_material_color / set_renderer_color
    color: Annotated[
        list[float] | dict[str, float] | str,
        "Color as [r, g, b] or [r, g, b, a] array, {r, g, b, a} object, JSON string or hex. "
        "Numeric components use color_range; hex colors always use byte components.",
    ]
    | None = None,
    # assign_material_to_renderer / set_renderer_color
    target: Annotated[
        str | None,
        used_by_actions("get_render_state", "set_render_state"),
        "Target GameObject (name, path, or find instruction)",
    ] = None,
    search_method: Annotated[
        Literal["by_id", "by_name", "by_path", "by_tag", "by_layer", "by_component"] | None,
        used_by_actions(
            "assign_material_to_renderer",
            "set_renderer_color",
            "get_render_state",
            "set_render_state",
        ),
        "Scene search method. For an Assets/ prefab path omit search_method. Use by_id and the scene instance ID for a same-named scene object.",
    ] = None,
    slot: Annotated[
        int | None,
        used_by_actions(
            "assign_material_to_renderer",
            "set_renderer_color",
            "get_render_state",
            "set_render_state",
        ),
        "Material slot index (0-based)",
    ] = None,
    mode: Annotated[
        Literal["shared", "instance", "property_block", "create_unique"] | None,
        required_for_actions("set_render_state"),
        used_by_actions("assign_material_to_renderer", "set_renderer_color"),
        "Assignment supports shared and instance only. For set_renderer_color, create_unique reuses a matching generated material on retry "
        "and creates a new asset for a color change. set_renderer_color defaults to property_block (loaded_only, lost on reload). Instance and property_block modes require a scene renderer outside Prefab Stage.",
    ] = None,
    render_state: Annotated[
        dict[str, Any] | str | None,
        required_for_actions("set_render_state"),
        "Render-state patch object or JSON object string: render_queue (-1 or 0..5000), "
        "keywords ({declared_name: bool}), shader_passes ({LightMode: bool}), "
        "texture_transforms ({exact_texture_property: {scale: [x,y], offset: [x,y]}}). "
        "render_mode is opaque/cutout/fade/transparent for Built-in Standard shaders only; "
        "it resets the queue and cannot coexist with render_queue or owned alpha keywords. "
        "Maps are limited to 128 entries. No automatic blending changes for raw edits.",
    ] = None,
    color_range: Annotated[
        Literal["float", "byte"],
        "Numeric color range: float (default) preserves HDR values and defaults alpha to 1; "
        "byte explicitly converts 0-255 components and defaults alpha to 255. "
        "Use byte for legacy 0-255 inputs; range is never inferred for material colors.",
    ] = "float",
) -> dict[str, Any]:
    """Inspect or edit materials; render-state addressing is asset OR renderer target/slot.

    get_render_state reads sharedMaterials without instantiation. set_render_state requires
    mode shared or instance (asset addressing supports shared only). Instance edits clone
    only the selected slot, with one Undo group; all patch members validate before mutation.
    A standalone editable material_path with no pending edits is saved and its patch verified from disk
    (data.persistence=asset_saved, disk_verified=true). Renderer targets update loaded
    state only (loaded_only). A save_unconfirmed error retains the loaded edit and Undo.
    Returned keyword states distinguish local state and global overrides. Queue readback is
    Unity's effective queue, including shader-default resolution after a -1 reset. LightMode
    pass flags describe enablement, not proof that the active pipeline draws that pass.
    Raw edits do not invoke ShaderGUI or configure opaque/transparent blending. Explicit
    render_mode presets couple Built-in Standard mode/blend/depth/tag/alpha keywords/queue;
    URP/HDRP/custom presets are unsupported. Presets reset queue to the mode default.
    """
    if action.lower() == "set_renderer_color" and property is not None:
        return {
            "success": False,
            "message": "set_renderer_color sets the renderer's main color (_BaseColor/_Color) and does not accept property; "
            "use set_material_color with property for another color property.",
        }

    if action == "assign_material_to_renderer" and mode not in (None, "shared", "instance"):
        return {"success": False, "message": "Assignment mode must be shared or instance."}

    # --- Normalize color with validation ---
    color, color_error = normalize_color(color, output_range="float", input_range=color_range)
    if color_error:
        return {"success": False, "message": color_error}

    # --- Normalize properties with validation ---
    properties, props_error = normalize_properties(properties)
    if props_error:
        return {"success": False, "message": props_error}

    render_state, state_error = normalize_properties(render_state)
    if state_error:
        return {"success": False, "message": f"render_state: {state_error}"}

    # --- Normalize value (parse JSON if string) ---
    value = parse_json_payload(value)
    if isinstance(value, str) and value in ("[object Object]", "undefined"):
        return {"success": False, "message": f"value received invalid input: '{value}'"}

    # --- Normalize slot to int ---
    slot = coerce_int(slot)

    # Prepare parameters for the C# handler
    params_dict = {
        "action": action.lower(),
        "materialPath": material_path,
        "shader": shader,
        "properties": properties,
        "property": property,
        "value": value,
        "color": color,
        "target": target,
        "searchMethod": search_method,
        "slot": slot,
        "mode": mode,
        "renderState": render_state,
    }

    # Remove None values
    params_dict = {k: v for k, v in params_dict.items() if v is not None}

    unity_instance = await get_unity_instance_from_context(ctx)

    # Use centralized async retry helper with instance routing
    result = await send_with_unity_instance(
        async_send_command_with_retry,
        unity_instance,
        "manage_material",
        params_dict,
    )

    return result if isinstance(result, dict) else {"success": False, "message": str(result)}

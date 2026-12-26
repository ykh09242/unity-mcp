from typing import Annotated, Any, Literal, Optional, get_args

from fastmcp import Context
from mcp.types import ToolAnnotations
from pydantic import Field

from services.physics_graphics_inputs import operation_input_error
from services.registry.capability_adapter import capability_command
from services.registry.capability_catalog import JOINT_GUIDANCE
from services.registry import mcp_for_unity_tool
from services.tools import get_unity_instance_from_context
from services.tools.pagination import validate_page
from transport.unity_transport import send_with_unity_instance
from transport.legacy.unity_connection import async_send_command_with_retry

PhysicsAction = Literal[
    "ping",
    "get_settings",
    "set_settings",
    "get_collision_matrix",
    "set_collision_matrix",
    "create_physics_material",
    "configure_physics_material",
    "assign_physics_material",
    "add_joint",
    "configure_joint",
    "remove_joint",
    "raycast",
    "raycast_all",
    "linecast",
    "shapecast",
    "overlap",
    "validate",
    "simulate_step",
    "apply_force",
    "get_rigidbody",
    "configure_rigidbody",
    "diagnose_pair",
]

ALL_ACTIONS: list[str] = list(get_args(PhysicsAction))


@mcp_for_unity_tool(
    group="legacy",
    description=(
        "Manage physics settings, collision matrix, materials, joints, queries, and validation.\n\n"
        "Authoring writes include exact-target retained state and static findings capped at 16 component slots; no simulation or implicit pair diagnosis.\n"
        "SETTINGS: ping, get_settings, set_settings\n"
        "COLLISION MATRIX: get_collision_matrix, set_collision_matrix\n"
        "MATERIALS: create_physics_material, configure_physics_material, assign_physics_material\n"
        f"JOINTS: add_joint, configure_joint, remove_joint. {JOINT_GUIDANCE}\n"
        "QUERIES: raycast, raycast_all, linecast, shapecast, overlap\n"
        "MULTI-HIT QUERIES: max_results (integer 1-1000, default 200) bounds native result buffers. "
        "buffer_saturated means completeness is unknown, including exact capacity. "
        "Ray hits are distance-sorted within the returned subset; saturated queries do not guarantee globally nearest hits. "
        "Overlap ordering is unspecified. This bounds allocation/materialization, not native traversal time.\n"
        "2D TRIGGERS: Collide requires Physics2D.queriesHitTriggers=true. Otherwise returns "
        "unsupported_2d_trigger_override without querying or changing settings.\n"
        "FORCES: apply_force\n"
        "RIGIDBODY: get_rigidbody, configure_rigidbody\n"
        "VALIDATION: validate\n"
        "PAIR DIAGNOSIS: diagnose_pair (read-only; unique collider selection, optional passive contact observation)\n"
        "SIMULATION: simulate_step\n"
    ),
    annotations=ToolAnnotations(title="Manage Physics", destructiveHint=True),
)
async def manage_physics(
    ctx: Context,
    action: Annotated[PhysicsAction, "The physics action to perform."],
    dimension: Annotated[
        Optional[str], "Physics dimension '3d' or '2d'. validate also supports 'both' (default)."
    ] = None,
    settings: Annotated[Optional[dict[str, Any]], "Key-value settings for set_settings."] = None,
    layer_a: Annotated[Optional[str], "Layer name or index for collision matrix."] = None,
    layer_b: Annotated[Optional[str], "Layer name or index for collision matrix."] = None,
    collide: Annotated[
        Optional[bool], "Whether layers should collide (set_collision_matrix)."
    ] = None,
    name: Annotated[Optional[str], "Name for new physics material."] = None,
    path: Annotated[Optional[str], "Asset path for materials."] = None,
    dynamic_friction: Annotated[Optional[float], "Dynamic friction for 3D materials (0-1)."] = None,
    static_friction: Annotated[Optional[float], "Static friction for 3D materials (0-1)."] = None,
    bounciness: Annotated[Optional[float], "Bounciness (0-1)."] = None,
    friction: Annotated[Optional[float], "Friction for 2D materials."] = None,
    friction_combine: Annotated[
        Optional[str], "Friction combine mode: Average, Minimum, Multiply, Maximum."
    ] = None,
    bounce_combine: Annotated[
        Optional[str], "Bounce combine mode: Average, Minimum, Multiply, Maximum."
    ] = None,
    material_path: Annotated[Optional[str], "Path to physics material asset for assign."] = None,
    target: Annotated[Optional[str], "Target GameObject name or instance ID."] = None,
    collider_type: Annotated[Optional[str], "Specific collider type to target."] = None,
    search_method: Annotated[Optional[str], "Search method for target resolution."] = None,
    joint_type: Annotated[
        Optional[str],
        "Joint type: fixed, hinge, spring, character, configurable (3D); "
        "distance, fixed, friction, hinge, relative, slider, spring, target, wheel (2D).",
    ] = None,
    connected_body: Annotated[Optional[str], "Connected body target for joints."] = None,
    motor: Annotated[
        Optional[dict[str, Any]],
        "Motor config: {targetVelocity, force, freeSpin}.",
    ] = None,
    limits: Annotated[Optional[dict[str, Any]], "Limits config: {min, max, bounciness}."] = None,
    spring: Annotated[
        Optional[dict[str, Any]],
        "Spring config: {spring, damper, targetPosition}.",
    ] = None,
    drive: Annotated[
        Optional[dict[str, Any]],
        "Drive config for ConfigurableJoint.",
    ] = None,
    properties: Annotated[
        Optional[dict[str, Any]], "Direct property dict for joints or materials."
    ] = None,
    origin: Annotated[Optional[list[float]], "Ray origin [x,y,z] or [x,y]."] = None,
    direction: Annotated[Optional[list[float]], "Ray direction [x,y,z] or [x,y]."] = None,
    max_distance: Annotated[Optional[float], "Max raycast distance."] = None,
    max_results: Annotated[
        int | None,
        Field(
            strict=True,
            ge=1,
            le=1000,
            description=(
                "overlap/raycast_all: native result capacity, integer 1-1000 (default 200). "
                "Response adds max_results, returned_count, buffer_saturated, ordering; raycast_all also adds nearest_hits_guaranteed. "
                "A full buffer may omit results even when returned hits are distance-sorted."
            ),
        ),
    ] = None,
    layer_mask: Annotated[Optional[str], "Layer mask for queries (name or int)."] = None,
    query_trigger_interaction: Annotated[
        Optional[str],
        "Trigger interaction: UseGlobal, Ignore, Collide. In 2D, Collide requires Physics2D.queriesHitTriggers=true; "
        "otherwise fails with unsupported_2d_trigger_override without running the query.",
    ] = None,
    shape: Annotated[
        Optional[str], "Overlap shape: sphere, box, capsule (3D); circle, box, capsule (2D)."
    ] = None,
    position: Annotated[Optional[list[float]], "Overlap position [x,y,z] or [x,y]."] = None,
    size: Annotated[
        Optional[Any], "Overlap size: float (radius) or [x,y,z] (half-extents)."
    ] = None,
    start: Annotated[Optional[list[float]], "Linecast start point [x,y,z] or [x,y]."] = None,
    end: Annotated[Optional[list[float]], "Linecast end point [x,y,z] or [x,y]."] = None,
    point1: Annotated[Optional[list[float]], "Capsule shapecast point1 [x,y,z]."] = None,
    point2: Annotated[Optional[list[float]], "Capsule shapecast point2 [x,y,z]."] = None,
    height: Annotated[Optional[float], "Capsule height for shapecast."] = None,
    capsule_direction: Annotated[
        Optional[int], "Capsule direction: 0=X, 1=Y (default), 2=Z."
    ] = None,
    angle: Annotated[Optional[float], "Rotation angle for 2D shape casts."] = None,
    force: Annotated[
        Optional[list[float]], "Force vector [x,y,z] or [x,y] for apply_force."
    ] = None,
    force_mode: Annotated[
        Optional[str],
        "Force mode: Force, Impulse, Acceleration, VelocityChange (3D); Force, Impulse (2D).",
    ] = None,
    force_type: Annotated[
        Optional[str], "Force type: 'normal' (default) or 'explosion' (3D only)."
    ] = None,
    torque: Annotated[Optional[list[float]], "Torque vector [x,y,z] (3D) or [z] (2D)."] = None,
    explosion_position: Annotated[Optional[list[float]], "Explosion center [x,y,z]."] = None,
    explosion_radius: Annotated[Optional[float], "Explosion radius."] = None,
    explosion_force: Annotated[Optional[float], "Explosion force magnitude."] = None,
    upwards_modifier: Annotated[Optional[float], "Explosion upwards modifier."] = None,
    steps: Annotated[Optional[int], "Number of simulation steps (max 100)."] = None,
    step_size: Annotated[Optional[float], "Step size in seconds."] = None,
    page_size: Annotated[
        Optional[int], "Page size for validate results: 1-1000 (default 50)."
    ] = None,
    cursor: Annotated[Optional[int], "Cursor offset for validate pagination."] = None,
    component_index: Annotated[
        Optional[int],
        Field(
            description=(
                "Zero-based index to select which component when multiple of the same type exist (e.g., multiple HingeJoints or BoxColliders). "
                "If omitted, targets the first instance."
            )
        ),
    ] = None,
    other_target: Annotated[
        str | None, "diagnose_pair: second GameObject name, path or instance ID."
    ] = None,
    other_collider_type: Annotated[
        str | None, "diagnose_pair: exact second collider type when needed."
    ] = None,
    other_component_index: Annotated[
        int | None, "diagnose_pair: zero-based second collider index after type filtering."
    ] = None,
    other_search_method: Annotated[
        Literal["by_id", "by_name", "by_path"] | None,
        "How to resolve other_target; inferred independently when omitted.",
    ] = None,
    contact_limit: Annotated[
        int | None,
        "diagnose_pair: 2D contact-point sample size, 1–128 (default16); 3D reports event counts.",
    ] = None,
    observe_contacts: Annotated[
        bool | str | None,
        "diagnose_pair: opt in to a60-second passive3D pair watch; false stops, omitted only reads. Never simulates or enables contact generation.",
    ] = None,
) -> dict[str, Any]:
    """Manage 3D and 2D physics: settings, collision matrix, materials, joints, queries, validation, simulation."""

    action_lower = action.lower()
    if dimension is not None and action_lower in {
        "remove_joint",
        "configure_joint",
        "assign_physics_material",
    }:
        return {
            "success": False,
            "message": f"{action_lower} infers the component dimension. Omit dimension and verify the target first.",
        }
    if action_lower in {"remove_joint", "configure_joint", "assign_physics_material"}:
        selector = collider_type if action_lower == "assign_physics_material" else joint_type
        if selector is not None and (not isinstance(selector, str) or not selector.strip()):
            return {"success": False, "message": "Component type cannot be blank."}
    if action_lower in {"overlap", "raycast_all"} and max_results is not None:
        if type(max_results) is not int or not 1 <= max_results <= 1000:
            return {"success": False, "message": "max_results must be an integer from 1 to 1000."}
    if action_lower == "diagnose_pair":
        if (
            not isinstance(target, str)
            or not target.strip()
            or not isinstance(other_target, str)
            or not other_target.strip()
        ):
            return {
                "success": False,
                "message": "diagnose_pair requires nonempty target and other_target selectors.",
            }
        if dimension is not None and dimension not in {"2d", "3d"}:
            return {"success": False, "message": "diagnose_pair dimension must be '2d' or '3d'."}
        for field, value in (
            ("component_index", component_index),
            ("other_component_index", other_component_index),
        ):
            if value is not None and (
                isinstance(value, bool) or not isinstance(value, int) or value < 0
            ):
                return {"success": False, "message": f"{field} must be a nonnegative integer."}
        if contact_limit is not None and (
            isinstance(contact_limit, bool)
            or not isinstance(contact_limit, int)
            or not 1 <= contact_limit <= 128
        ):
            return {"success": False, "message": "contact_limit must be an integer from1 to128."}
        if search_method not in {
            None,
            "by_id",
            "by_name",
            "by_path",
        } or other_search_method not in {None, "by_id", "by_name", "by_path"}:
            return {
                "success": False,
                "message": "Pair search methods must be by_id, by_name or by_path.",
            }
        if observe_contacts is not None:
            if isinstance(observe_contacts, str) and observe_contacts.lower() in {"true", "false"}:
                observe_contacts = observe_contacts.lower() == "true"
            elif not isinstance(observe_contacts, bool):
                return {"success": False, "message": "observe_contacts must be true or false."}
    if action_lower == "validate":
        try:
            page_size, cursor = validate_page(page_size, cursor, cursor=True)
        except ValueError as exc:
            return {"success": False, "message": str(exc)}
    if action_lower not in ALL_ACTIONS:
        return {
            "success": False,
            "message": f"Unknown action '{action}'. Valid: {', '.join(ALL_ACTIONS)}",
        }

    if action_lower == "apply_force":
        explosion = str(force_type or "normal").lower() == "explosion"
        fields = (
            (("force", force), ("torque", torque), ("position", position))
            if explosion
            else (
                ("explosion_position", explosion_position),
                ("explosion_radius", explosion_radius),
                ("explosion_force", explosion_force),
                ("upwards_modifier", upwards_modifier),
            )
        )
        ignored = [field for field, value in fields if value is not None]
        # A normal force places its point of application; torque alone has none.
        if not explosion and position is not None and force is None:
            ignored.append("position")
        if component_index is not None:
            ignored.append("component_index")
        if ignored:
            kind = "explosion" if explosion else "normal"
            return {
                "success": False,
                "message": f"apply_force with force_type={kind} does not apply "
                + ", ".join(ignored)
                + ".",
            }

    params_dict: dict[str, Any] = {"action": action_lower}

    param_map = {
        "dimension": dimension,
        "settings": settings,
        "layer_a": layer_a,
        "layer_b": layer_b,
        "collide": collide,
        "name": name,
        "path": path,
        "dynamic_friction": dynamic_friction,
        "static_friction": static_friction,
        "bounciness": bounciness,
        "friction": friction,
        "friction_combine": friction_combine,
        "bounce_combine": bounce_combine,
        "material_path": material_path,
        "target": target,
        "collider_type": collider_type,
        "search_method": search_method,
        "joint_type": joint_type,
        "connected_body": connected_body,
        "motor": motor,
        "limits": limits,
        "spring": spring,
        "drive": drive,
        "properties": properties,
        "origin": origin,
        "direction": direction,
        "max_distance": max_distance,
        "max_results": max_results,
        "layer_mask": layer_mask,
        "query_trigger_interaction": query_trigger_interaction,
        "shape": shape,
        "position": position,
        "size": size,
        "start": start,
        "end": end,
        "point1": point1,
        "point2": point2,
        "height": height,
        "capsule_direction": capsule_direction,
        "angle": angle,
        "force": force,
        "force_mode": force_mode,
        "force_type": force_type,
        "torque": torque,
        "explosion_position": explosion_position,
        "explosion_radius": explosion_radius,
        "explosion_force": explosion_force,
        "upwards_modifier": upwards_modifier,
        "steps": steps,
        "step_size": step_size,
        "page_size": page_size,
        "cursor": cursor,
        "other_target": other_target,
        "other_collider_type": other_collider_type,
        "other_search_method": other_search_method,
        "contact_limit": contact_limit,
        "observe_contacts": observe_contacts,
    }
    if component_index is not None:
        params_dict["componentIndex"] = component_index
    if other_component_index is not None:
        params_dict["otherComponentIndex"] = other_component_index
    for key, val in param_map.items():
        if val is not None:
            params_dict[key] = val

    if reason := operation_input_error("manage_physics", action_lower, params_dict):
        return {"success": False, "message": reason}
    unity_instance = await get_unity_instance_from_context(ctx)
    result = await send_with_unity_instance(
        async_send_command_with_retry,
        unity_instance,
        capability_command("manage_physics"),
        params_dict,
    )
    return result if isinstance(result, dict) else {"success": False, "message": str(result)}

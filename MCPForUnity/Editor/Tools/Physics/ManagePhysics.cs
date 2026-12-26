using System;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Tools.Physics
{
    [McpForUnityTool("manage_physics", AutoRegister = false, Group = "legacy")]
    public static class ManagePhysics
    {
        private static bool Conflicting(JObject request, string key, string alias) =>
            request[key] != null && request[alias] != null && !JToken.DeepEquals(request[key], request[alias]);

        public static object HandleCommand(JObject @params)
        {
#if !MCP_FOR_UNITY_PHYSICS || !MCP_FOR_UNITY_PHYSICS2D
            return new ErrorResponse(OptionalUnityModules.PhysicsUnavailableReason, new { code = "module_unavailable" });
#else
            if (@params == null)
                return new ErrorResponse("Parameters cannot be null.");

            var p = new ToolParams(@params);
            string action = p.Get("action")?.ToLowerInvariant();

            if (Conflicting(@params, "search_method", "searchMethod"))
                return new ErrorResponse("Conflicting target search methods.");
            if (action == "add_joint" || action == "remove_joint" || action == "configure_joint" || action == "assign_physics_material")
            {
                bool material = action == "assign_physics_material";
                string key = material ? "collider_type" : "joint_type";
                string alias = material ? "colliderType" : "jointType";
                if (Conflicting(@params, key, alias) || Conflicting(@params, "component_index", "componentIndex"))
                    return new ErrorResponse("Conflicting component selectors.");
                var selector = @params[key] ?? @params[alias];
                if (
                    selector != null
                    && selector.Type != JTokenType.Null
                    && (selector.Type != JTokenType.String || string.IsNullOrWhiteSpace(selector.Value<string>()))
                )
                    return new ErrorResponse($"'{key}' must be a nonblank string when supplied.");
            }
            if (@params["dimension"] != null && (action == "remove_joint" || action == "configure_joint" || action == "assign_physics_material"))
                return new ErrorResponse($"{action} cannot select by dimension. Verify the target and omit dimension.");
            if (string.IsNullOrEmpty(action))
                return new ErrorResponse("'action' parameter is required.");

            var conflict = action switch
            {
                "set_collision_matrix" => p.RejectConflictingAliases("layer_a", "layer_b"),
                "assign_physics_material" => p.RejectConflictingAliases("material_path"),
                "add_joint" => p.RejectConflictingAliases("connected_body"),
                "apply_force" => p.RejectConflictingAliases(
                    "force_type",
                    "force_mode",
                    "explosion_force",
                    "explosion_position",
                    "explosion_radius",
                    "upwards_modifier"
                ),
                "simulate_step" => p.RejectConflictingAliases("step_size"),
                "shapecast" => p.RejectConflictingAliases("capsule_direction"),
                _ => null,
            };
            if (conflict != null)
                return conflict;

            try
            {
                switch (action)
                {
                    // --- Health check ---
                    case "ping":
                        return PhysicsSettingsOps.Ping(@params);

                    // --- Settings actions ---
                    case "get_settings":
                        return PhysicsSettingsOps.GetSettings(@params);
                    case "set_settings":
                        return PhysicsSettingsOps.SetSettings(@params);

                    // --- Collision matrix actions ---
                    case "get_collision_matrix":
                        return CollisionMatrixOps.GetCollisionMatrix(@params);
                    case "set_collision_matrix":
                        return CollisionMatrixOps.SetCollisionMatrix(@params);

                    // --- Physics material actions ---
                    case "create_physics_material":
                        return PhysicsMaterialOps.Create(@params);
                    case "configure_physics_material":
                        return PhysicsMaterialOps.Configure(@params);
                    case "assign_physics_material":
                        return PhysicsMaterialOps.Assign(@params);

                    // --- Joint actions ---
                    case "add_joint":
                        return JointOps.AddJoint(@params);
                    case "configure_joint":
                        return JointOps.ConfigureJoint(@params);
                    case "remove_joint":
                        return JointOps.RemoveJoint(@params);

                    // --- Query actions ---
                    case "raycast":
                        return PhysicsQueryOps.Raycast(@params);
                    case "raycast_all":
                        return PhysicsQueryOps.RaycastAll(@params);
                    case "linecast":
                        return PhysicsQueryOps.Linecast(@params);
                    case "shapecast":
                        return PhysicsQueryOps.Shapecast(@params);
                    case "overlap":
                        return PhysicsQueryOps.Overlap(@params);

                    // --- Force actions ---
                    case "apply_force":
                        return PhysicsForceOps.ApplyForce(@params);

                    // --- Rigidbody actions ---
                    case "get_rigidbody":
                        return PhysicsRigidbodyOps.GetRigidbody(@params);
                    case "configure_rigidbody":
                        return PhysicsRigidbodyOps.ConfigureRigidbody(@params);

                    // --- Validation ---
                    case "validate":
                        return PhysicsValidationOps.Validate(@params);
                    case "diagnose_pair":
                        return PhysicsPairDiagnostics.Diagnose(@params);

                    // --- Simulation ---
                    case "simulate_step":
                        return PhysicsSimulationOps.SimulateStep(@params);

                    default:
                        return new ErrorResponse(
                            $"Unknown action: '{action}'. Valid actions: ping, "
                                + "get_settings, set_settings, "
                                + "get_collision_matrix, set_collision_matrix, "
                                + "create_physics_material, configure_physics_material, assign_physics_material, "
                                + "add_joint, configure_joint, remove_joint, "
                                + "raycast, raycast_all, linecast, shapecast, overlap, "
                                + "apply_force, get_rigidbody, configure_rigidbody, validate, diagnose_pair, simulate_step."
                        );
                }
            }
            catch (Exception ex)
            {
                McpLog.Error($"[ManagePhysics] Action '{action}' failed: {ex}");
                return new ErrorResponse($"Error in action '{action}': {ex.Message}", new { stackTrace = ex.StackTrace });
            }
#endif
        }
    }
}

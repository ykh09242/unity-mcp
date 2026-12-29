#if MCP_FOR_UNITY_PHYSICS && MCP_FOR_UNITY_PHYSICS2D
using System;
using System.Collections.Generic;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Tools.Physics
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal static class PhysicsRigidbodyOps
    {
        private static string PropertyKey(string name) =>
            name.ToLowerInvariant().Replace("_", "") switch
            {
                "drag" => "lineardamping",
                "angulardrag" => "angulardamping",
                var key => key,
            };

        private static readonly HashSet<string> Valid3DKeys = new HashSet<string>
        {
            "mass",
            "lineardamping",
            "angulardamping",
            "usegravity",
            "iskinematic",
            "interpolation",
            "collisiondetectionmode",
            "constraints",
        };

        private static readonly HashSet<string> Valid2DKeys = new HashSet<string>
        {
            "mass",
            "gravityscale",
            "lineardamping",
            "angulardamping",
            "bodytype",
            "simulated",
            "collisiondetectionmode",
            "constraints",
        };

        public static object GetRigidbody(JObject @params)
        {
            var p = new ToolParams(@params);

            var targetToken = p.GetRaw("target");
            if (targetToken == null || string.IsNullOrEmpty(targetToken.ToString()))
                return new ErrorResponse("'target' parameter is required.");

            string searchMethod = p.Get("search_method");
            string dimensionParam = p.Get("dimension")?.ToLowerInvariant();

            var go = FindReportedTarget(targetToken, searchMethod);
            if (go == null)
                return new ErrorResponse($"GameObject not found: '{targetToken}'.");

            var rb = go.GetComponent<Rigidbody>();
            var rb2d = go.GetComponent<Rigidbody2D>();
            bool has3D = rb != null;
            bool has2D = rb2d != null;

            if (!has3D && !has2D)
                return new ErrorResponse($"No Rigidbody or Rigidbody2D found on '{go.name}'.");

            bool is2D;
            if (dimensionParam == "2d")
                is2D = true;
            else if (dimensionParam == "3d")
                is2D = false;
            else if (!string.IsNullOrEmpty(dimensionParam))
                return new ErrorResponse($"Invalid dimension: '{dimensionParam}'. Use '3d' or '2d'.");
            else
                is2D = has2D && !has3D;

            if (is2D)
                return GetRigidbody2D(go, rb2d);

            return GetRigidbody3D(go, rb);
        }

        private static object GetRigidbody3D(GameObject go, Rigidbody rb)
        {
            if (rb == null)
                return new ErrorResponse($"No Rigidbody found on '{go.name}'.");

            var data = new Dictionary<string, object>
            {
                ["target"] = go.name,
                ["instanceID"] = go.GetInstanceIDCompat(),
                ["dimension"] = "3d",
                ["mass"] = rb.mass,
#if UNITY_6000_0_OR_NEWER
                ["linearDamping"] = rb.linearDamping,
                ["angularDamping"] = rb.angularDamping,
#else
                ["linearDamping"] = rb.drag,
                ["angularDamping"] = rb.angularDrag,
#endif
                ["useGravity"] = rb.useGravity,
                ["isKinematic"] = rb.isKinematic,
                ["position"] = ToArray(rb.position),
                ["rotation"] = ToArray(rb.rotation),
#if UNITY_6000_0_OR_NEWER
                ["velocity"] = ToArray(rb.linearVelocity),
#else
                ["velocity"] = ToArray(rb.velocity),
#endif
                ["angularVelocity"] = ToArray(rb.angularVelocity),
                ["interpolation"] = rb.interpolation.ToString(),
                ["collisionDetectionMode"] = rb.collisionDetectionMode.ToString(),
                ["constraints"] = rb.constraints.ToString(),
                ["isSleeping"] = rb.IsSleeping(),
                ["centerOfMass"] = ToArray(rb.centerOfMass),
                ["maxAngularVelocity"] = rb.maxAngularVelocity,
            };
            if (PhysicsProperty.Read<float>(typeof(Rigidbody), rb, "maxLinearVelocity") is float maximum)
                data["maxLinearVelocity"] = maximum;

            return new
            {
                success = true,
                message = $"Retrieved Rigidbody state for '{go.name}'.",
                data,
            };
        }

        private static object GetRigidbody2D(GameObject go, Rigidbody2D rb2d)
        {
            if (rb2d == null)
                return new ErrorResponse($"No Rigidbody2D found on '{go.name}'.");

            var data = new Dictionary<string, object>
            {
                ["target"] = go.name,
                ["instanceID"] = go.GetInstanceIDCompat(),
                ["dimension"] = "2d",
                ["mass"] = rb2d.mass,
                ["gravityScale"] = rb2d.gravityScale,
#if UNITY_6000_0_OR_NEWER
                ["linearDamping"] = rb2d.linearDamping,
                ["angularDamping"] = rb2d.angularDamping,
#else
                ["linearDamping"] = rb2d.drag,
                ["angularDamping"] = rb2d.angularDrag,
#endif
                ["bodyType"] = rb2d.bodyType.ToString(),
                ["simulated"] = rb2d.simulated,
                ["position"] = ToArray(rb2d.position),
                ["rotation"] = rb2d.rotation,
#if UNITY_6000_0_OR_NEWER
                ["velocity"] = ToArray(rb2d.linearVelocity),
#else
                ["velocity"] = ToArray(rb2d.velocity),
#endif
                ["angularVelocity"] = rb2d.angularVelocity,
                ["collisionDetectionMode"] = rb2d.collisionDetectionMode.ToString(),
                ["constraints"] = rb2d.constraints.ToString(),
                ["isSleeping"] = rb2d.IsSleeping(),
                ["isAwake"] = rb2d.IsAwake(),
                ["centerOfMass"] = ToArray(rb2d.centerOfMass),
            };

            return new
            {
                success = true,
                message = $"Retrieved Rigidbody2D state for '{go.name}'.",
                data,
            };
        }

        private static float[] ToArray(Vector2 value) => new[] { value.x, value.y };

        private static float[] ToArray(Vector3 value) => new[] { value.x, value.y, value.z };

        private static float[] ToArray(Quaternion value) => new[] { value.x, value.y, value.z, value.w };

        public static object ConfigureRigidbody(JObject @params)
        {
            var p = new ToolParams(@params);

            var targetToken = p.GetRaw("target");
            if (targetToken == null || string.IsNullOrEmpty(targetToken.ToString()))
                return new ErrorResponse("'target' parameter is required.");

            var properties = p.GetRaw("properties") as JObject;
            if (properties == null || properties.Count == 0)
                return new ErrorResponse("'properties' parameter is required and must be a non-empty object.");
            if (PhysicsValidationOps.RejectNullValues(properties) is ErrorResponse error)
                return error;
            if (ToolParams.RejectDuplicateWrites(properties.Properties(), PropertyKey) is ErrorResponse duplicate)
                return duplicate;

            string searchMethod = p.Get("search_method");
            string dimensionParam = p.Get("dimension")?.ToLowerInvariant();

            var selectionError = GameObjectLookup.ResolveMutationTarget(targetToken, searchMethod, includeInactive: false, out var go);
            if (selectionError != null)
                return selectionError;

            bool has3D = go.GetComponent<Rigidbody>() != null;
            bool has2D = go.GetComponent<Rigidbody2D>() != null;
            bool is2D;

            if (dimensionParam == "2d")
                is2D = true;
            else if (dimensionParam == "3d")
                is2D = false;
            else if (!string.IsNullOrEmpty(dimensionParam))
                return new ErrorResponse($"Invalid dimension: '{dimensionParam}'. Use '3d' or '2d'.");
            else
                is2D = has2D && !has3D;

            if (is2D)
                return ConfigureRigidbody2D(go, properties);

            return ConfigureRigidbody3D(go, properties);
        }

        internal static GameObject FindReportedTarget(JToken target, string searchMethod)
        {
            if (!string.IsNullOrEmpty(searchMethod) || target.Type != JTokenType.String)
                return GameObjectLookup.FindMutationTarget(target, searchMethod);
            // Historical string IDs may fall back to a unique literal name if the ID is absent.
            if (int.TryParse(target.ToString(), out int id) && GameObjectLookup.FindById(id) is GameObject exact)
                return GameObjectLookup.EligibleSceneObject(exact, includeInactive: false);
            return GameObjectLookup.FindMutationTarget(target, "by_name");
        }

        private static object ConfigureRigidbody3D(GameObject go, JObject properties)
        {
            if (!go.TryGetComponent(out Rigidbody rb))
                return new ErrorResponse($"No Rigidbody found on '{go.name}'.");

            // Validate all keys before applying any changes
            var unknown = new List<string>();
            foreach (var prop in properties.Properties())
            {
                string key = PropertyKey(prop.Name);
                if (!Valid3DKeys.Contains(key))
                    unknown.Add(prop.Name);
            }
            if (unknown.Count > 0)
                return new ErrorResponse($"Unknown Rigidbody property(ies): {string.Join(", ", unknown)}.");

            var changes = new List<Action>();

            var changed = new List<string>();

            foreach (var prop in properties.Properties())
            {
                string key = PropertyKey(prop.Name);
                switch (key)
                {
                    case "mass":
                        var newMass = prop.Value.ReadScalar<float>();
                        changes.Add(() => rb.mass = newMass);
                        changed.Add("mass");
                        break;
                    case "lineardamping":
#if UNITY_6000_0_OR_NEWER
                        var newLinearDamping = prop.Value.ReadScalar<float>();
                        changes.Add(() => rb.linearDamping = newLinearDamping);
#else
                        var newDrag = prop.Value.ReadScalar<float>();
                        changes.Add(() => rb.drag = newDrag);
#endif
                        changed.Add("linearDamping");
                        break;
                    case "angulardamping":
#if UNITY_6000_0_OR_NEWER
                        var newAngularDamping = prop.Value.ReadScalar<float>();
                        changes.Add(() => rb.angularDamping = newAngularDamping);
#else
                        var newAngularDrag = prop.Value.ReadScalar<float>();
                        changes.Add(() => rb.angularDrag = newAngularDrag);
#endif
                        changed.Add("angularDamping");
                        break;
                    case "usegravity":
                        var newUseGravity = prop.Value.ReadScalar<bool>();
                        changes.Add(() => rb.useGravity = newUseGravity);
                        changed.Add("useGravity");
                        break;
                    case "iskinematic":
                        var newIsKinematic = prop.Value.ReadScalar<bool>();
                        changes.Add(() => rb.isKinematic = newIsKinematic);
                        changed.Add("isKinematic");
                        break;
                    case "interpolation":
                    {
                        string val = prop.Value.ToString();
                        if (Enum.TryParse<RigidbodyInterpolation>(val, true, out var interp))
                        {
                            changes.Add(() => rb.interpolation = interp);
                            changed.Add("interpolation");
                        }
                        else
                        {
                            return new ErrorResponse($"Invalid interpolation value: '{val}'. Valid: None, Interpolate, Extrapolate.");
                        }
                        break;
                    }
                    case "collisiondetectionmode":
                    {
                        string val = prop.Value.ToString();
                        if (Enum.TryParse<CollisionDetectionMode>(val, true, out var mode))
                        {
                            changes.Add(() => rb.collisionDetectionMode = mode);
                            changed.Add("collisionDetectionMode");
                        }
                        else
                        {
                            return new ErrorResponse(
                                $"Invalid collisionDetectionMode: '{val}'. Valid: Discrete, Continuous, ContinuousDynamic, ContinuousSpeculative."
                            );
                        }
                        break;
                    }
                    case "constraints":
                    {
                        var token = prop.Value;
                        if (token.Type == JTokenType.Integer)
                        {
                            var newConstraints = (RigidbodyConstraints)token.ReadScalar<int>();
                            changes.Add(() => rb.constraints = newConstraints);
                            changed.Add("constraints");
                        }
                        else
                        {
                            string val = token.ToString();
                            if (Enum.TryParse<RigidbodyConstraints>(val, true, out var c))
                            {
                                changes.Add(() => rb.constraints = c);
                                changed.Add("constraints");
                            }
                            else
                            {
                                return new ErrorResponse(
                                    $"Invalid constraints value: '{val}'. Use enum name (e.g. 'FreezePositionX, FreezeRotationY') or int flags."
                                );
                            }
                        }
                        break;
                    }
                }
            }

            Undo.RecordObject(rb, "Configure Rigidbody");
            foreach (var change in changes)
                change();
            if (PrefabUtility.IsPartOfPrefabInstance(rb))
                PrefabUtility.RecordPrefabInstancePropertyModifications(rb);
            EditorUtility.SetDirty(rb);

            return new
            {
                success = true,
                message = $"Configured Rigidbody on '{go.name}': {string.Join(", ", changed)}.",
                data = new
                {
                    target = go.name,
                    dimension = "3d",
                    changed,
                    verification = PhysicsValidationOps.Observe(rb, properties),
                },
            };
        }

        private static object ConfigureRigidbody2D(GameObject go, JObject properties)
        {
            if (!go.TryGetComponent(out Rigidbody2D rb2d))
                return new ErrorResponse($"No Rigidbody2D found on '{go.name}'.");

            // Validate all keys before applying any changes
            var unknown = new List<string>();
            foreach (var prop in properties.Properties())
            {
                string key = PropertyKey(prop.Name);
                if (!Valid2DKeys.Contains(key))
                    unknown.Add(prop.Name);
            }
            if (unknown.Count > 0)
                return new ErrorResponse($"Unknown Rigidbody2D property(ies): {string.Join(", ", unknown)}.");

            var changes = new List<Action>();

            var changed = new List<string>();

            foreach (var prop in properties.Properties())
            {
                string key = PropertyKey(prop.Name);
                switch (key)
                {
                    case "mass":
                        var newMass = prop.Value.ReadScalar<float>();
                        changes.Add(() => rb2d.mass = newMass);
                        changed.Add("mass");
                        break;
                    case "gravityscale":
                        var newGravityScale = prop.Value.ReadScalar<float>();
                        changes.Add(() => rb2d.gravityScale = newGravityScale);
                        changed.Add("gravityScale");
                        break;
                    case "lineardamping":
#if UNITY_6000_0_OR_NEWER
                        var newLinearDamping = prop.Value.ReadScalar<float>();
                        changes.Add(() => rb2d.linearDamping = newLinearDamping);
#else
                        var newDrag = prop.Value.ReadScalar<float>();
                        changes.Add(() => rb2d.drag = newDrag);
#endif
                        changed.Add("linearDamping");
                        break;
                    case "angulardamping":
#if UNITY_6000_0_OR_NEWER
                        var newAngularDamping = prop.Value.ReadScalar<float>();
                        changes.Add(() => rb2d.angularDamping = newAngularDamping);
#else
                        var newAngularDrag = prop.Value.ReadScalar<float>();
                        changes.Add(() => rb2d.angularDrag = newAngularDrag);
#endif
                        changed.Add("angularDamping");
                        break;
                    case "bodytype":
                    {
                        string val = prop.Value.ToString();
                        if (Enum.TryParse<RigidbodyType2D>(val, true, out var bt))
                        {
                            changes.Add(() => rb2d.bodyType = bt);
                            changed.Add("bodyType");
                        }
                        else
                        {
                            return new ErrorResponse($"Invalid bodyType: '{val}'. Valid: Dynamic, Kinematic, Static.");
                        }
                        break;
                    }
                    case "simulated":
                        var newSimulated = prop.Value.ReadScalar<bool>();
                        changes.Add(() => rb2d.simulated = newSimulated);
                        changed.Add("simulated");
                        break;
                    case "collisiondetectionmode":
                    {
                        string val = prop.Value.ToString();
                        if (Enum.TryParse<CollisionDetectionMode2D>(val, true, out var mode))
                        {
                            changes.Add(() => rb2d.collisionDetectionMode = mode);
                            changed.Add("collisionDetectionMode");
                        }
                        else
                        {
                            return new ErrorResponse($"Invalid collisionDetectionMode: '{val}'. Valid: Discrete, Continuous.");
                        }
                        break;
                    }
                    case "constraints":
                    {
                        var token = prop.Value;
                        if (token.Type == JTokenType.Integer)
                        {
                            var newConstraints = (RigidbodyConstraints2D)token.ReadScalar<int>();
                            changes.Add(() => rb2d.constraints = newConstraints);
                            changed.Add("constraints");
                        }
                        else
                        {
                            string val = token.ToString();
                            if (Enum.TryParse<RigidbodyConstraints2D>(val, true, out var c))
                            {
                                changes.Add(() => rb2d.constraints = c);
                                changed.Add("constraints");
                            }
                            else
                            {
                                return new ErrorResponse(
                                    $"Invalid constraints value: '{val}'. Use enum name (e.g. 'FreezePositionX, FreezeRotation') or int flags."
                                );
                            }
                        }
                        break;
                    }
                }
            }

            Undo.RecordObject(rb2d, "Configure Rigidbody2D");
            foreach (var change in changes)
                change();
            if (PrefabUtility.IsPartOfPrefabInstance(rb2d))
                PrefabUtility.RecordPrefabInstancePropertyModifications(rb2d);
            EditorUtility.SetDirty(rb2d);

            return new
            {
                success = true,
                message = $"Configured Rigidbody2D on '{go.name}': {string.Join(", ", changed)}.",
                data = new
                {
                    target = go.name,
                    dimension = "2d",
                    changed,
                    verification = PhysicsValidationOps.Observe(rb2d, properties),
                },
            };
        }
    }
}

#endif

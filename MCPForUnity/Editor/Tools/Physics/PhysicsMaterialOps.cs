#if MCP_FOR_UNITY_PHYSICS && MCP_FOR_UNITY_PHYSICS2D
using System;
using System.Collections.Generic;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
#if UNITY_6000_0_OR_NEWER
using Material3D = UnityEngine.PhysicsMaterial;
using Combine3D = UnityEngine.PhysicsMaterialCombine;
#else
using Material3D = UnityEngine.PhysicMaterial;
using Combine3D = UnityEngine.PhysicMaterialCombine;
#endif

namespace MCPForUnity.Editor.Tools.Physics
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal static class PhysicsMaterialOps
    {
        public static object Create(JObject @params)
        {
            var p = new ToolParams(@params);
            string dimension = (p.Get("dimension") ?? "3d").ToLowerInvariant();

            var nameResult = p.GetRequired("name");
            var nameErr = nameResult.GetOrError(out string name);
            if (nameErr != null)
                return nameErr;

            string folder = p.Get("path") ?? "Assets/Physics Materials";
            folder = AssetPathUtility.GetContainedAssetPath(folder);
            if (string.IsNullOrEmpty(folder))
                return new ErrorResponse("Invalid folder path.");

            if (dimension != "3d" && dimension != "2d")
                return new ErrorResponse($"Invalid dimension: '{dimension}'. Use '3d' or '2d'.");

            if (p.RejectConflictingAliases("dynamic_friction", "static_friction", "friction_combine", "bounce_combine") is ErrorResponse conflict)
                return conflict;
            var ignored =
                dimension == "2d"
                    ? p.RefuseIgnored("2D create_physics_material", "dynamic_friction", "static_friction", "friction_combine", "bounce_combine", "properties")
                    : p.RefuseIgnored("3D create_physics_material", "friction", "properties");
            if (ignored != null)
                return ignored;

            AssetPathUtility.GetFullAssetPath($"{folder}/{name}" + (dimension == "2d" ? ".physicsMaterial2D" : ".physicMaterial"));

            if (dimension == "2d")
                return Create2D(name, folder, p);

            return Create3D(name, folder, p);
        }

        public static object Configure(JObject @params)
        {
            var p = new ToolParams(@params);
            string dimension = (p.Get("dimension") ?? "3d").ToLowerInvariant();

            var pathResult = p.GetRequired("path");
            var pathErr = pathResult.GetOrError(out string path);
            if (pathErr != null)
                return pathErr;

            path = AssetPathUtility.GetContainedAssetPath(path);
            if (string.IsNullOrEmpty(path))
                return new ErrorResponse("Invalid asset path.");

            var ignored = p.RefuseIgnored(
                "configure_physics_material",
                "friction",
                "dynamic_friction",
                "static_friction",
                "bounciness",
                "friction_combine",
                "bounce_combine"
            );
            if (ignored != null)
                return ignored;

            var properties = p.GetRaw("properties") as JObject;
            if (properties == null || properties.Count == 0)
                return new ErrorResponse("'properties' parameter is required and must be a non-empty object.");

            if (dimension != "3d" && dimension != "2d")
                return new ErrorResponse($"Invalid dimension: '{dimension}'. Use '3d' or '2d'.");

            if (ToolParams.RejectDuplicateWrites(properties.Properties(), PropertyKey) is ErrorResponse duplicate)
                return duplicate;

            if (dimension == "2d")
                return Configure2D(path, properties);

            return Configure3D(path, properties);
        }

        public static object Assign(JObject @params)
        {
            var p = new ToolParams(@params);

            var targetToken = p.GetRaw("target");
            if (targetToken == null || string.IsNullOrEmpty(targetToken.ToString()))
                return new ErrorResponse("'target' parameter is required.");

            var matPathResult = p.GetRequired("material_path");
            var matPathErr = matPathResult.GetOrError(out string materialPath);
            if (matPathErr != null)
                return matPathErr;

            materialPath = AssetPathUtility.GetAssetReferencePath(materialPath, allowPackages: true);
            if (string.IsNullOrEmpty(materialPath))
                return new ErrorResponse("Invalid material path.");

            string searchMethod = p.Get("search_method");
            string colliderType = p.Get("collider_type");
            int? componentIndex = ParamCoercion.CoerceIntNullable(p.GetRaw("componentIndex") ?? p.GetRaw("component_index"));

            var selectionError = GameObjectLookup.ResolveMutationTarget(targetToken, searchMethod, includeInactive: false, out var go);
            if (selectionError != null)
                return selectionError;

            // Try to load as 3D physics material first
#if UNITY_6000_0_OR_NEWER
            var mat3D = AssetDatabase.LoadAssetAtPath<PhysicsMaterial>(materialPath);
#else
            var mat3D = AssetDatabase.LoadAssetAtPath<PhysicMaterial>(materialPath);
#endif
            var mat2D = AssetDatabase.LoadAssetAtPath<PhysicsMaterial2D>(materialPath);

            if (mat3D == null && mat2D == null)
                return new ErrorResponse($"No physics material found at path: '{materialPath}'.");

            // Try 3D colliders first
            if (mat3D != null)
            {
                var collider3D = FindCollider3D(go, colliderType, componentIndex);
                if (collider3D != null)
                {
                    Undo.RecordObject(collider3D, "Assign Physics Material");
                    collider3D.sharedMaterial = mat3D;
                    if (PrefabUtility.IsPartOfPrefabInstance(collider3D))
                        PrefabUtility.RecordPrefabInstancePropertyModifications(collider3D);
                    EditorUtility.SetDirty(collider3D);
                    return new
                    {
                        success = true,
                        message = $"Assigned 3D physics material to {collider3D.GetType().Name} on '{go.name}'.",
                        data = new
                        {
                            gameObject = go.name,
                            collider = collider3D.GetType().Name,
                            materialPath,
                            verification = PhysicsValidationOps.Observe(
                                collider3D,
                                new JObject { ["m_Material"] = new JObject { ["instanceID"] = mat3D.GetInstanceIDCompat() } }
                            ),
                        },
                    };
                }
                if (componentIndex.HasValue)
                {
                    var type3D = !string.IsNullOrEmpty(colliderType) ? UnityTypeResolver.ResolveComponent(colliderType) : typeof(Collider);
                    if (type3D != null && typeof(Collider).IsAssignableFrom(type3D))
                    {
                        int count3D = go.GetComponents(type3D).Length;
                        return new ErrorResponse(
                            $"component_index {componentIndex.Value} out of range. Found {count3D} '{type3D.Name}' collider(s) on '{go.name}'."
                        );
                    }
                    else if (!string.IsNullOrEmpty(colliderType))
                    {
                        return new ErrorResponse($"Unknown or invalid 3D collider type: '{colliderType}'.");
                    }
                }
            }

            // Try 2D colliders
            if (mat2D != null)
            {
                var collider2D = FindCollider2D(go, colliderType, componentIndex);
                if (collider2D != null)
                {
                    Undo.RecordObject(collider2D, "Assign Physics Material 2D");
                    collider2D.sharedMaterial = mat2D;
                    if (PrefabUtility.IsPartOfPrefabInstance(collider2D))
                        PrefabUtility.RecordPrefabInstancePropertyModifications(collider2D);
                    EditorUtility.SetDirty(collider2D);
                    return new
                    {
                        success = true,
                        message = $"Assigned 2D physics material to {collider2D.GetType().Name} on '{go.name}'.",
                        data = new
                        {
                            gameObject = go.name,
                            collider = collider2D.GetType().Name,
                            materialPath,
                            verification = PhysicsValidationOps.Observe(
                                collider2D,
                                new JObject { ["m_Material"] = new JObject { ["instanceID"] = mat2D.GetInstanceIDCompat() } }
                            ),
                        },
                    };
                }
                if (componentIndex.HasValue)
                {
                    var type2D = !string.IsNullOrEmpty(colliderType) ? UnityTypeResolver.ResolveComponent(colliderType) : typeof(Collider2D);
                    if (type2D != null && typeof(Collider2D).IsAssignableFrom(type2D))
                    {
                        int count2D = go.GetComponents(type2D).Length;
                        return new ErrorResponse(
                            $"component_index {componentIndex.Value} out of range. Found {count2D} '{type2D.Name}' collider(s) on '{go.name}'."
                        );
                    }
                    else if (!string.IsNullOrEmpty(colliderType))
                    {
                        return new ErrorResponse($"Unknown or invalid 2D collider type: '{colliderType}'.");
                    }
                }
            }

            return new ErrorResponse($"No suitable collider found on '{go.name}'.");
        }

        // =====================================================================
        // Create helpers
        // =====================================================================

        private static bool TryCombine(JToken token, out Combine3D value)
        {
            value = default;
            if (token?.Type != JTokenType.String && token?.Type != JTokenType.Integer && token?.Type != JTokenType.Float)
                return false;
            var text = token.ToString();
            return !text.Contains(",") && Enum.TryParse(text, true, out value) && Enum.IsDefined(typeof(Combine3D), value);
        }

        private static bool OptionalCombine(ToolParams parameters, string field, out Combine3D? value)
        {
            value = null;
            var token = parameters.GetRaw(field);
            if (token == null || token.Type == JTokenType.Null)
                return true;
            if (!TryCombine(token, out var mode))
                return false;
            value = mode;
            return true;
        }

        private static ErrorResponse InvalidCombine(string field) =>
            new ErrorResponse($"Invalid {field} value. Valid values: Average, Minimum, Maximum, Multiply.");

        private static ErrorResponse InvalidFloat(string field) => new ErrorResponse($"'{field}' must be a finite float.");

        private static object Create3D(string name, string folder, ToolParams p)
        {
            if (!PhysicsValidationOps.OptionalFloat(p, "dynamic_friction", 0.6f, out float dynamicFriction))
                return InvalidFloat("dynamic_friction");
            if (!PhysicsValidationOps.OptionalFloat(p, "static_friction", 0.6f, out float staticFriction))
                return InvalidFloat("static_friction");
            if (!PhysicsValidationOps.OptionalFloat(p, "bounciness", 0f, out float bounciness))
                return InvalidFloat("bounciness");
            if (!OptionalCombine(p, "friction_combine", out var frictionCombine))
                return InvalidCombine("friction_combine");
            if (!OptionalCombine(p, "bounce_combine", out var bounceCombine))
                return InvalidCombine("bounce_combine");

            string assetPath = AssetPathUtility.GetContainedAssetPath($"{folder}/{name}.physicMaterial");

            if (AssetPathUtility.IsAssetDestinationOccupied(assetPath))
                return new ErrorResponse($"A physics material already exists at '{assetPath}'. Use configure_physics_material to modify it.");

            using var folders = new AssetFolderScope();
            try
            {
                folders.EnsureFolder(folder);
            }
            catch (System.IO.IOException ex)
            {
                return new ErrorResponse(ex.Message);
            }

            var mat = new Material3D(name)
            {
                dynamicFriction = dynamicFriction,
                staticFriction = staticFriction,
                bounciness = bounciness,
            };
            if (frictionCombine.HasValue)
                mat.frictionCombine = frictionCombine.Value;
            if (bounceCombine.HasValue)
                mat.bounceCombine = bounceCombine.Value;

            try
            {
                if (AssetPathUtility.IsAssetDestinationOccupied(assetPath))
                    return new ErrorResponse($"Destination '{assetPath}' became occupied.");
                AssetDatabase.CreateAsset(mat, assetPath);
                if (!EditorUtility.IsPersistent(mat))
                    return new ErrorResponse($"Failed to create physics material at '{assetPath}'.");
                AssetDatabase.SaveAssetIfDirty(mat);
                folders.Complete();

                return new
                {
                    success = true,
                    message = $"Created 3D physics material '{name}' at '{assetPath}'.",
                    data = new
                    {
                        path = assetPath,
                        dimension = "3d",
                        dynamicFriction,
                        staticFriction,
                        verification = PhysicsValidationOps.ObserveAsset(
                            mat,
                            new[] { "dynamicFriction", "staticFriction", "bounciness", "frictionCombine", "bounceCombine" }
                        ),
                        bounciness,
                        frictionCombine = mat.frictionCombine.ToString(),
                        bounceCombine = mat.bounceCombine.ToString(),
                    },
                };
            }
            finally
            {
                if (!EditorUtility.IsPersistent(mat))
                    UnityEngine.Object.DestroyImmediate(mat);
            }
        }

        private static object Create2D(string name, string folder, ToolParams p)
        {
            if (!PhysicsValidationOps.OptionalFloat(p, "friction", 0.4f, out float friction))
                return InvalidFloat("friction");
            if (!PhysicsValidationOps.OptionalFloat(p, "bounciness", 0f, out float bounciness))
                return InvalidFloat("bounciness");

            string assetPath = AssetPathUtility.GetContainedAssetPath($"{folder}/{name}.physicsMaterial2D");

            if (AssetPathUtility.IsAssetDestinationOccupied(assetPath))
                return new ErrorResponse($"A 2D physics material already exists at '{assetPath}'. Use configure_physics_material to modify it.");

            using var folders = new AssetFolderScope();
            try
            {
                folders.EnsureFolder(folder);
            }
            catch (System.IO.IOException ex)
            {
                return new ErrorResponse(ex.Message);
            }

            var mat = new PhysicsMaterial2D(name) { friction = friction, bounciness = bounciness };

            try
            {
                if (AssetPathUtility.IsAssetDestinationOccupied(assetPath))
                    return new ErrorResponse($"Destination '{assetPath}' became occupied.");
                AssetDatabase.CreateAsset(mat, assetPath);
                if (!EditorUtility.IsPersistent(mat))
                    return new ErrorResponse($"Failed to create 2D physics material at '{assetPath}'.");
                AssetDatabase.SaveAssetIfDirty(mat);
                folders.Complete();

                return new
                {
                    success = true,
                    message = $"Created 2D physics material '{name}' at '{assetPath}'.",
                    data = new
                    {
                        path = assetPath,
                        dimension = "2d",
                        friction,
                        bounciness,
                        verification = PhysicsValidationOps.ObserveAsset(mat, new[] { "friction", "bounciness" }),
                    },
                };
            }
            finally
            {
                if (!EditorUtility.IsPersistent(mat))
                    UnityEngine.Object.DestroyImmediate(mat);
            }
        }

        // =====================================================================
        // Configure helpers
        // =====================================================================

        private static string PropertyKey(string name) => name.ToLowerInvariant().Replace("_", "");

        private static readonly HashSet<string> Valid3DMatKeys = new HashSet<string>
        {
            "dynamicfriction",
            "staticfriction",
            "bounciness",
            "frictioncombine",
            "bouncecombine",
        };

        private static object Configure3D(string path, JObject properties)
        {
            // Validate all keys before applying any changes
            var unknown = new List<string>();
            foreach (var prop in properties.Properties())
            {
                string key = PropertyKey(prop.Name);
                if (!Valid3DMatKeys.Contains(key))
                    unknown.Add(prop.Name);
            }
            if (unknown.Count > 0)
                return new ErrorResponse($"Unknown 3D physics material property(ies): {string.Join(", ", unknown)}.");

#if UNITY_6000_0_OR_NEWER
            var mat = AssetDatabase.LoadAssetAtPath<PhysicsMaterial>(path);
#else
            var mat = AssetDatabase.LoadAssetAtPath<PhysicMaterial>(path);
#endif
            if (mat == null)
                return new ErrorResponse($"No 3D physics material found at: '{path}'.");

            var changed = new List<string>();
            var setters = new List<Action>();
            foreach (var prop in properties.Properties())
            {
                string key = PropertyKey(prop.Name);
                switch (key)
                {
                    case "dynamicfriction":
                        if (!PhysicsValidationOps.TryReadFloat(prop.Value, out float dynamicFriction))
                            return InvalidFloat(prop.Name);
                        setters.Add(() => mat.dynamicFriction = dynamicFriction);
                        changed.Add("dynamicFriction");
                        break;
                    case "staticfriction":
                        if (!PhysicsValidationOps.TryReadFloat(prop.Value, out float staticFriction))
                            return InvalidFloat(prop.Name);
                        setters.Add(() => mat.staticFriction = staticFriction);
                        changed.Add("staticFriction");
                        break;
                    case "bounciness":
                        if (!PhysicsValidationOps.TryReadFloat(prop.Value, out float bounciness))
                            return InvalidFloat(prop.Name);
                        setters.Add(() => mat.bounciness = bounciness);
                        changed.Add("bounciness");
                        break;
                    case "frictioncombine":
                    {
                        if (!TryCombine(prop.Value, out var fc))
                            return InvalidCombine("friction_combine");
                        setters.Add(() => mat.frictionCombine = fc);
                        changed.Add("frictionCombine");
                        break;
                    }
                    case "bouncecombine":
                    {
                        if (!TryCombine(prop.Value, out var bc))
                            return InvalidCombine("bounce_combine");
                        setters.Add(() => mat.bounceCombine = bc);
                        changed.Add("bounceCombine");
                        break;
                    }
                }
            }

            if (AssetPathUtility.PendingAssetEdits(mat) is string pending)
                return new ErrorResponse(pending);
            Undo.RecordObject(mat, "Configure Physics Material");
            foreach (var setter in setters)
                setter();
            EditorUtility.SetDirty(mat);
            AssetDatabase.SaveAssetIfDirty(mat);

            return new
            {
                success = true,
                message = $"Updated {changed.Count} property(ies) on 3D physics material at '{path}'.",
                data = new
                {
                    path,
                    changed,
                    verification = PhysicsValidationOps.ObserveAsset(mat, changed),
                },
            };
        }

        private static readonly HashSet<string> Valid2DMatKeys = new HashSet<string> { "friction", "bounciness" };

        private static object Configure2D(string path, JObject properties)
        {
            // Validate all keys before applying any changes
            var unknown = new List<string>();
            foreach (var prop in properties.Properties())
            {
                string key = PropertyKey(prop.Name);
                if (!Valid2DMatKeys.Contains(key))
                    unknown.Add(prop.Name);
            }
            if (unknown.Count > 0)
                return new ErrorResponse($"Unknown 2D physics material property(ies): {string.Join(", ", unknown)}.");

            var mat = AssetDatabase.LoadAssetAtPath<PhysicsMaterial2D>(path);
            if (mat == null)
                return new ErrorResponse($"No 2D physics material found at: '{path}'.");

            var changed = new List<string>();
            var setters = new List<Action>();
            foreach (var prop in properties.Properties())
            {
                string key = PropertyKey(prop.Name);
                switch (key)
                {
                    case "friction":
                        if (!PhysicsValidationOps.TryReadFloat(prop.Value, out float friction))
                            return InvalidFloat(prop.Name);
                        setters.Add(() => mat.friction = friction);
                        changed.Add("friction");
                        break;
                    case "bounciness":
                        if (!PhysicsValidationOps.TryReadFloat(prop.Value, out float bounciness))
                            return InvalidFloat(prop.Name);
                        setters.Add(() => mat.bounciness = bounciness);
                        changed.Add("bounciness");
                        break;
                }
            }

            if (AssetPathUtility.PendingAssetEdits(mat) is string pending)
                return new ErrorResponse(pending);
            Undo.RecordObject(mat, "Configure Physics Material 2D");
            foreach (var setter in setters)
                setter();
            EditorUtility.SetDirty(mat);
            AssetDatabase.SaveAssetIfDirty(mat);

            return new
            {
                success = true,
                message = $"Updated {changed.Count} property(ies) on 2D physics material at '{path}'.",
                data = new
                {
                    path,
                    changed,
                    verification = PhysicsValidationOps.ObserveAsset(mat, changed),
                },
            };
        }

        // =====================================================================
        // Assign helpers
        // =====================================================================

        private static Collider FindCollider3D(GameObject go, string colliderType, int? index = null)
        {
            if (!string.IsNullOrEmpty(colliderType))
            {
                var type = UnityTypeResolver.ResolveComponent(colliderType);
                if (type != null && typeof(Collider).IsAssignableFrom(type))
                {
                    if (index.HasValue)
                    {
                        var components = go.GetComponents(type);
                        if (index.Value < 0 || index.Value >= components.Length)
                            return null;
                        return components[index.Value] as Collider;
                    }
                    return go.GetComponent(type) as Collider;
                }
                return null;
            }

            if (index.HasValue)
            {
                var colliders = go.GetComponents<Collider>();
                if (index.Value < 0 || index.Value >= colliders.Length)
                    return null;
                return colliders[index.Value];
            }

            return go.GetComponent<Collider>();
        }

        private static Collider2D FindCollider2D(GameObject go, string colliderType, int? index = null)
        {
            if (!string.IsNullOrEmpty(colliderType))
            {
                var type = UnityTypeResolver.ResolveComponent(colliderType);
                if (type != null && typeof(Collider2D).IsAssignableFrom(type))
                {
                    if (index.HasValue)
                    {
                        var components = go.GetComponents(type);
                        if (index.Value < 0 || index.Value >= components.Length)
                            return null;
                        return components[index.Value] as Collider2D;
                    }
                    return go.GetComponent(type) as Collider2D;
                }
                return null;
            }

            if (index.HasValue)
            {
                var colliders = go.GetComponents<Collider2D>();
                if (index.Value < 0 || index.Value >= colliders.Length)
                    return null;
                return colliders[index.Value];
            }

            return go.GetComponent<Collider2D>();
        }
    }
}

#endif

using System;
using MCPForUnity.Editor.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Helpers
{
    /// <summary>
    /// Resolves Unity Objects by instruction (handles GameObjects, Components, Assets).
    /// Extracted from ManageGameObject to eliminate cross-tool dependencies.
    /// </summary>
    public static class ObjectResolver
    {
        /// <summary>
        /// Resolves any Unity Object by instruction.
        /// </summary>
        /// <typeparam name="T">The type of Unity Object to resolve</typeparam>
        /// <param name="instruction">JObject with "find" (required), "method" (optional), "component" (optional)</param>
        /// <returns>The resolved object, or null if not found</returns>
        public static T Resolve<T>(JObject instruction)
            where T : UnityEngine.Object
        {
            return Resolve(instruction, typeof(T)) as T;
        }

        /// <summary>
        /// Resolves any Unity Object by instruction.
        /// </summary>
        /// <param name="instruction">JObject with "find" (required), "method" (optional), "component" (optional)</param>
        /// <param name="targetType">The type of Unity Object to resolve</param>
        /// <returns>The resolved object, or null if not found</returns>
        public static UnityEngine.Object Resolve(JObject instruction, Type targetType)
        {
            if (instruction == null)
                return null;

            string findTerm = instruction["find"]?.ToString();
            string method = instruction["method"]?.ToString();
            string componentName = instruction["component"]?.ToString();

            if (string.IsNullOrEmpty(findTerm))
            {
                McpLog.Warn("[ObjectResolver] Find instruction missing 'find' term.");
                return null;
            }

            // --- Asset Search ---
            // Normalize path separators before checking asset paths
            string normalizedPath = AssetPathUtility.NormalizeSeparators(findTerm);

            // If the target is an asset type, try AssetDatabase first
            if (IsAssetType(targetType) || (typeof(GameObject).IsAssignableFrom(targetType) && normalizedPath.StartsWith("Assets/")))
            {
                return LoadAssetReference(normalizedPath, targetType, out _);
            }

            // --- Scene Object Search ---
            GameObject foundGo = ResolveGameObject(new JValue(findTerm), method);

            if (foundGo == null)
            {
                return null;
            }

            // Get the target object/component from the found GameObject
            if (targetType == typeof(GameObject))
            {
                return foundGo;
            }
            else if (typeof(Component).IsAssignableFrom(targetType))
            {
                Type componentToGetType = targetType;
                if (!string.IsNullOrEmpty(componentName))
                {
                    Type specificCompType = GameObjectLookup.FindComponentType(componentName);
                    if (specificCompType != null && typeof(Component).IsAssignableFrom(specificCompType))
                    {
                        componentToGetType = specificCompType;
                    }
                    else
                    {
                        McpLog.Warn($"[ObjectResolver] Could not find component type '{componentName}'. Falling back to target type '{targetType.Name}'.");
                    }
                }

                if (foundGo.TryGetComponent(componentToGetType, out Component foundComp))
                {
                    if (targetType.IsInstanceOfType(foundComp))
                        return foundComp;
                    McpLog.Warn($"[ObjectResolver] Component '{foundComp.GetType().Name}' cannot be returned as '{targetType.Name}'.");
                    return null;
                }
                McpLog.Warn($"[ObjectResolver] Found GameObject '{foundGo.name}' but could not find component of type '{componentToGetType.Name}'.");
                return null;
            }
            else
            {
                McpLog.Warn($"[ObjectResolver] Find instruction handling not implemented for target type: {targetType.Name}");
                return null;
            }
        }

        /// <summary>
        /// Convenience method to resolve a GameObject.
        /// </summary>
        public static GameObject ResolveGameObject(JToken target, string searchMethod = null)
        {
            if (target == null)
                return null;

            // If target is a simple value, use GameObjectLookup directly
            if (target.Type != JTokenType.Object)
            {
                if (string.IsNullOrEmpty(searchMethod) || string.Equals(searchMethod, "by_id_or_name_or_path", StringComparison.OrdinalIgnoreCase))
                {
                    string findTerm = target.ToString();
                    searchMethod =
                        int.TryParse(findTerm, out _) ? "by_id"
                        : findTerm.Contains("/") ? "by_path"
                        : "by_name";
                }
                GameObject resolved = GameObjectLookup.FindByTarget(target, searchMethod);
                ValidateResolvedAsset(resolved);
                return resolved;
            }

            // If target is an instruction object
            var instruction = target as JObject;
            if (instruction != null)
            {
                return Resolve<GameObject>(instruction);
            }

            return null;
        }

        /// <summary>
        /// Convenience method to resolve a Material.
        /// </summary>
        public static Material ResolveMaterial(string pathOrName)
        {
            if (string.IsNullOrEmpty(pathOrName))
                return null;

            var instruction = new JObject { ["find"] = pathOrName };
            return Resolve<Material>(instruction);
        }

        /// <summary>
        /// Convenience method to resolve a Texture.
        /// </summary>
        public static Texture ResolveTexture(string pathOrName)
        {
            if (string.IsNullOrEmpty(pathOrName))
                return null;

            var instruction = new JObject { ["find"] = pathOrName };
            return Resolve<Texture>(instruction);
        }

        // --- Private Helpers ---

        private static void ValidateResolvedAsset(UnityEngine.Object resolved)
        {
            if (resolved == null)
                return;
            string path = AssetDatabase.GetAssetPath(resolved);
            if (!string.IsNullOrEmpty(path))
                AssetPathUtility.GetAssetReferencePath(path, allowPackages: true, allowBuiltIn: true);
        }

        private static bool IsAssetType(Type type)
        {
            return typeof(Material).IsAssignableFrom(type)
                || typeof(Texture).IsAssignableFrom(type)
                || typeof(ScriptableObject).IsAssignableFrom(type)
                || type.FullName?.StartsWith("UnityEngine.U2D") == true
                || typeof(AudioClip).IsAssignableFrom(type)
                || typeof(AnimationClip).IsAssignableFrom(type)
                || typeof(Font).IsAssignableFrom(type)
                || typeof(Shader).IsAssignableFrom(type)
                || typeof(ComputeShader).IsAssignableFrom(type);
        }

        internal static UnityEngine.Object LoadAssetReference(string findTerm, Type targetType, out string error)
        {
            error = $"{targetType.Name} not found: {findTerm}";
            if (string.IsNullOrWhiteSpace(findTerm))
                return null;
            findTerm = AssetPathUtility.NormalizeSeparators(findTerm);
            string assetPath = AssetPathUtility.GetAssetReferencePath(findTerm, allowPackages: true, allowBuiltIn: true);
            if (
                findTerm.Contains("/")
                || assetPath.StartsWith("Resources/", StringComparison.Ordinal)
                || assetPath.StartsWith("Library/", StringComparison.Ordinal)
            )
                return AssetDatabase.LoadAssetAtPath(assetPath, targetType);
            string found = FindNamedAsset(findTerm, targetType.Name, out error);
            return found == null ? null : AssetDatabase.LoadAssetAtPath(found, targetType);
        }

        internal static string FindNamedAsset(string term, string typeName, out string error)
        {
            string filter = System.IO.Path.GetFileNameWithoutExtension(term);
            var suggestions = new System.Collections.Generic.List<string>();
            string match = null;
            foreach (var guid in AssetDatabase.FindAssets($"t:{typeName} {filter}"))
            {
                string candidate = AssetPathUtility.GetAssetPathFromGuid(guid, allowPackages: true, allowBuiltIn: true);
                if (string.IsNullOrEmpty(candidate))
                    continue;
                // Compare an explicit suffix with the full filename. "A.mat"
                // must never select "A.mat.mat". Dotted stems remain valid.
                string extension = System.IO.Path.GetExtension(candidate);
                bool includesSuffix =
                    term.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
                    || typeName == "Material" && term.EndsWith(".mat", StringComparison.OrdinalIgnoreCase)
                    || typeName == "Prefab" && term.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase);
                string name = includesSuffix ? System.IO.Path.GetFileName(candidate) : System.IO.Path.GetFileNameWithoutExtension(candidate);
                if (!string.Equals(name, term, StringComparison.OrdinalIgnoreCase))
                {
                    if (suggestions.Count < 5)
                        suggestions.Add(candidate);
                    continue;
                }
                if (match != null)
                {
                    error = $"Multiple {typeName} assets named '{term}' including {match} and {candidate}. Provide an exact path.";
                    return null;
                }
                match = candidate;
            }
            error =
                match != null
                    ? $"Could not load '{match}' as {typeName}."
                    : $"{typeName} named '{term}' not found." + (suggestions.Count == 0 ? "" : " Similar assets: " + string.Join(", ", suggestions));
            return match;
        }
    }
}

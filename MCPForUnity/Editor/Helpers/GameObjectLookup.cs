using System;
using System.Collections.Generic;
using System.Linq;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MCPForUnity.Editor.Helpers
{
    /// <summary>
    /// Utility class for finding and looking up GameObjects in the scene.
    /// Provides search functionality by name, tag, layer, component, path, and instance ID.
    /// </summary>
    public static class GameObjectLookup
    {
        /// <summary>
        /// Supported search methods for finding GameObjects.
        /// </summary>
        public enum SearchMethod
        {
            ByName,
            ByTag,
            ByLayer,
            ByComponent,
            ByPath,
            ById,
        }

        /// <summary>
        /// Parses a search method string into the enum value.
        /// </summary>
        public static SearchMethod ParseSearchMethod(string method) => KnownSearchMethod(method) ?? SearchMethod.ByName;

        internal static SearchMethod? KnownSearchMethod(string method)
        {
            if (method == null)
                return SearchMethod.ByName;

            return method.ToLowerInvariant() switch
            {
                "by_name" => SearchMethod.ByName,
                "by_tag" => SearchMethod.ByTag,
                "by_layer" => SearchMethod.ByLayer,
                "by_component" => SearchMethod.ByComponent,
                "by_path" => SearchMethod.ByPath,
                "by_id" => SearchMethod.ById,
                _ => null,
            };
        }

        /// <summary>
        /// Finds a single GameObject based on the target and search method.
        /// </summary>
        /// <param name="target">The target identifier (name, ID, path, etc.)</param>
        /// <param name="searchMethod">The search method to use</param>
        /// <param name="includeInactive">Whether to include inactive objects</param>
        /// <returns>The found GameObject or null</returns>
        public static GameObject FindByTarget(JToken target, string searchMethod, bool includeInactive = false)
        {
            if (target == null)
                return null;

            var method = ParseSearchMethod(searchMethod);
            if (method == SearchMethod.ById)
            {
                if (!int.TryParse(target.ToString(), out int instanceId))
                    return null;

                var gameObject = FindById(instanceId);
                return gameObject != null && (includeInactive || gameObject.activeInHierarchy) ? gameObject : null;
            }

            var results = SearchGameObjects(method, target.ToString(), includeInactive, 1);
            return results.Count > 0 ? FindById(results[0]) : null;
        }

        internal static GameObject EligibleSceneObject(GameObject obj, bool includeInactive, bool restrictToCurrentStage = true)
        {
            if (obj == null || EditorUtility.IsPersistent(obj) || (!includeInactive && !obj.activeInHierarchy))
                return null;

            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null && stage.prefabContentsRoot != null)
            {
                var root = stage.prefabContentsRoot.transform;
                if (obj.transform == root || obj.transform.IsChildOf(root))
                    return obj;
                if (restrictToCurrentStage)
                    return null;
            }

            var scene = obj.scene;
            return scene.IsValid() && scene.isLoaded && !EditorSceneManager.IsPreviewScene(scene) ? obj : null;
        }

        internal static ErrorResponse ResolveMutationTarget(
            JToken targetToken,
            string searchMethod,
            bool includeInactive,
            out GameObject target,
            string parameter = "target"
        )
        {
            target = null;
            if (targetToken is JObject instruction)
            {
                try
                {
                    searchMethod = InstructionSearchMethod(instruction, searchMethod);
                }
                catch (ArgumentException conflict)
                {
                    return new ErrorResponse(conflict.Message);
                }
                targetToken = instruction["find"];
            }
            if (targetToken?.Type != JTokenType.String && targetToken?.Type != JTokenType.Integer)
                return new ErrorResponse($"'{parameter}' must be a GameObject name, hierarchy path or instance ID.");
            string selector = targetToken.ToString();
            var specified = KnownSearchMethod(searchMethod);
            if (!specified.HasValue)
            {
                target = null;
                return new ErrorResponse($"Unknown search method '{searchMethod}' for '{parameter}'.");
            }
            var method =
                string.IsNullOrEmpty(searchMethod) && (targetToken.Type == JTokenType.Integer || int.TryParse(selector, out _))
                    ? SearchMethod.ById
                    : specified.Value;
            if (method == SearchMethod.ByPath && !includeInactive && PrefabStageUtility.GetCurrentPrefabStage() == null)
                return ResolveActiveHierarchyTarget(selector, out target, parameter);

            var matches = SearchGameObjects(method, selector, includeInactive, maxResults: 2);
            target = matches.Count == 1 ? EligibleSceneObject(FindById(matches[0]), includeInactive) : null;
            if (matches.Count > 1)
                return AmbiguousMutationTarget(selector, parameter, matches[0], matches[1]);
            return target != null ? null : new ErrorResponse($"GameObject '{selector}' for '{parameter}' not found.");
        }

        /// <summary>
        /// Write-target resolution for handlers that report failures by exception. Unknown methods and
        /// ambiguous selectors throw; a missing, persistent or preview-scene object returns null.
        /// Instruction objects ({"find", "method"}) are unwrapped but never load assets.
        /// </summary>
        internal static string InstructionSearchMethod(JObject instruction, string outer)
        {
            string inner = instruction?["method"]?.ToString();
            if (string.IsNullOrEmpty(inner))
                return outer;
            if (
                !string.IsNullOrEmpty(outer)
                && !string.Equals(outer, "by_id_or_name_or_path", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(inner, outer, StringComparison.OrdinalIgnoreCase)
            )
                throw new ArgumentException($"Conflicting target search methods '{outer}' and '{inner}'.");
            return inner;
        }

        internal static string InferTargetMethod(JToken selector)
        {
            string text = selector.ToString();
            if (selector.Type == JTokenType.Integer || int.TryParse(text, out _))
                return "by_id";
            return text.Contains("/") ? "by_path" : "by_name";
        }

        internal static GameObject FindMutationTarget(JToken targetToken, string searchMethod, bool includeInactive = false)
        {
            if (targetToken is JObject instruction)
            {
                searchMethod = InstructionSearchMethod(instruction, searchMethod);
                targetToken = instruction["find"];
            }
            if (targetToken == null || targetToken.Type == JTokenType.Null || string.IsNullOrWhiteSpace(targetToken.ToString()))
                return null;
            if (targetToken.Type != JTokenType.String && targetToken.Type != JTokenType.Integer)
                throw new ArgumentException("Target must be a GameObject name, hierarchy path or instance ID.");
            // Keep the legacy default inference: an integer is an ID and a '/' selects a hierarchy path.
            if (string.IsNullOrEmpty(searchMethod) || string.Equals(searchMethod, "by_id_or_name_or_path", StringComparison.OrdinalIgnoreCase))
                searchMethod = InferTargetMethod(targetToken);
            if (!KnownSearchMethod(searchMethod).HasValue)
                throw new ArgumentException($"Unknown search method '{searchMethod}'.");
            var error = ResolveMutationTarget(targetToken, searchMethod, includeInactive, out var target);
            // Only the ambiguity response carries data; every other failure means no eligible object.
            if (error?.Data != null)
                throw new ArgumentException(error.Error);
            return target;
        }

        // GameObject.Find accepts active objects in all loaded scenes and treats '/' as a hierarchy separator.
        // Keep its eligibility and path rules while looking for a second match before a write.
        internal static ErrorResponse ResolveActiveHierarchyTarget(string selector, out GameObject target, string parameter = "target")
        {
            target = EligibleSceneObject(GameObject.Find(selector), false);
            if (!MatchesPath(target, selector))
                target = null;
            foreach (var candidate in UnityFindObjectsCompat.FindAll<GameObject>())
            {
                if (candidate == target || EligibleSceneObject(candidate, false) == null || !MatchesPath(candidate, selector))
                    continue;
                if (target == null)
                {
                    target = candidate;
                    continue;
                }
                var error = AmbiguousMutationTarget(selector, parameter, target.GetInstanceIDCompat(), candidate.GetInstanceIDCompat());
                target = null;
                return error;
            }
            return target == null ? new ErrorResponse($"GameObject '{selector}' for '{parameter}' not found.") : null;
        }

        private static ErrorResponse AmbiguousMutationTarget(string selector, string parameter, int first, int second) =>
            new ErrorResponse(
                $"GameObject '{selector}' for '{parameter}' is ambiguous. Specify the intended GameObject instance ID.",
                new { parameter, instanceIDs = new[] { first, second } }
            );

        /// <summary>
        /// Resolves an instance ID to a UnityEngine.Object.
        /// </summary>
        public static UnityEngine.Object ResolveInstanceID(int instanceId)
        {
            return UnityObjectIdCompat.InstanceIDToObjectCompat(instanceId);
        }

        /// <summary>
        /// Finds a GameObject by its instance ID.
        /// </summary>
        public static GameObject FindById(int instanceId)
        {
            return ResolveInstanceID(instanceId) as GameObject;
        }

        /// <summary>
        /// Searches for GameObjects and returns their instance IDs.
        /// </summary>
        /// <param name="searchMethod">The search method string (by_name, by_tag, etc.)</param>
        /// <param name="searchTerm">The term to search for</param>
        /// <param name="includeInactive">Whether to include inactive objects</param>
        /// <param name="maxResults">Maximum number of results to return (0 = unlimited)</param>
        /// <returns>List of instance IDs</returns>
        public static List<int> SearchGameObjects(string searchMethod, string searchTerm, bool includeInactive = false, int maxResults = 0)
        {
            var method = ParseSearchMethod(searchMethod);
            return SearchGameObjects(method, searchTerm, includeInactive, maxResults);
        }

        /// <summary>
        /// Searches for GameObjects and returns their instance IDs.
        /// </summary>
        /// <param name="method">The search method</param>
        /// <param name="searchTerm">The term to search for</param>
        /// <param name="includeInactive">Whether to include inactive objects</param>
        /// <param name="maxResults">Maximum number of results to return (0 = unlimited)</param>
        /// <returns>List of instance IDs</returns>
        public static List<int> SearchGameObjects(SearchMethod method, string searchTerm, bool includeInactive = false, int maxResults = 0)
        {
            var results = new List<int>();

            switch (method)
            {
                case SearchMethod.ById:
                    if (int.TryParse(searchTerm, out int instanceId))
                    {
                        var obj = ResolveInstanceID(instanceId) as GameObject;
                        if (obj != null && (includeInactive || obj.activeInHierarchy))
                        {
                            results.Add(instanceId);
                        }
                    }
                    break;

                case SearchMethod.ByName:
                    results.AddRange(SearchByName(searchTerm, includeInactive, maxResults));
                    break;

                case SearchMethod.ByPath:
                    var paths = SearchByPath(searchTerm, includeInactive, maxResults);
                    if (maxResults > 0)
                        paths = paths.Take(maxResults);
                    results.AddRange(paths);
                    break;

                case SearchMethod.ByTag:
                    results.AddRange(SearchByTag(searchTerm, includeInactive, maxResults));
                    break;

                case SearchMethod.ByLayer:
                    results.AddRange(SearchByLayer(searchTerm, includeInactive, maxResults));
                    break;

                case SearchMethod.ByComponent:
                    results.AddRange(SearchByComponent(searchTerm, includeInactive, maxResults));
                    break;
            }

            return results;
        }

        private static IEnumerable<int> SearchByName(string name, bool includeInactive, int maxResults)
        {
            var allObjects = GetAllSceneObjects(includeInactive);
            var matching = allObjects.Where(go => go.name == name);

            if (maxResults > 0)
                matching = matching.Take(maxResults);

            return matching.Select(go => go.GetInstanceIDCompat());
        }

        private static IEnumerable<int> SearchByPath(string path, bool includeInactive, int maxResults)
        {
            // Check Prefab Stage first - GameObject.Find() doesn't work in Prefab Stage
            var prefabStage = PrefabStageUtility.GetCurrentPrefabStage();
            if (prefabStage != null)
            {
                // Use GetAllSceneObjects which already handles Prefab Stage
                var allObjects = GetAllSceneObjects(includeInactive);
                foreach (var go in allObjects)
                {
                    if (MatchesPath(go, path))
                    {
                        yield return go.GetInstanceIDCompat();
                    }
                }
                yield break;
            }

            // Normal scene mode
            // NOTE: Unity's GameObject.Find(path) only finds ACTIVE GameObjects.
            // If includeInactive=true, we need to search manually to find inactive objects.
            if (includeInactive)
            {
                // Search manually to support inactive objects
                var allObjects = GetAllSceneObjects(true);
                foreach (var go in allObjects)
                {
                    if (MatchesPath(go, path))
                    {
                        yield return go.GetInstanceIDCompat();
                    }
                }
            }
            else
            {
                // Use GameObject.Find for active objects only (Unity API limitation)
                var found = GameObject.Find(path);
                if (found != null && MatchesPath(found, path))
                {
                    yield return found.GetInstanceIDCompat();
                    if (maxResults == 1)
                        yield break;
                }

                // Preserve Unity's first match for single-target callers. Multi-result
                // searches also collect active matches in other loaded scenes.
                var additionalIds = UnityFindObjectsCompat
                    .FindAll<GameObject>()
                    .Where(go => go != found && MatchesPath(go, path))
                    .Select(go => go.GetInstanceIDCompat())
                    .OrderBy(id => id);
                foreach (int id in additionalIds)
                {
                    yield return id;
                }
            }
        }

        private static IEnumerable<int> SearchByTag(string tag, bool includeInactive, int maxResults)
        {
            GameObject[] taggedObjects;
            try
            {
                if (includeInactive || PrefabStageUtility.GetCurrentPrefabStage() != null)
                {
                    // The global tag API doesn't honor the current prefab-stage context.
                    var allObjects = GetAllSceneObjects(includeInactive);
                    var matching = allObjects.Where(go => go.CompareTag(tag));
                    if (maxResults > 0)
                        matching = matching.Take(maxResults);
                    taggedObjects = matching.ToArray();
                }
                else
                {
                    taggedObjects = GameObject.FindGameObjectsWithTag(tag);
                }
            }
            catch (UnityException)
            {
                // Tag doesn't exist
                yield break;
            }

            var results = taggedObjects.AsEnumerable();
            if (maxResults > 0)
                results = results.Take(maxResults);

            foreach (var go in results)
            {
                yield return go.GetInstanceIDCompat();
            }
        }

        private static IEnumerable<int> SearchByLayer(string layerName, bool includeInactive, int maxResults)
        {
            int layer = LayerMask.NameToLayer(layerName);
            if (layer == -1)
            {
                // Try parsing as layer number
                if (!int.TryParse(layerName, out layer) || layer < 0 || layer > 31)
                {
                    yield break;
                }
            }

            var allObjects = GetAllSceneObjects(includeInactive);
            var matching = allObjects.Where(go => go.layer == layer);

            if (maxResults > 0)
                matching = matching.Take(maxResults);

            foreach (var go in matching)
            {
                yield return go.GetInstanceIDCompat();
            }
        }

        private static IEnumerable<int> SearchByComponent(string componentTypeName, bool includeInactive, int maxResults)
        {
            Type componentType = FindComponentType(componentTypeName);
            if (componentType == null)
            {
                McpLog.Warn($"[GameObjectLookup] Component type '{componentTypeName}' not found.");
                yield break;
            }

            var allObjects = GetAllSceneObjects(includeInactive);
            var count = 0;

            foreach (var go in allObjects)
            {
                if (go.GetComponent(componentType) != null)
                {
                    yield return go.GetInstanceIDCompat();
                    count++;

                    if (maxResults > 0 && count >= maxResults)
                        yield break;
                }
            }
        }

        /// <summary>
        /// Gets all GameObjects in the current scene.
        /// </summary>
        public static IEnumerable<GameObject> GetAllSceneObjects(bool includeInactive)
        {
            // Check Prefab Stage first
            var prefabStage = PrefabStageUtility.GetCurrentPrefabStage();
            if (prefabStage != null && prefabStage.prefabContentsRoot != null)
            {
                // Use Prefab Stage's prefabContentsRoot
                foreach (var go in GetObjectAndDescendants(prefabStage.prefabContentsRoot, includeInactive))
                {
                    yield return go;
                }
                yield break;
            }

            // Normal scene mode
            var scene = SceneManager.GetActiveScene();
            if (!scene.IsValid())
                yield break;

            var rootObjects = scene.GetRootGameObjects();
            foreach (var root in rootObjects)
            {
                foreach (var go in GetObjectAndDescendants(root, includeInactive))
                {
                    yield return go;
                }
            }
        }

        private static IEnumerable<GameObject> GetObjectAndDescendants(GameObject obj, bool includeInactive)
        {
            if (!includeInactive && !obj.activeInHierarchy)
                yield break;

            yield return obj;

            foreach (Transform child in obj.transform)
            {
                foreach (var descendant in GetObjectAndDescendants(child.gameObject, includeInactive))
                {
                    yield return descendant;
                }
            }
        }

        /// <summary>
        /// Finds a component type by name, searching loaded assemblies.
        /// </summary>
        /// <remarks>
        /// Delegates to UnityTypeResolver.ResolveComponent() for unified type resolution.
        /// </remarks>
        public static Type FindComponentType(string typeName)
        {
            return UnityTypeResolver.ResolveComponent(typeName);
        }

        /// <summary>
        /// Checks whether a GameObject matches a path or trailing path segment.
        /// </summary>
        internal static bool MatchesPath(GameObject go, string path)
        {
            if (go == null || string.IsNullOrEmpty(path))
                return false;

            int end = path.Length;
            Transform current = go.transform;
            while (end > 0 && current != null)
            {
                int slash = path.LastIndexOf('/', end - 1);
                int length = end - slash - 1;
                string name = current.name;
                if (length == 0 || name.Length != length || string.CompareOrdinal(name, 0, path, slash + 1, length) != 0)
                    return false;
                current = current.parent;
                if (slash <= 0)
                    return slash < 0 || current == null;
                end = slash;
            }
            return false;
        }

        /// <summary>
        /// Gets the hierarchical path of a GameObject.
        /// </summary>
        public static string GetGameObjectPath(GameObject obj)
        {
            if (obj == null)
                return string.Empty;

            var parent = obj.transform.parent;
            if (parent == null)
                return obj.name;

            // Join once instead of copying the growing path at each ancestor.
            var names = new Stack<string>();
            names.Push(obj.name);
            while (parent != null)
            {
                names.Push(parent.name);
                parent = parent.parent;
            }

            return string.Join("/", names);
        }
    }
}

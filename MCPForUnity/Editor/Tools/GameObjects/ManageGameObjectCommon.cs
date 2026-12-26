#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MCPForUnity.Editor.Tools.GameObjects
{
    internal static class ManageGameObjectCommon
    {
        internal static Vector3? ReadOptionalVector3(JObject parameters, string field)
        {
            JToken token = parameters[field];
            Vector3? value = VectorParsing.ParseVector3(token);
            if (!value.HasValue && token != null && token.Type != JTokenType.Null)
                throw new ArgumentException($"'{field}' must be a vector [x, y, z] or an object with x, y and z values.");
            return value;
        }

        internal static (string typeName, JObject properties) ReadComponentAddition(JToken component)
        {
            JToken name = component;
            JObject properties = null;
            if (component is JObject entry)
            {
                foreach (var field in entry.Properties())
                    if (field.Name is not ("typeName" or "type_name" or "properties"))
                        throw new ArgumentException($"Unsupported componentsToAdd key '{field.Name}'. Supported keys: 'typeName', 'type_name', 'properties'.");
                name = entry["typeName"] ?? entry["type_name"];
                if (entry["type_name"] is JToken alias && !JToken.DeepEquals(name, alias))
                    throw new ArgumentException("Conflicting component aliases 'typeName' and 'type_name'.");
                properties = entry["properties"] as JObject;
                if (properties == null && entry["properties"] is JToken value && value.Type != JTokenType.Null)
                    throw new ArgumentException("Component 'properties' must be an object.");
            }
            if (name?.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)name))
                throw new ArgumentException("Each 'componentsToAdd' entry must contain a nonempty component type name.");
            return ((string)name, properties);
        }

        internal static void ValidateComponentAdditions(JObject parameters)
        {
            ManageGameObject.ResolveParameterAlias(parameters, "componentsToAdd", "components_to_add");
            JToken additions = parameters["componentsToAdd"];
            if (additions == null || additions.Type == JTokenType.Null)
                return;
            if (additions is not JArray entries)
                throw new ArgumentException("'componentsToAdd' must be an array.");
            foreach (JToken entry in entries)
                ReadComponentAddition(entry);
        }

        internal static List<Type> ValidateComponentParameters(
            JObject parameters,
            bool validateRemovals,
            GameObject componentSource = null,
            IReadOnlyList<Component> selectedRemovals = null
        )
        {
            var additionDefinitions = new List<KeyValuePair<Type, JObject>>();
            Type transformType =
                componentSource != null ? componentSource.transform.GetType()
                : string.IsNullOrEmpty(parameters["prefabPath"]?.ToString()) ? typeof(Transform)
                : null;
            JToken additions = parameters["componentsToAdd"];
            if (additions != null && additions.Type != JTokenType.Null)
            {
                if (!(additions is JArray components))
                    throw new ArgumentException("'componentsToAdd' must be an array.");
                foreach (JToken component in components)
                {
                    var (typeName, properties) = ReadComponentAddition(component);
                    string typeError = GameObjectComponentHelpers.ValidateComponentType(typeName, false, out Type componentType);
                    if (typeError != null)
                        throw new ArgumentException(typeError);
                    additionDefinitions.Add(new KeyValuePair<Type, JObject>(componentType, properties));
                }
            }

            var presentTypes =
                componentSource != null
                    ? componentSource.GetComponents<Component>().Where(component => component != null).Select(component => component.GetType()).ToList()
                    : new List<Type> { typeof(Transform) };
            JToken removals = parameters["componentsToRemove"];
            if (validateRemovals && removals != null && removals.Type != JTokenType.Null)
            {
                if (!(removals is JArray components))
                    throw new ArgumentException("'componentsToRemove' must be an array.");
                for (int i = 0; i < components.Count; i++)
                {
                    JToken component = components[i];
                    if (component.Type != JTokenType.String || string.IsNullOrWhiteSpace(component.ToString()))
                        throw new ArgumentException("Each 'componentsToRemove' entry must be a nonempty component type name.");
                    Type removalType;
                    if (selectedRemovals == null)
                    {
                        string typeError = GameObjectComponentHelpers.ValidateComponentType(component.ToString(), true, out removalType);
                        if (typeError != null)
                            throw new ArgumentException(typeError);
                    }
                    else
                        removalType = selectedRemovals[i].GetType();
                    if (componentSource != null)
                    {
                        int index = selectedRemovals == null ? presentTypes.FindIndex(removalType.IsAssignableFrom) : presentTypes.IndexOf(removalType);
                        if (index < 0)
                            throw new ArgumentException($"Component '{component}' not found on '{componentSource.name}' to remove.");
                        if (typeof(Transform).IsAssignableFrom(presentTypes[index]))
                            throw new ArgumentException("Cannot remove Transform or RectTransform components.");
                        presentTypes.RemoveAt(index);
                    }
                }
            }
            string finalName = parameters["name"]?.ToString() ?? parameters["new_name"]?.ToString() ?? parameters["newName"]?.ToString();
            if (string.IsNullOrEmpty(finalName))
                finalName = componentSource != null ? componentSource.name : null;
            foreach (var addition in additionDefinitions)
            {
                string planError = GameObjectComponentHelpers.ValidateAdditionPlan(presentTypes, new[] { addition.Key });
                if (planError != null)
                    throw new ArgumentException(planError);
                string propertyError = GameObjectComponentHelpers.ValidateAdditionProperties(
                    addition.Key,
                    addition.Value,
                    transformType,
                    out _,
                    (type, value) => GameObjectComponentHelpers.IsPlannedTargetReference(type, value, finalName, componentSource, presentTypes),
                    componentSource
                );
                if (propertyError != null)
                    throw new ArgumentException(propertyError);
            }

            JToken componentProperties = parameters["componentProperties"];
            if (componentProperties == null || componentProperties.Type == JTokenType.Null)
                return presentTypes;
            if (!(componentProperties is JObject propertyMap))
                throw new ArgumentException("'componentProperties' must be an object.");
            foreach (JProperty component in propertyMap.Properties())
                if (string.IsNullOrWhiteSpace(component.Name) || !(component.Value is JObject))
                    throw new ArgumentException("Each 'componentProperties' entry must map a nonempty component type name to an object.");
            return presentTypes;
        }

        private const int CandidateLimit = 8;

        internal static ErrorResponse ResolveMutationTarget(JToken targetToken, string searchMethod, out GameObject target, JObject findParams = null)
        {
            bool exactId = (string.IsNullOrEmpty(searchMethod) || searchMethod == "by_id") && int.TryParse(targetToken?.ToString(), out _);
            if (exactId)
            {
                findParams = findParams == null ? new JObject() : (JObject)findParams.DeepClone();
                findParams["searchInactive"] = true;
            }
            var matches = FindObjectsInternal(targetToken, searchMethod, true, findParams, CandidateLimit, requireUniqueTarget: true);
            if (matches.Count == 0)
            {
                target = null;
                return new ErrorResponse($"Target GameObject ('{targetToken}') not found using method '{searchMethod ?? "default"}'.");
            }
            return SelectMutationMatch(targetToken, "target", matches, out target);
        }

        internal static ErrorResponse ResolveSecondaryTarget(JToken selector, string field, out GameObject target, bool preferNumericName = false)
        {
            if (selector?.Type == JTokenType.Integer)
            {
                target = int.TryParse(selector.ToString(), out int instanceId) ? FindEligibleId(instanceId, true) : null;
                return target != null ? null : new ErrorResponse($"GameObject instance ID '{selector}' for '{field}' not found.");
            }
            // The look-at numeric-name compatibility search falls back to its usual ID lookup only on a miss.
            if (preferNumericName && selector?.Type == JTokenType.String && int.TryParse(selector.ToString(), out _))
            {
                var named = FindObjectsInternal(selector, "by_name", true, limit: CandidateLimit);
                if (named.Count != 0)
                    return SelectMutationMatch(selector, field, named, out target);
            }
            var matches = FindObjectsInternal(selector, "by_id_or_name_or_path", true, limit: CandidateLimit, requireUniqueTarget: true);
            return SelectMutationMatch(selector, field, matches, out target);
        }

        private static ErrorResponse SelectMutationMatch(JToken selector, string field, List<GameObject> matches, out GameObject target)
        {
            target = matches.Count == 1 ? matches[0] : null;
            if (target != null)
                return null;
            if (matches.Count == 0)
                return new ErrorResponse($"GameObject '{selector}' for '{field}' not found.");
            return new ErrorResponse(
                "ambiguous_target",
                new
                {
                    parameter = field,
                    message = field == "target"
                        ? "Multiple GameObjects match the target. Retry with search_method='by_id' and the intended instance ID."
                        : $"Multiple GameObjects match '{field}'. Retry with the intended instance ID for that parameter.",
                    candidates = matches.Select(go => new { instanceID = go.GetInstanceIDCompat(), path = GameObjectLookup.GetGameObjectPath(go) }).ToArray(),
                }
            );
        }

        internal static GameObject FindObjectInternal(JToken targetToken, string searchMethod, JObject findParams = null)
        {
            bool findAll = findParams?["findAll"]?.ReadScalar<bool?>() ?? false;

            if (targetToken?.Type == JTokenType.Integer || (searchMethod == "by_id" && int.TryParse(targetToken?.ToString(), out _)))
            {
                findAll = false;
            }

            List<GameObject> results = FindObjectsInternal(targetToken, searchMethod, findAll, findParams);
            return results.Count > 0 ? results[0] : null;
        }

        internal static List<GameObject> FindObjectsInternal(
            JToken targetToken,
            string searchMethod,
            bool findAll,
            JObject findParams = null,
            int limit = int.MaxValue,
            bool requireUniqueTarget = false
        )
        {
            List<GameObject> results = new List<GameObject>();
            JToken termToken = findParams?["searchTerm"] ?? targetToken;
            if (termToken != null && termToken.Type != JTokenType.Null && termToken.Type != JTokenType.String && termToken.Type != JTokenType.Integer)
                return results;
            string searchTerm = termToken?.ToString();
            bool searchInChildren = findParams?["searchInChildren"]?.ReadScalar<bool?>() ?? false;
            bool searchInactive = findParams?["searchInactive"]?.ReadScalar<bool?>() ?? false;

            if (string.IsNullOrEmpty(searchMethod))
            {
                if (targetToken?.Type == JTokenType.Integer || int.TryParse(searchTerm, out _))
                    searchMethod = "by_id";
                else if (!string.IsNullOrEmpty(searchTerm) && searchTerm.Contains('/'))
                    searchMethod = "by_path";
                else
                    searchMethod = "by_name";
            }

            GameObject rootSearchObject = null;
            if (searchInChildren && targetToken != null)
            {
                rootSearchObject = FindObjectInternal(targetToken, "by_id_or_name_or_path");
                if (rootSearchObject == null)
                {
                    McpLog.Warn($"[ManageGameObject.Find] Root object '{targetToken}' for child search not found.");
                    return results;
                }
            }

            switch (searchMethod)
            {
                case "by_id":
                    if (int.TryParse(searchTerm, out int instanceId))
                    {
                        GameObject obj = FindEligibleId(instanceId, searchInactive);
                        if (obj != null)
                            results.Add(obj);
                    }
                    break;

                case "by_name":
                    var searchPoolName = rootSearchObject
                        ? rootSearchObject.GetComponentsInChildren<Transform>(searchInactive).Select(t => t.gameObject)
                        : GetAllSceneObjects(searchInactive);
                    AddMatches(results, searchPoolName.Where(go => go.name == searchTerm), findAll, limit);
                    break;

                case "by_path":
                    if (rootSearchObject != null)
                    {
                        Transform foundTransform = rootSearchObject.transform.Find(searchTerm);
                        if (foundTransform != null)
                            results.Add(foundTransform.gameObject);
                    }
                    else
                    {
                        var prefabStage = PrefabStageUtility.GetCurrentPrefabStage();
                        if (prefabStage != null || searchInactive)
                        {
                            // In Prefab Stage, GameObject.Find() doesn't work, need to search manually
                            var allObjects = GetAllSceneObjects(searchInactive);
                            foreach (var go in allObjects)
                            {
                                if (GameObjectLookup.MatchesPath(go, searchTerm))
                                {
                                    results.Add(go);
                                    if (!findAll || results.Count >= limit)
                                        break;
                                }
                            }
                        }
                        else if (findAll)
                        {
                            foreach (int match in GameObjectLookup.SearchGameObjects("by_path", searchTerm, false, limit))
                            {
                                var candidate = FindEligibleId(match, false);
                                if (candidate != null)
                                    results.Add(candidate);
                            }
                        }
                        else
                        {
                            var found = GameObject.Find(searchTerm);
                            if (found != null)
                                results.Add(found);
                        }
                    }
                    break;

                case "by_tag":
                    var searchPoolTag = rootSearchObject
                        ? rootSearchObject.GetComponentsInChildren<Transform>(searchInactive).Select(t => t.gameObject)
                        : GetAllSceneObjects(searchInactive);
                    AddMatches(results, searchPoolTag.Where(go => go.CompareTag(searchTerm)), findAll, limit);
                    break;

                case "by_layer":
                    var searchPoolLayer = rootSearchObject
                        ? rootSearchObject.GetComponentsInChildren<Transform>(searchInactive).Select(t => t.gameObject)
                        : GetAllSceneObjects(searchInactive);
                    if (int.TryParse(searchTerm, out int layerIndex))
                    {
                        AddMatches(results, searchPoolLayer.Where(go => go.layer == layerIndex), findAll, limit);
                    }
                    else
                    {
                        int namedLayer = LayerMask.NameToLayer(searchTerm);
                        if (namedLayer != -1)
                            AddMatches(results, searchPoolLayer.Where(go => go.layer == namedLayer), findAll, limit);
                    }
                    break;

                case "by_component":
                    Type componentType = FindType(searchTerm);
                    if (componentType != null)
                    {
                        var searchPoolComp = rootSearchObject
                            ? rootSearchObject.GetComponentsInChildren<Transform>(searchInactive).Select(t => t.gameObject)
                            : GetAllSceneObjects(searchInactive);
                        AddMatches(results, searchPoolComp.Where(go => go.GetComponent(componentType) != null), findAll, limit);
                    }
                    else
                    {
                        McpLog.Warn($"[ManageGameObject.Find] Component type not found: {searchTerm}");
                    }
                    break;

                case "by_id_or_name_or_path":
                    if (int.TryParse(searchTerm, out int id))
                    {
                        GameObject objById = FindEligibleId(id, true);
                        if (objById != null)
                        {
                            results.Add(objById);
                            break;
                        }
                    }

                    if (termToken?.Type == JTokenType.Integer)
                        break;
                    // Legacy mixed lookups prefer the first path; single edits need all competing paths before choosing a target.
                    var paths = GetAllSceneObjects(true).Where(go => GameObjectLookup.MatchesPath(go, searchTerm));
                    AddMatches(results, paths, requireUniqueTarget, limit);
                    if (results.Count > 0)
                        break;

                    var allObjectsName = GetAllSceneObjects(true);
                    AddMatches(results, allObjectsName.Where(go => go.name == searchTerm), findAll, limit);
                    break;

                default:
                    McpLog.Warn($"[ManageGameObject.Find] Unknown search method: {searchMethod}");
                    break;
            }

            if (!findAll && results.Count > 1)
            {
                return new List<GameObject> { results[0] };
            }

            return results.Distinct().ToList();
        }

        internal static void AddMatches(List<GameObject> results, IEnumerable<GameObject> matches, bool findAll, int limit = int.MaxValue)
        {
            results.AddRange(matches.Take(findAll ? limit : 1));
        }

        private static GameObject FindEligibleId(int instanceId, bool includeInactive)
        {
            return GameObjectLookup.EligibleSceneObject(GameObjectLookup.FindById(instanceId), includeInactive);
        }

        private static IEnumerable<GameObject> GetAllSceneObjects(bool includeInactive)
        {
            // Delegate to GameObjectLookup to avoid code duplication and ensure consistent behavior
            return GameObjectLookup.GetAllSceneObjects(includeInactive);
        }

        private static Type FindType(string typeName)
        {
            if (ComponentResolver.TryResolve(typeName, out Type resolvedType, out string error))
            {
                return resolvedType;
            }

            if (!string.IsNullOrEmpty(error))
            {
                McpLog.Warn($"[FindType] {error}");
            }

            return null;
        }
    }
}

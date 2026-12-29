using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Tools.Graphics
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal static class RendererFeatureOps
    {
        // Cached URP types (resolved via reflection to avoid hard dependency)
        private static Type _scriptableRendererFeatureType;
        private static bool _typesResolved;

        // Owned native fault fixtures exercise a failure after attachment, before saving.
        internal static Action BeforeFeatureSave = null;

        private static void EnsureTypes()
        {
            if (_typesResolved)
                return;
            _typesResolved = true;

            _scriptableRendererFeatureType = Type.GetType("UnityEngine.Rendering.Universal.ScriptableRendererFeature, Unity.RenderPipelines.Universal.Runtime");
        }

        private static bool UsedByAnotherRenderer(UnityEngine.Object owner, ScriptableObject feature, PropertyInfo features)
        {
            var rendererType = features.DeclaringType;
            bool Uses(UnityEngine.Object item) =>
                item != owner && rendererType.IsInstanceOfType(item) && features.GetValue(item) is System.Collections.IList list && list.Contains(feature);

            // Unsaved additions are visible only in memory. Unsaved removals can
            // hide the last saved reference, so preserve uncertain dependencies.
            if (UnityEngine.Resources.FindObjectsOfTypeAll(rendererType).Any(Uses))
                return true;
            var ownerPath = AssetDatabase.GetAssetPath(owner);
            foreach (var path in AssetPathUtility.DirectDependents(ownerPath, "t:ScriptableRendererData"))
            {
                var assets = AssetDatabase.LoadAllAssetsAtPath(path);
                if (assets.Length == 0 || assets.Any(item => item == null || EditorUtility.IsDirty(item) || Uses(item)))
                    return true;
            }
            return false;
        }

        private static bool SharedOutsideRendererSlots(UnityEngine.Object owner, ScriptableObject feature)
        {
            string path = AssetDatabase.GetAssetPath(owner);
            bool shared = false;
            void Keep(UnityEngine.Object value) => shared |= value == feature;
            foreach (var item in AssetDatabase.LoadAllAssetsAtPath(path))
                if (item != feature && (!SubAssetReferences.Visit(item, Keep) || shared))
                    return true;
            SubAssetReferences.KeepExternal(path, new UnityEngine.Object[] { feature }, Keep, includeScripts: true);
            return shared;
        }

        // === feature_list ===
        internal static object ListFeatures(JObject @params)
        {
            var selectionError = RenderGraphDiagnostics.ResolveRenderer(@params, false, out var selection);
            if (selectionError != null)
                return selectionError;
            var rendererData = selection.Renderer;

            var featuresProp = rendererData.GetType().GetProperty("rendererFeatures", BindingFlags.Public | BindingFlags.Instance);
            if (featuresProp == null)
                return new ErrorResponse("rendererFeatures property not found on renderer data.");

            var featuresList = featuresProp.GetValue(rendererData) as System.Collections.IList;
            if (featuresList == null)
                return new
                {
                    success = true,
                    message = "No renderer features.",
                    data = new { renderer = selection.Describe(), features = new object[0] },
                };

            var features = new List<object>();
            for (int i = 0; i < featuresList.Count; i++)
            {
                var feature = featuresList[i] as ScriptableObject;
                if (feature == null)
                    continue;

                var isActiveProp = feature.GetType().GetProperty("isActive", BindingFlags.Public | BindingFlags.Instance);

                features.Add(
                    new
                    {
                        index = i,
                        name = feature.name,
                        type = feature.GetType().Name,
                        isActive = isActiveProp != null ? (bool)isActiveProp.GetValue(feature) : true,
                        properties = GetFeatureProperties(feature),
                    }
                );
            }

            return new
            {
                success = true,
                message = $"Found {features.Count} renderer feature(s).",
                data = new
                {
                    rendererDataName = rendererData.name,
                    renderer = selection.Describe(),
                    features,
                },
            };
        }

        // === feature_add ===
        internal static object AddFeature(JObject @params)
        {
            var p = new ToolParams(@params);
            var typeError = ValidateStringParameter(p, "type");
            if (typeError != null)
                return typeError;
            string typeName = p.Get("type");
            if (string.IsNullOrEmpty(typeName))
                return new ErrorResponse("'type' parameter required (e.g., 'FullScreenPassRendererFeature', 'RenderObjects').");

            var selectionError = RenderGraphDiagnostics.ResolveRenderer(@params, false, out var selection);
            if (selectionError != null)
                return selectionError;
            var rendererData = selection.Renderer;
            var ownershipError = GraphicsMutationGuard.Validate(rendererData, requirePersistent: true, protectFile: true);
            if (ownershipError != null)
                return ownershipError;

            EnsureTypes();
            if (_scriptableRendererFeatureType == null)
                return new ErrorResponse("ScriptableRendererFeature type not found. Is URP installed?");

            // Resolve the feature type
            var featureType = ResolveFeatureType(typeName);
            if (featureType == null)
            {
                var available = GetAvailableFeatureTypes();
                return new ErrorResponse($"Feature type '{typeName}' not found. Available: {string.Join(", ", available.Select(t => t.Name))}");
            }

            using (var preflight = new SerializedObject(rendererData as UnityEngine.Object))
            {
                using var rendererFeaturesProp = preflight.FindProperty("m_RendererFeatures");
                if (rendererFeaturesProp == null || !rendererFeaturesProp.isArray)
                    return new ErrorResponse("m_RendererFeatures array not found.");
            }

            var materialError = ValidateStringParameter(p, "material");
            if (materialError != null)
                return materialError;
            var nameError = ValidateStringParameter(p, "name");
            if (nameError != null)
                return nameError;
            var initialProperties = p.GetRaw("properties");
            if (initialProperties != null && initialProperties.Type != JTokenType.Null && initialProperties is not JObject)
                return new ErrorResponse("'properties' must be a dictionary or null.");

            string materialPath = p.Get("material");
            Material material = null;
            if (!string.IsNullOrEmpty(materialPath))
            {
                materialPath = AssetPathUtility.GetAssetReferencePath(materialPath, allowPackages: true, allowBuiltIn: true);
                material = AssetDatabase.LoadAssetAtPath<Material>(materialPath);
                if (material == null)
                    return new ErrorResponse(
                        "Initial material could not be loaded. No renderer feature was attached.",
                        new
                        {
                            state = "rejected",
                            feature_created = false,
                            failed = new[] { "material" },
                        }
                    );
            }
            ScriptableObject feature = null;
            var changed = new List<string>();
            var failed = new List<string>();
            var cleanupWarnings = new List<string>();
            string stage = "create";
            bool attachmentStarted = false;
            bool linked = false;
            try
            {
                feature = ScriptableObject.CreateInstance(featureType);
                if (feature == null)
                    return new ErrorResponse($"Failed to create instance of '{featureType.Name}'.");

                string displayName = p.Get("name") ?? featureType.Name;
                feature.name = displayName;

                // Configure the transient instance first. Invalid fields cannot leave a saved,
                // incompletely configured feature for callers to accidentally duplicate on retry.
                stage = "properties";
                if (initialProperties is JObject propertiesToken)
                {
                    using var serialized = new SerializedObject(feature);
                    if (p.Has("name") && propertiesToken["m_Name"] != null)
                        return new ErrorResponse("'name' conflicts with 'properties.m_Name'.");
                    if (material != null)
                    {
                        using var slot = FindMaterialSlot(serialized);
                        if (slot != null && propertiesToken[slot.propertyPath] != null)
                            return new ErrorResponse($"'material' conflicts with 'properties.{slot.propertyPath}'.");
                    }
                    if (CheckFeatureWrites(serialized, propertiesToken) is ErrorResponse duplicate)
                        return duplicate;
                    var result = StageFeatureProperties(serialized, propertiesToken);
                    serialized.ApplyModifiedProperties();
                    changed.AddRange(result.changed);
                    failed.AddRange(result.failed);
                }
                stage = "material";
                if (material != null)
                {
                    if (TrySetMaterial(feature, material))
                        changed.Add("material");
                    else
                        failed.Add("material");
                }
                if (failed.Count > 0)
                    return new ErrorResponse(
                        "Initial configuration failed. No renderer feature was attached.",
                        new
                        {
                            state = "rejected",
                            feature_created = false,
                            prepared = changed,
                            failed,
                            cleanup_warnings = cleanupWarnings,
                        }
                    );

                stage = "attachment";
                Undo.RecordObject(rendererData as UnityEngine.Object, "Add Renderer Feature");
                attachmentStarted = true;
                AssetDatabase.AddObjectToAsset(feature, rendererData as UnityEngine.Object);
                if (!EditorUtility.IsPersistent(feature))
                    throw new InvalidOperationException("Renderer feature was not added to the renderer data asset.");

                // Read a fresh serialized stream after attaching the sub-asset.
                using var so = new SerializedObject(rendererData as UnityEngine.Object);
                using var rendererFeaturesProp = so.FindProperty("m_RendererFeatures");
                if (rendererFeaturesProp == null || !rendererFeaturesProp.isArray)
                    throw new InvalidOperationException("m_RendererFeatures array not found.");

                // Also update the map (m_RendererFeatureMap) if it exists
                // Map stores persistent local file IDs, not transient instance IDs
                using var mapProp = so.FindProperty("m_RendererFeatureMap");
                long localId = 0;
                if (mapProp != null && !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(feature, out _, out localId))
                    throw new InvalidOperationException("Could not obtain the renderer feature's persistent local file ID.");

                rendererFeaturesProp.arraySize++;
                using var element = rendererFeaturesProp.GetArrayElementAtIndex(rendererFeaturesProp.arraySize - 1);
                element.objectReferenceValue = feature;
                if (mapProp != null)
                {
                    mapProp.arraySize++;
                    using var mapElement = mapProp.GetArrayElementAtIndex(mapProp.arraySize - 1);
                    mapElement.longValue = localId;
                }
                stage = "renderer_list";
                so.ApplyModifiedProperties();
                linked = true;

                stage = "save";
                EditorUtility.SetDirty(feature);
                EditorUtility.SetDirty(rendererData as UnityEngine.Object);
                BeforeFeatureSave?.Invoke();
                AssetDatabase.SaveAssetIfDirty(rendererData as UnityEngine.Object);

                return new
                {
                    success = true,
                    message = $"Added renderer feature '{displayName}' ({featureType.Name}).",
                    data = new
                    {
                        name = displayName,
                        type = featureType.Name,
                        instanceId = feature.GetInstanceIDCompat(),
                        verification = RenderingObservation.Renderer(rendererData, feature, initialProperties as JObject, failed),
                        changed,
                        failed,
                        renderer = selection.Describe(),
                    },
                };
            }
            catch (Exception exception)
            {
                // Native/third-party callbacks are not a transaction. Preserve any attached
                // subasset and report its identity instead of hiding it behind a generic error.
                bool persistent = feature != null && EditorUtility.IsPersistent(feature);
                return new ErrorResponse(
                    "Renderer feature creation failed. Inspect the reported state before retrying; external callback effects were not rolled back.",
                    new
                    {
                        state = attachmentStarted ? "partial_or_uncertain" : "not_attached",
                        feature_created = persistent,
                        name = feature != null ? feature.name : null,
                        type = featureType.Name,
                        instanceId = persistent ? (int?)feature.GetInstanceIDCompat() : null,
                        renderer_link_completed = linked,
                        save_completed = false,
                        prepared = changed,
                        failed,
                        failed_operation = stage,
                        exception_type = exception.GetType().Name,
                        cleanup_warnings = cleanupWarnings,
                        renderer = selection.Describe(),
                    }
                );
            }
            finally
            {
                // Later failures must not destroy a feature that was already persisted.
                if (feature != null && !EditorUtility.IsPersistent(feature))
                {
                    var disposableFeature = feature as IDisposable;
                    try
                    {
                        UnityEngine.Object.DestroyImmediate(feature);
                    }
                    catch (Exception exception)
                    {
                        cleanupWarnings.Add("destroy:" + exception.GetType().Name);
                    }
                    string disposeWarning = DisposeRemovedFeatureResources(disposableFeature);
                    if (disposeWarning != null)
                        cleanupWarnings.Add("dispose:" + disposeWarning);
                }
            }
        }

        // === feature_remove ===
        internal static object RemoveFeature(JObject @params)
        {
            var p = new ToolParams(@params);
            int? index = p.GetInt("index");
            string name = p.Get("name");

            var selectionError = RenderGraphDiagnostics.ResolveRenderer(@params, false, out var selection);
            if (selectionError != null)
                return selectionError;
            var rendererData = selection.Renderer;
            var ownershipError = GraphicsMutationGuard.Validate(rendererData, protectFile: true);
            if (ownershipError != null)
                return ownershipError;

            var featuresProp = rendererData.GetType().GetProperty("rendererFeatures", BindingFlags.Public | BindingFlags.Instance);
            if (featuresProp == null)
                return new ErrorResponse("rendererFeatures property not found.");

            var featuresList = featuresProp.GetValue(rendererData) as System.Collections.IList;
            if (featuresList == null || featuresList.Count == 0)
                return new ErrorResponse("No renderer features to remove.");

            int targetIndex = ResolveFeatureIndex(featuresList, index, name);
            if (targetIndex < 0)
                return new ErrorResponse($"Feature not found. Specify 'index' (0-{featuresList.Count - 1}) or 'name'.");

            var feature = featuresList[targetIndex] as ScriptableObject;
            string featureName = (feature != null ? feature.name : null) ?? "Unknown";
            var rendererOwner = rendererData as UnityEngine.Object;
            bool ownsFeature = false;

            // Remove from the list via SerializedObject
            using (var so = new SerializedObject(rendererData as UnityEngine.Object))
            {
                using var rendererFeaturesPropSo = so.FindProperty("m_RendererFeatures");
                if (rendererFeaturesPropSo == null || !rendererFeaturesPropSo.isArray)
                    return new ErrorResponse("m_RendererFeatures array not found.");

                ownsFeature =
                    rendererOwner != null
                    && feature != null
                    && EditorUtility.IsPersistent(rendererOwner)
                    && EditorUtility.IsPersistent(feature)
                    && AssetDatabase.IsSubAsset(feature)
                    && string.Equals(AssetDatabase.GetAssetPath(rendererOwner), AssetDatabase.GetAssetPath(feature), StringComparison.Ordinal)
                    && !UsedByAnotherRenderer(rendererOwner, feature, featuresProp);
                Undo.RecordObject(rendererOwner, "Remove Renderer Feature");
                RemoveSerializedFeatureSlot(rendererFeaturesPropSo, targetIndex);
                so.ApplyModifiedProperties();

                // Clean up the map
                using var mapProp = so.FindProperty("m_RendererFeatureMap");
                if (mapProp != null && targetIndex < mapProp.arraySize)
                {
                    mapProp.DeleteArrayElementAtIndex(targetIndex);
                    so.ApplyModifiedProperties();
                }
            }

            string cleanupErrorType = null;
            // Keep borrowed or still-referenced subassets attached to their original owner.
            // Destroy through Undo while still persistent so Undo restores the subasset identity too.
            if (
                feature != null
                && ownsFeature
                && featuresProp.GetValue(rendererData) is System.Collections.IList remainingFeatures
                && !remainingFeatures.Cast<object>().Any(remaining => ReferenceEquals(remaining, feature))
                && !SharedOutsideRendererSlots(rendererOwner, feature)
            )
            {
                var disposableFeature = feature as IDisposable;
                Undo.DestroyObjectImmediate(feature);
                cleanupErrorType = DisposeRemovedFeatureResources(disposableFeature);
            }

            EditorUtility.SetDirty(rendererData as UnityEngine.Object);
            AssetDatabase.SaveAssetIfDirty(rendererData as UnityEngine.Object);

            if (cleanupErrorType != null)
                return new
                {
                    success = true,
                    message = $"Removed renderer feature '{featureName}' at index {targetIndex}, but runtime resource cleanup failed.",
                    data = new
                    {
                        removed = true,
                        cleanupSucceeded = false,
                        renderer = selection.Describe(),
                    },
                    warnings = new[]
                    {
                        new
                        {
                            code = "renderer_feature_cleanup_failed",
                            message = "The feature was removed and saved, but its Dispose method failed. Runtime resources may remain allocated.",
                            exceptionType = cleanupErrorType,
                        },
                    },
                };

            return new
            {
                success = true,
                message = $"Removed renderer feature '{featureName}' at index {targetIndex}.",
                data = new { renderer = selection.Describe(), verification = RenderingObservation.Renderer(rendererData) },
            };
        }

        private static string DisposeRemovedFeatureResources(IDisposable feature)
        {
            try
            {
                feature?.Dispose();
                return null;
            }
            catch (Exception exception)
            {
                // The owned subasset has already been removed. A third-party cleanup failure must
                // not turn that completed mutation into a retryable error or skip saving the owner.
                // Return only the exception type; messages/stacks may disclose local asset paths.
                return exception.GetType().Name;
            }
        }

        // === feature_configure ===
        internal static object ConfigureFeature(JObject @params)
        {
            var p = new ToolParams(@params);
            int? index = p.GetInt("index");
            string name = p.Get("name");
            var propertiesToken = (p.GetRaw("properties") ?? p.GetRaw("settings")) as JObject;

            if (propertiesToken == null)
                return new ErrorResponse("'properties' (or 'settings') dict is required.");

            var selectionError = RenderGraphDiagnostics.ResolveRenderer(@params, false, out var selection);
            if (selectionError != null)
                return selectionError;
            var rendererData = selection.Renderer;
            var ownershipError = GraphicsMutationGuard.Validate(rendererData);
            if (ownershipError != null)
                return ownershipError;

            var featuresProp = rendererData.GetType().GetProperty("rendererFeatures", BindingFlags.Public | BindingFlags.Instance);
            var featuresList = featuresProp?.GetValue(rendererData) as System.Collections.IList;
            if (featuresList == null || featuresList.Count == 0)
                return new ErrorResponse("No renderer features to configure.");

            int targetIndex = ResolveFeatureIndex(featuresList, index, name);
            if (targetIndex < 0)
                return new ErrorResponse($"Feature not found. Specify 'index' (0-{featuresList.Count - 1}) or 'name'.");

            var feature = featuresList[targetIndex] as ScriptableObject;
            if (feature == null)
                return new ErrorResponse($"Feature at index {targetIndex} is null.");
            ownershipError = GraphicsMutationGuard.Validate(feature);
            if (ownershipError != null)
                return ownershipError;

            using var serialized = new SerializedObject(feature);
            if (CheckFeatureWrites(serialized, propertiesToken) is ErrorResponse duplicate)
                return duplicate;
            var result = StageFeatureProperties(serialized, propertiesToken);
            foreach (string key in result.failed)
                if (GraphicsHelpers.ContainsNull(propertiesToken[key]))
                    return new ErrorResponse($"'{key}' cannot contain null.");
            if (result.changed.Count > 0)
            {
                ownershipError = GraphicsMutationGuard.Validate(rendererData, protectFile: true) ?? GraphicsMutationGuard.Validate(feature, protectFile: true);
                if (ownershipError != null)
                    return ownershipError;
                Undo.RecordObject(feature, "Configure Renderer Feature");
                serialized.ApplyModifiedProperties();
                EditorUtility.SetDirty(feature);
                AssetDatabase.SaveAssetIfDirty(feature);
            }

            return new
            {
                success = true,
                message = $"Configured '{feature.name}': {result.changed.Count} set, {result.failed.Count} failed.",
                data = new
                {
                    result.changed,
                    result.failed,
                    verification = RenderingObservation.Renderer(rendererData, feature, propertiesToken, result.failed),
                    renderer = selection.Describe(),
                },
            };
        }

        // === feature_toggle ===
        internal static object ToggleFeature(JObject @params)
        {
            var p = new ToolParams(@params);
            int? index = p.GetInt("index");
            string name = p.Get("name");
            var activeToken = p.GetRaw("active");
            bool active = activeToken == null || activeToken.Type == JTokenType.Null ? true : p.GetBool("active");

            var selectionError = RenderGraphDiagnostics.ResolveRenderer(@params, false, out var selection);
            if (selectionError != null)
                return selectionError;
            var rendererData = selection.Renderer;
            var ownershipError = GraphicsMutationGuard.Validate(rendererData, protectFile: true);
            if (ownershipError != null)
                return ownershipError;

            var featuresProp = rendererData.GetType().GetProperty("rendererFeatures", BindingFlags.Public | BindingFlags.Instance);
            var featuresList = featuresProp?.GetValue(rendererData) as System.Collections.IList;
            if (featuresList == null || featuresList.Count == 0)
                return new ErrorResponse("No renderer features.");

            int targetIndex = ResolveFeatureIndex(featuresList, index, name);
            if (targetIndex < 0)
                return new ErrorResponse($"Feature not found. Specify 'index' or 'name'.");

            var feature = featuresList[targetIndex] as ScriptableObject;
            if (feature == null)
                return new ErrorResponse($"Feature at index {targetIndex} is null.");
            ownershipError = GraphicsMutationGuard.Validate(feature, protectFile: true);
            if (ownershipError != null)
                return ownershipError;

            // ScriptableRendererFeature.SetActive(bool) is public
            var setActiveMethod = feature.GetType().GetMethod("SetActive", BindingFlags.Public | BindingFlags.Instance);
            if (setActiveMethod == null)
                return new ErrorResponse("SetActive method not found on feature.");

            bool newState = active;
            Undo.RecordObject(feature, "Toggle Renderer Feature");
            setActiveMethod.Invoke(feature, new object[] { newState });
            EditorUtility.SetDirty(feature);
            AssetDatabase.SaveAssetIfDirty(feature);

            return new
            {
                success = true,
                message = $"Feature '{feature.name}' {(newState ? "enabled" : "disabled")}.",
                data = new
                {
                    renderer = selection.Describe(),
                    verification = RenderingObservation.Renderer(rendererData, feature, new JObject { ["m_Active"] = newState }),
                },
            };
        }

        // === feature_reorder ===
        internal static object ReorderFeatures(JObject @params)
        {
            var p = new ToolParams(@params);
            var orderToken = p.GetRaw("order") as JArray;
            if (orderToken == null)
                return new ErrorResponse("'order' parameter required (array of indices, e.g. [2, 0, 1]).");

            var selectionError = RenderGraphDiagnostics.ResolveRenderer(@params, false, out var selection);
            if (selectionError != null)
                return selectionError;
            var rendererData = selection.Renderer;
            var ownershipError = GraphicsMutationGuard.Validate(rendererData, protectFile: true);
            if (ownershipError != null)
                return ownershipError;

            var featuresProp = rendererData.GetType().GetProperty("rendererFeatures", BindingFlags.Public | BindingFlags.Instance);
            var featuresList = featuresProp?.GetValue(rendererData) as System.Collections.IList;
            if (featuresList == null || featuresList.Count == 0)
                return new ErrorResponse("No renderer features to reorder.");

            var newOrder = orderToken.Select(t => t.ReadScalar<int>()).ToList();
            if (newOrder.Count != featuresList.Count)
                return new ErrorResponse($"Order array length ({newOrder.Count}) must match feature count ({featuresList.Count}).");

            // Validate all indices are present
            var sorted = newOrder.OrderBy(x => x).ToList();
            for (int i = 0; i < sorted.Count; i++)
            {
                if (sorted[i] != i)
                    return new ErrorResponse("Order array must contain each index exactly once (0 to N-1).");
            }

            Undo.RecordObject(rendererData as UnityEngine.Object, "Reorder Renderer Features");

            using (var so = new SerializedObject(rendererData as UnityEngine.Object))
            {
                using var rendererFeaturesPropSo = so.FindProperty("m_RendererFeatures");
                if (rendererFeaturesPropSo == null)
                    return new ErrorResponse("m_RendererFeatures property not found.");

                // Read current features
                var current = new UnityEngine.Object[featuresList.Count];
                for (int i = 0; i < featuresList.Count; i++)
                {
                    using var element = rendererFeaturesPropSo.GetArrayElementAtIndex(i);
                    current[i] = element.objectReferenceValue;
                }

                // Apply new order
                for (int i = 0; i < newOrder.Count; i++)
                {
                    using var element = rendererFeaturesPropSo.GetArrayElementAtIndex(i);
                    element.objectReferenceValue = current[newOrder[i]];
                }

                // Also reorder the feature map to keep it in sync
                using var mapProp = so.FindProperty("m_RendererFeatureMap");
                if (mapProp != null && mapProp.arraySize == featuresList.Count)
                {
                    var currentMap = new long[featuresList.Count];
                    for (int i = 0; i < featuresList.Count; i++)
                    {
                        using var element = mapProp.GetArrayElementAtIndex(i);
                        currentMap[i] = element.longValue;
                    }
                    for (int i = 0; i < newOrder.Count; i++)
                    {
                        using var element = mapProp.GetArrayElementAtIndex(i);
                        element.longValue = currentMap[newOrder[i]];
                    }
                }

                so.ApplyModifiedProperties();
            }

            EditorUtility.SetDirty(rendererData as UnityEngine.Object);
            AssetDatabase.SaveAssetIfDirty(rendererData as UnityEngine.Object);

            return new
            {
                success = true,
                message = $"Reordered {featuresList.Count} renderer features.",
                data = new { renderer = selection.Describe(), verification = RenderingObservation.Renderer(rendererData) },
            };
        }

        private static ErrorResponse ValidateStringParameter(ToolParams parameters, string key)
        {
            var token = parameters.GetRaw(key);
            return token != null && token.Type != JTokenType.Null && token.Type != JTokenType.String
                ? new ErrorResponse($"'{key}' must be a string or null.")
                : null;
        }

        // ==================== Helpers ====================

        private static void RemoveSerializedFeatureSlot(SerializedProperty features, int index)
        {
            int previousSize = features.arraySize;
            features.DeleteArrayElementAtIndex(index);
            // An occupied ObjectReference can be cleared first; an empty slot shrinks immediately.
            if (features.arraySize == previousSize)
                features.DeleteArrayElementAtIndex(index);
        }

        private static Type ResolveFeatureType(string typeName)
        {
            EnsureTypes();
            if (_scriptableRendererFeatureType == null)
                return null;

            var derivedTypes = TypeCache.GetTypesDerivedFrom(_scriptableRendererFeatureType);
            foreach (var t in derivedTypes)
            {
                if (t.IsAbstract)
                    continue;
                if (string.Equals(t.Name, typeName, StringComparison.OrdinalIgnoreCase))
                    return t;
            }

            // Try partial match (e.g., "FullScreenPass" matches "FullScreenPassRendererFeature")
            foreach (var t in derivedTypes)
            {
                if (t.IsAbstract)
                    continue;
                if (t.Name.StartsWith(typeName, StringComparison.OrdinalIgnoreCase))
                    return t;
            }

            return null;
        }

        private static List<Type> GetAvailableFeatureTypes()
        {
            EnsureTypes();
            if (_scriptableRendererFeatureType == null)
                return new List<Type>();

            return TypeCache.GetTypesDerivedFrom(_scriptableRendererFeatureType).Where(t => !t.IsAbstract && !t.IsGenericType).OrderBy(t => t.Name).ToList();
        }

        private static int ResolveFeatureIndex(System.Collections.IList featuresList, int? index, string name)
        {
            if (index.HasValue && (index.Value < 0 || index.Value >= featuresList.Count))
                return -1;
            if (name == null)
                return index ?? -1;
            if (name.Length == 0)
                return -1;

            int[] Match(bool displayName) =>
                Enumerable
                    .Range(0, featuresList.Count)
                    .Where(i =>
                        featuresList[i] is ScriptableObject feature
                        && feature != null
                        && string.Equals(displayName ? feature.name : feature.GetType().Name, name, StringComparison.OrdinalIgnoreCase)
                    )
                    .Take(2)
                    .ToArray();
            var matches = Match(true);
            if (matches.Length == 0)
                matches = Match(false);
            return matches.Length == 1 && (!index.HasValue || index.Value == matches[0]) ? matches[0] : -1;
        }

        private static Dictionary<string, object> GetFeatureProperties(ScriptableObject feature)
        {
            var props = new Dictionary<string, object>();
            using (var so = new SerializedObject(feature))
            {
                using var iterator = so.GetIterator();
                if (iterator.NextVisible(true)) // Enter children
                {
                    do
                    {
                        // Skip Unity internal properties
                        if (iterator.name == "m_Script" || iterator.name == "m_ObjectHideFlags" || iterator.name == "m_Name")
                            continue;

                        props[iterator.name] = GraphicsHelpers.ReadSerializedValue(iterator);
                    } while (iterator.NextVisible(false));
                }
            }
            return props;
        }

        private static SerializedProperty FindFeatureProperty(SerializedObject serialized, string key) =>
            serialized.FindProperty(key) ?? serialized.FindProperty($"settings.{key}");

        internal static ErrorResponse CheckFeatureWrites(SerializedObject serialized, JObject properties)
        {
            string ResolvePath(string key)
            {
                using var property = FindFeatureProperty(serialized, key);
                return property?.propertyPath;
            }
            return ToolParams.RejectDuplicateWrites(properties.Properties(), ResolvePath);
        }

        private static (List<string> changed, List<string> failed) StageFeatureProperties(SerializedObject so, JObject propertiesToken)
        {
            var changed = new List<string>();
            var failed = new List<string>();

            foreach (var prop in propertiesToken.Properties())
            {
                using var property = FindFeatureProperty(so, prop.Name);
                if (property != null && GraphicsHelpers.SetSerializedValue(property, prop.Value))
                    changed.Add(prop.Name);
                else
                    failed.Add(prop.Name);
            }

            return (changed, failed);
        }

        private static SerializedProperty FindMaterialSlot(SerializedObject serialized) =>
            serialized.FindProperty("m_PassMaterial") ?? serialized.FindProperty("passMaterial");

        private static bool TrySetMaterial(ScriptableObject feature, Material material)
        {
            using (var so = new SerializedObject(feature))
            {
                // FullScreenPassRendererFeature uses "m_PassMaterial" or "passMaterial"
                using var matProp = FindMaterialSlot(so);
                if (matProp != null && matProp.propertyType == SerializedPropertyType.ObjectReference)
                {
                    matProp.objectReferenceValue = material;
                    so.ApplyModifiedProperties();
                    return true;
                }
                return false;
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Tools.Graphics
{
    internal static class VolumeOps
    {
        // === volume_create ===
        // Params: name (string), is_global (bool, default true), weight (float, default 1),
        //         priority (float, default 0), profile_path (string, optional - path to save VolumeProfile asset),
        //         effects (array of {type, ...params}, optional - effects to add immediately)
        internal static object CreateVolume(JObject @params)
        {
            var p = new ToolParams(@params);
            if (p.RefuseIgnored("volume_create", "position", "size") is ErrorResponse ignored)
                return ignored;
            var nameError = ValidateStringParameter(p, "name");
            if (nameError != null)
                return nameError;
            string name = p.Get("name") ?? "Volume";
            bool isGlobal = p.GetBool("is_global", true);
            float weight = p.GetFloat("weight") ?? 1.0f;
            float priority = p.GetFloat("priority") ?? 0f;
            var profilePathError = ValidateStringParameter(p, "profile_path");
            if (profilePathError != null)
                return profilePathError;
            string profilePath = p.Get("profile_path");
            if (!string.IsNullOrEmpty(profilePath))
            {
                if (!profilePath.EndsWith(".asset", StringComparison.OrdinalIgnoreCase))
                    profilePath += ".asset";
                try
                {
                    profilePath = AssetPathUtility.GetContainedAssetPath(profilePath);
                }
                catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException)
                {
                    return new ErrorResponse($"Invalid profile_path: {ex.Message}");
                }
            }

            UnityEngine.Object profile = null;
            if (!string.IsNullOrEmpty(profilePath))
            {
                var existing = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(profilePath);
                if (existing != null)
                {
                    if (!GraphicsHelpers.VolumeProfileType.IsInstanceOfType(existing))
                        return new ErrorResponse($"Asset at '{profilePath}' is not a VolumeProfile.");
                    var ownershipError = GraphicsMutationGuard.Validate(existing);
                    if (ownershipError != null)
                        return ownershipError;
                    profile = existing;
                }
                else if (AssetPathUtility.IsAssetDestinationOccupied(profilePath))
                    return new ErrorResponse($"A file already exists at '{profilePath}' and could not be loaded as a VolumeProfile.");
            }

            var effects = p.GetRaw("effects");
            if (effects != null && effects.Type != JTokenType.Null && effects is not JArray)
                return new ErrorResponse("'effects' must be an array of effect definitions.");

            using var folders = new AssetFolderScope();
            GameObject go = null;
            UnityEngine.Object allocatedProfile = null;
            UnityEngine.Object stagedProfile = null;
            var addedEffects = new List<string>();
            bool completed = false;
            try
            {
                if (effects is JArray definitions && definitions.Count > 0)
                {
                    stagedProfile = ScriptableObject.CreateInstance(GraphicsHelpers.VolumeProfileType);
                    var error = PrepareInitialEffects(stagedProfile, profile, definitions, addedEffects);
                    if (error != null)
                        return error;
                }
                go = new GameObject(name);
                MCPForUnity.Editor.Helpers.SceneEditing.ParentInCurrentStage(go);
                Undo.RegisterCreatedObjectUndo(go, $"Create Volume '{name}'");

                // Add Volume component via reflection
                var volumeComp = go.AddComponent(GraphicsHelpers.VolumeType);
                if (volumeComp == null)
                    return new ErrorResponse("Could not add Volume component.");

                // Set properties via reflection
                SetProperty(volumeComp, "isGlobal", isGlobal);
                SetProperty(volumeComp, "weight", weight);
                SetProperty(volumeComp, "priority", priority);

                if (profile == null)
                {
                    allocatedProfile = ScriptableObject.CreateInstance(GraphicsHelpers.VolumeProfileType);
                    profile = allocatedProfile;
                    if (profile == null)
                        return new ErrorResponse("Could not create VolumeProfile.");
                    if (!string.IsNullOrEmpty(profilePath))
                    {
                        folders.EnsureParentDirectory(profilePath);
                        if (AssetPathUtility.IsAssetDestinationOccupied(profilePath))
                            return new ErrorResponse($"VolumeProfile path '{profilePath}' is occupied.");
                        AssetDatabase.CreateAsset(allocatedProfile, profilePath);
                        if (!AssetDatabase.Contains(allocatedProfile) || AssetDatabase.GetAssetPath(allocatedProfile) != profilePath)
                            return new ErrorResponse($"Failed to create VolumeProfile asset at '{profilePath}'.");
                    }
                }

                var profileOwnershipError = GraphicsMutationGuard.Validate(profile);
                if (profileOwnershipError != null)
                    return profileOwnershipError;
                SetProperty(volumeComp, "sharedProfile", profile);

                if (stagedProfile != null)
                {
                    var destination = (System.Collections.IList)GetProperty(profile, "components");
                    foreach (UnityEngine.Object effect in (System.Collections.IList)GetProperty(stagedProfile, "components"))
                    {
                        destination.Add(effect);
                        PersistAddedEffect(profile, effect);
                    }
                    SetProperty(profile, "isDirty", true);
                    EditorUtility.SetDirty(profile);
                }

                GraphicsHelpers.MarkDirty(volumeComp);
                folders.Complete();
                completed = true;

                return new
                {
                    success = true,
                    message = $"Created {(isGlobal ? "global" : "local")} Volume '{name}'"
                        + (addedEffects.Count > 0 ? $" with effects: {string.Join(", ", addedEffects)}" : ""),
                    data = new
                    {
                        instanceID = go.GetInstanceIDCompat(),
                        isGlobal,
                        weight,
                        priority,
                        profilePath = profilePath ?? "(embedded)",
                        effects = addedEffects,
                        verification = RenderingObservation.Read(volumeComp, "isGlobal", "weight", "priority", "sharedProfile"),
                    },
                };
            }
            finally
            {
                if (stagedProfile != null)
                {
                    var prepared = (System.Collections.IList)GetProperty(stagedProfile, "components");
                    if (completed)
                        prepared.Clear(); // The destination profile now owns these effects.
                    else if (go != null && profile != null && GetProperty(profile, "components") is System.Collections.IList destination)
                    {
                        foreach (UnityEngine.Object effect in prepared)
                        {
                            destination.Remove(effect);
                            if (effect != null && AssetDatabase.Contains(effect) && AssetDatabase.GetAssetPath(effect) == profilePath)
                                AssetDatabase.RemoveObjectFromAsset(effect);
                        }
                    }
                    DestroyTransientProfile(stagedProfile);
                }
                if (!completed)
                {
                    if (go != null)
                        UnityEngine.Object.DestroyImmediate(go);
                    if (allocatedProfile != null && !string.IsNullOrEmpty(profilePath) && AssetDatabase.LoadMainAssetAtPath(profilePath) == allocatedProfile)
                        AssetDatabase.DeleteAsset(profilePath);
                    DestroyTransientProfile(allocatedProfile);
                }
            }
        }

        private static ErrorResponse PrepareInitialEffects(UnityEngine.Object staging, UnityEngine.Object destination, JArray definitions, List<string> names)
        {
            var types = new HashSet<Type>();
            if (GetProperty(destination, "components") is System.Collections.IList existing)
                foreach (var effect in existing)
                    if (effect != null)
                        types.Add(effect.GetType());
            var add = GraphicsHelpers.VolumeProfileType.GetMethod("Add", new[] { typeof(Type), typeof(bool) });
            if (add == null)
                return new ErrorResponse("Could not find VolumeProfile.Add method.");
            foreach (var entry in definitions)
            {
                if (entry is not JObject definition || definition["type"]?.Type != JTokenType.String)
                    return new ErrorResponse($"'{entry.Path}' requires an effect definition with a string 'type'.");
                string name = (string)definition["type"];
                var type = GraphicsHelpers.ResolveVolumeComponentType(name);
                if (type == null)
                    return new ErrorResponse($"Effect type '{name}' not found.");
                if (!types.Add(type))
                    return new ErrorResponse($"VolumeProfile already contains effect '{name}' or the request lists it more than once.");

                var fields = definition.Properties().Where(property => property.Name != "type");
                if (definition["parameters"] != null)
                {
                    if (definition["parameters"] is not JObject nested || fields.Any(property => property.Name != "parameters"))
                        return new ErrorResponse($"Effect '{name}' requires either flat parameter fields or a 'parameters' object.");
                    fields = nested.Properties();
                }
                if (ToolParams.RejectDuplicateWrites(fields, key => ResolveVolumeField(type, key)?.Name) is ErrorResponse duplicate)
                    return duplicate;
                var component = add.Invoke(staging, new object[] { type, true });
                if (component == null)
                    return new ErrorResponse($"Failed to create effect '{name}'.");
                foreach (var field in fields)
                    if (!SetVolumeParameter(component, field.Name, field.Value))
                        return new ErrorResponse($"Invalid parameter '{field.Name}' on effect '{name}'.");
                names.Add(name);
            }
            return null;
        }

        // === volume_add_effect ===
        // Params: target (string/int), effect (string - type name like "Bloom")
        internal static object AddEffect(JObject @params)
        {
            var p = new ToolParams(@params);
            string effectName = p.Get("effect");
            if (string.IsNullOrEmpty(effectName))
                return new ErrorResponse("'effect' parameter is required (e.g., 'Bloom', 'Vignette').");

            var volume = GraphicsHelpers.FindVolume(@params, out var targetError);
            if (targetError != null)
                return targetError;
            var ownershipError = GraphicsMutationGuard.Validate(volume);
            if (ownershipError != null)
                return ownershipError;

            var effectType = GraphicsHelpers.ResolveVolumeComponentType(effectName);
            if (effectType == null)
            {
                var available = GraphicsHelpers.GetAvailableEffectTypes().Select(t => t.Name).ToList();
                return new ErrorResponse($"Effect type '{effectName}' not found. Available: {string.Join(", ", available.Take(20))}");
            }

            var profile = GetProperty(volume, "sharedProfile");
            if (profile == null)
                return new ErrorResponse("Volume has no profile assigned.");
            ownershipError = GraphicsMutationGuard.Validate(profile);
            if (ownershipError != null)
                return ownershipError;

            // Check if effect already exists
            var components = GetProperty(profile, "components") as System.Collections.IList;
            if (components != null)
            {
                foreach (var comp in components)
                {
                    if (comp != null && comp.GetType() == effectType)
                        return new ErrorResponse($"Effect '{effectName}' already exists on this Volume. Use volume_set_effect to modify it.");
                }
            }

            // profile.Add(effectType, true) -- 'true' means override all params
            var addMethod = GraphicsHelpers.VolumeProfileType.GetMethod("Add", new[] { typeof(Type), typeof(bool) });
            if (addMethod == null)
                return new ErrorResponse("Could not find VolumeProfile.Add method.");

            var component = addMethod.Invoke(profile, new object[] { effectType, true });
            if (component == null)
                return new ErrorResponse($"Failed to add effect '{effectName}'.");

            PersistAddedEffect(profile, component);

            if (profile is UnityEngine.Object profileObj)
                EditorUtility.SetDirty(profileObj);
            GraphicsHelpers.MarkDirty(volume);

            var owner = volume != null ? volume.gameObject : null;
            return new
            {
                success = true,
                message = $"Added '{effectName}' to Volume '{(owner != null ? owner.name : null)}'.",
                data = new
                {
                    effect = effectName,
                    volumeInstanceID = owner != null ? (int?)owner.GetInstanceIDCompat() : null,
                    verification = RenderingObservation.Read(component as UnityEngine.Object, "active"),
                },
            };
        }

        // === volume_set_effect ===
        // Params: target (string/int), effect (string), parameters (dict of field->value)
        internal static object SetEffect(JObject @params)
        {
            var p = new ToolParams(@params);
            string effectName = p.Get("effect");
            if (string.IsNullOrEmpty(effectName))
                return new ErrorResponse("'effect' parameter is required.");

            var volume = GraphicsHelpers.FindVolume(@params, out var targetError);
            if (targetError != null)
                return targetError;
            var ownershipError = GraphicsMutationGuard.Validate(volume);
            if (ownershipError != null)
                return ownershipError;

            var profile = GetProperty(volume, "sharedProfile");
            if (profile == null)
                return new ErrorResponse("Volume has no profile assigned.");
            ownershipError = GraphicsMutationGuard.Validate(profile);
            if (ownershipError != null)
                return ownershipError;

            var effectType = GraphicsHelpers.ResolveVolumeComponentType(effectName);
            if (effectType == null)
                return new ErrorResponse($"Effect type '{effectName}' not found.");

            // Find the effect component in the profile
            var components = GetProperty(profile, "components") as System.Collections.IList;
            if (components == null)
                return new ErrorResponse("Could not read profile components.");

            object targetComponent = null;
            foreach (var comp in components)
            {
                if (comp != null && comp.GetType() == effectType)
                {
                    targetComponent = comp;
                    break;
                }
            }

            if (targetComponent == null)
                return new ErrorResponse($"Effect '{effectName}' not found on this Volume. Use volume_add_effect first.");

            ownershipError = GraphicsMutationGuard.Validate(targetComponent);
            if (ownershipError != null)
                return ownershipError;

            if (
                !(targetComponent is UnityEngine.Object effectOwner)
                || !(profile is UnityEngine.Object profileOwner)
                || !string.Equals(AssetDatabase.GetAssetPath(effectOwner), AssetDatabase.GetAssetPath(profileOwner), StringComparison.Ordinal)
            )
                return new ErrorResponse("The selected volume effect belongs to a different asset than the profile.");

            // Set parameters
            var parameters = p.GetRaw("parameters") as JObject;
            if (parameters == null)
                return new ErrorResponse("'parameters' dict is required.");

            if (ToolParams.RejectDuplicateWrites(parameters.Properties(), key => ResolveVolumeField(effectType, key)?.Name) is ErrorResponse duplicate)
                return duplicate;
            var setParams = new List<string>();
            var failedParams = new List<string>();
            foreach (var prop in parameters.Properties())
            {
                if (SetVolumeParameter(targetComponent, prop.Name, prop.Value))
                    setParams.Add(prop.Name);
                else
                    failedParams.Add(prop.Name);
            }

            if (setParams.Count > 0)
            {
                EditorUtility.SetDirty(effectOwner);
                EditorUtility.SetDirty(profileOwner);
            }

            var msg = $"Set {setParams.Count} parameter(s) on '{effectName}'";
            if (failedParams.Count > 0)
                msg += $". Failed: {string.Join(", ", failedParams)}";

            return new
            {
                success = setParams.Count > 0 || failedParams.Count == 0,
                message = msg,
                data = new
                {
                    effect = effectName,
                    set = setParams,
                    failed = failedParams,
                    verification = RenderingObservation.Volume(profile as UnityEngine.Object, targetComponent as UnityEngine.Object, parameters, failedParams),
                    outcome = failedParams.Count > 0 ? (setParams.Count > 0 ? "partial" : "all_failed") : (setParams.Count > 0 ? "applied" : "no_changes"),
                },
            };
        }

        // === volume_remove_effect ===
        // Params: target, effect
        internal static object RemoveEffect(JObject @params)
        {
            var p = new ToolParams(@params);
            string effectName = p.Get("effect");
            if (string.IsNullOrEmpty(effectName))
                return new ErrorResponse("'effect' parameter is required.");

            var volume = GraphicsHelpers.FindVolume(@params, out var targetError);
            if (targetError != null)
                return targetError;
            var ownershipError = GraphicsMutationGuard.Validate(volume);
            if (ownershipError != null)
                return ownershipError;

            var effectType = GraphicsHelpers.ResolveVolumeComponentType(effectName);
            if (effectType == null)
                return new ErrorResponse($"Effect type '{effectName}' not found.");

            var profile = GetProperty(volume, "sharedProfile");
            if (profile == null)
                return new ErrorResponse("Volume has no profile.");
            ownershipError = GraphicsMutationGuard.Validate(profile);
            if (ownershipError != null)
                return ownershipError;

            // Check if effect exists before removing
            var components = GetProperty(profile, "components") as System.Collections.IList;
            if (components == null || !components.Cast<object>().Any(component => component?.GetType() == effectType))
                return new ErrorResponse($"Effect '{effectName}' not found on this Volume.");

            var removeMethod = GraphicsHelpers.VolumeProfileType.GetMethod("Remove", new[] { typeof(Type) });
            if (removeMethod == null)
                return new ErrorResponse("Could not find VolumeProfile.Remove method.");

            // An effect subasset can also be referenced by other profiles, scenes, or custom assets.
            // Remove only this profile's link, preserving the component's persistent identity.
            var profileOwner = (UnityEngine.Object)profile;
            Undo.RegisterCompleteObjectUndo(profileOwner, "Remove Volume Effect");
            removeMethod.Invoke(profile, new object[] { effectType });
            EditorUtility.SetDirty(profileOwner);
            GraphicsHelpers.MarkDirty(volume);

            return new
            {
                success = true,
                message = $"Removed '{effectName}' from Volume.",
                data = new { effect = effectName, verification = RenderingObservation.Read(profile as UnityEngine.Object, "components") },
            };
        }

        // === volume_get_info ===
        // Params: target (optional -- if omitted, returns info for all volumes)
        internal static object GetInfo(JObject @params)
        {
            var volume = GraphicsHelpers.FindVolume(@params, out var targetError, requireUnique: false);
            if (targetError != null)
                return targetError;

            var info = BuildVolumeInfo(volume);
            return new
            {
                success = true,
                message = $"Volume info for '{(volume != null ? volume.gameObject.name : null)}'.",
                data = info,
            };
        }

        // === volume_set_properties ===
        // Params: target, weight, priority, is_global, blend_distance
        //         OR properties dict with those keys
        internal static object SetProperties(JObject @params)
        {
            var p = new ToolParams(@params);
            var volume = GraphicsHelpers.FindVolume(@params, out var targetError);
            if (targetError != null)
                return targetError;
            var ownershipError = GraphicsMutationGuard.Validate(volume);
            if (ownershipError != null)
                return ownershipError;

            if (GameObjectLookup.EligibleSceneObject(volume.gameObject, true, restrictToCurrentStage: false) == null)
                return new ErrorResponse("Volume properties require a component in a loaded scene.");

            if (p.GetRaw("properties") is JToken input && input.Type != JTokenType.Null)
            {
                if (input is not JObject properties)
                    return new ErrorResponse("'properties' must be an object.");
                try
                {
                    ToolParams.CheckKeys(properties, "properties", "weight", "priority", "is_global", "isGlobal", "blend_distance", "blendDistance");
                }
                catch (ArgumentException ex)
                {
                    return new ErrorResponse(ex.Message);
                }

                var merged = new JObject(@params);
                p = new ToolParams(merged);
                foreach (var prop in properties.Properties())
                {
                    if (p.Has(prop.Name) && !JToken.DeepEquals(p.GetRaw(prop.Name), prop.Value))
                        return new ErrorResponse($"Conflicting values for '{prop.Name}'.");
                    merged[prop.Name] = prop.Value;
                }
            }

            var weight = p.GetFloat("weight");
            var priority = p.GetFloat("priority");
            bool? isGlobal = p.Has("is_global") ? p.GetBool("is_global") : null;
            var blendDist = p.GetFloat("blend_distance");
            if (!weight.HasValue && !priority.HasValue && !isGlobal.HasValue && !blendDist.HasValue)
                return new ErrorResponse("No properties specified. Use: weight, priority, is_global, blend_distance.");

            Undo.RecordObject(volume as UnityEngine.Object, "Set Volume Properties");
            var changed = new List<string>();
            if (weight.HasValue)
            {
                SetProperty(volume, "weight", weight.Value);
                changed.Add("weight");
            }

            if (priority.HasValue)
            {
                SetProperty(volume, "priority", priority.Value);
                changed.Add("priority");
            }

            if (isGlobal.HasValue)
            {
                SetProperty(volume, "isGlobal", isGlobal.Value);
                changed.Add("isGlobal");
            }

            if (blendDist.HasValue)
            {
                SetProperty(volume, "blendDistance", blendDist.Value);
                changed.Add("blendDistance");
            }

            PrefabUtility.RecordPrefabInstancePropertyModifications(volume as UnityEngine.Object);
            GraphicsHelpers.MarkDirty(volume);
            return new
            {
                success = true,
                message = $"Updated Volume properties: {string.Join(", ", changed)}",
                data = new { changed, verification = RenderingObservation.Read(volume as UnityEngine.Object, changed.ToArray()) },
            };
        }

        // === volume_list_effects ===
        // No params needed -- lists all available VolumeComponent types
        internal static object ListEffects(JObject @params)
        {
            var types = GraphicsHelpers.GetAvailableEffectTypes();
            var effectList = types
                .Select(t => new
                {
                    name = t.Name,
                    fullName = t.FullName,
                    ns = t.Namespace,
                })
                .ToList();

            return new
            {
                success = true,
                message = $"Found {effectList.Count} available volume effects.",
                data = new { pipeline = GraphicsHelpers.GetPipelineName(), effects = effectList },
            };
        }

        // === volume_create_profile ===
        // Params: path (string -- asset path like "Assets/Settings/MyProfile.asset")
        internal static object CreateProfile(JObject @params)
        {
            var p = new ToolParams(@params);
            if (p.RefuseIgnored("volume_create_profile", "name", "effects") is ErrorResponse ignored)
                return ignored;
            var pathError = ValidateStringParameter(p, "path");
            if (pathError != null)
                return pathError;
            string path = p.Get("path");
            if (string.IsNullOrEmpty(path))
                return new ErrorResponse("'path' parameter is required (e.g., 'Settings/MyProfile' or 'Assets/Settings/MyProfile.asset').");

            if (!path.EndsWith(".asset", StringComparison.OrdinalIgnoreCase))
                path += ".asset";
            try
            {
                path = AssetPathUtility.GetContainedAssetPath(path);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException)
            {
                return new ErrorResponse($"Invalid path: {ex.Message}");
            }

            if (AssetPathUtility.IsAssetDestinationOccupied(path))
                return new ErrorResponse($"An asset or file already exists at '{path}'.");

            using var folders = new AssetFolderScope();
            UnityEngine.Object profile = null;
            try
            {
                profile = ScriptableObject.CreateInstance(GraphicsHelpers.VolumeProfileType);
                if (profile == null)
                    return new ErrorResponse("Could not create VolumeProfile.");
                folders.EnsureParentDirectory(path);
                if (AssetPathUtility.IsAssetDestinationOccupied(path))
                    return new ErrorResponse($"VolumeProfile path '{path}' is occupied.");
                AssetDatabase.CreateAsset(profile, path);
                if (!AssetDatabase.Contains(profile) || AssetDatabase.GetAssetPath(profile) != path)
                    return new ErrorResponse($"Failed to create VolumeProfile asset at '{path}'.");
                var ownershipError = GraphicsMutationGuard.Validate(profile, requirePersistent: true);
                if (ownershipError != null)
                    return ownershipError;
                AssetDatabase.SaveAssetIfDirty(profile);
                folders.Complete();

                return new
                {
                    success = true,
                    message = $"Created VolumeProfile at '{path}'.",
                    data = new { path, verification = RenderingObservation.Read(profile, "components") },
                };
            }
            finally
            {
                DestroyTransientProfile(profile);
            }
        }

        // VolumeProfile.Add allocates a new component but does not add it to an asset file.
        private static void PersistAddedEffect(object profile, object component)
        {
            if (!(profile is UnityEngine.Object profileObj) || !AssetDatabase.Contains(profileObj) || !(component is UnityEngine.Object componentObj))
                return;

            try
            {
                if (GraphicsMutationGuard.Validate(profileObj, requirePersistent: true) != null)
                    throw new InvalidOperationException("Create an editable VolumeProfile copy under Assets and assign it before adding effects.");
                AssetDatabase.AddObjectToAsset(componentObj, profileObj);
                if (!AssetDatabase.Contains(componentObj) || AssetDatabase.GetAssetPath(componentObj) != AssetDatabase.GetAssetPath(profileObj))
                    throw new InvalidOperationException("Failed to persist the added Volume effect in its profile asset.");
                EditorUtility.SetDirty(componentObj);
            }
            finally
            {
                // A failed addition may leave the new transient in the profile's managed list.
                // Remove only that exact reference, retaining actually persisted components.
                if (!AssetDatabase.Contains(componentObj))
                {
                    if (GetProperty(profile, "components") is System.Collections.IList components)
                    {
                        for (int i = components.Count - 1; i >= 0; i--)
                            if (ReferenceEquals(components[i], component))
                                components.RemoveAt(i);
                    }
                    UnityEngine.Object.DestroyImmediate(componentObj);
                }
            }
        }

        // Only a newly allocated profile is passed here. Borrowed and persisted assets are retained.
        private static void DestroyTransientProfile(UnityEngine.Object profile)
        {
            if (profile == null || AssetDatabase.Contains(profile))
                return;
            if (GetProperty(profile, "components") is System.Collections.IList components)
            {
                foreach (var component in components)
                    if (component is UnityEngine.Object obj && obj != null && !AssetDatabase.Contains(obj))
                        UnityEngine.Object.DestroyImmediate(obj);
            }
            UnityEngine.Object.DestroyImmediate(profile);
        }

        // === ListVolumes (used by VolumesResource) ===
        internal static object ListVolumes(JObject @params)
        {
            if (!GraphicsHelpers.HasVolumeSystem)
                return new
                {
                    success = true,
                    message = "Volume system not available.",
                    data = new { volumes = new List<object>() },
                };

            var allVolumes = UnityFindObjectsCompat.FindAll(GraphicsHelpers.VolumeType);
            var volumeList = new List<object>();
            var profileEffects = new Dictionary<object, List<object>>(ProfileReferenceComparer.Instance);

            foreach (Component vol in allVolumes)
            {
                volumeList.Add(BuildVolumeInfo(vol, profileEffects));
            }

            return new
            {
                success = true,
                message = $"Found {volumeList.Count} volume(s).",
                data = new { pipeline = GraphicsHelpers.GetPipelineName(), volumes = volumeList },
            };
        }

        // --- Helper: Build info object for a single Volume ---
        private static object BuildVolumeInfo(object volumeComponent, Dictionary<object, List<object>> profileEffects = null)
        {
            var comp = volumeComponent as Component;
            if (comp == null)
                return null;

            bool isGlobal = GetPropertyValue<bool>(volumeComponent, "isGlobal", true);
            float weight = GetPropertyValue<float>(volumeComponent, "weight", 1f);
            float priority = GetPropertyValue<float>(volumeComponent, "priority", 0f);
            float blendDistance = GetPropertyValue<float>(volumeComponent, "blendDistance", 0f);

            var profile = GetProperty(volumeComponent, "sharedProfile");
            string profileName = profile is UnityEngine.Object profileObj2 ? profileObj2.name : null;
            string profilePath = profile is UnityEngine.Object po ? AssetDatabase.GetAssetPath(po) : null;

            return new
            {
                name = comp.gameObject.name,
                instance_id = comp.gameObject.GetInstanceIDCompat(),
                component_instance_id = comp.GetInstanceIDCompat(),
                is_global = isGlobal,
                weight,
                priority,
                blend_distance = blendDistance,
                profile = profileName,
                profile_path = profilePath ?? "",
                effects = BuildProfileEffects(profile, profileEffects),
            };
        }

        private static List<object> BuildProfileEffects(object profile, Dictionary<object, List<object>> profileEffects = null)
        {
            if (profile != null && profileEffects != null && profileEffects.TryGetValue(profile, out var cached))
                return cached;

            var effectsList = new List<object>();
            if (profile != null)
            {
                var components = GetProperty(profile, "components") as System.Collections.IList;
                if (components != null)
                {
                    foreach (var effect in components)
                    {
                        if (effect == null)
                            continue;
                        var effectType = effect.GetType();
                        bool active = GetPropertyValue<bool>(effect, "active", true);

                        // Collect overridden parameters
                        var overriddenParams = new List<string>();
                        foreach (var field in effectType.GetFields(BindingFlags.Public | BindingFlags.Instance))
                        {
                            var fieldValue = field.GetValue(effect);
                            if (fieldValue == null)
                                continue;
                            var overrideProp = fieldValue.GetType().GetProperty("overrideState");
                            if (overrideProp != null)
                            {
                                bool overridden = (bool)overrideProp.GetValue(fieldValue);
                                if (overridden)
                                    overriddenParams.Add(field.Name);
                            }
                        }

                        effectsList.Add(
                            new
                            {
                                type = effectType.Name,
                                active,
                                overridden_params = overriddenParams,
                            }
                        );
                    }
                }
            }

            if (profile != null && profileEffects != null)
                profileEffects.Add(profile, effectsList);
            return effectsList;
        }

#if UNITY_7000_0_OR_NEWER
        [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
        private sealed class ProfileReferenceComparer : IEqualityComparer<object>
        {
            internal static readonly ProfileReferenceComparer Instance = new ProfileReferenceComparer();

            public new bool Equals(object x, object y) => ReferenceEquals(x, y);

            public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
        }

        private static FieldInfo ResolveVolumeField(Type type, string key)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
            return string.IsNullOrEmpty(key) ? null : type.GetField(key, flags) ?? type.GetField(StringCaseUtility.ToCamelCase(key), flags);
        }

        // --- Helper: Set a VolumeParameter field value via reflection ---
        // VolumeParameter<T> has: overrideState (bool), value (T)
        internal static bool SetVolumeParameter(object component, string fieldName, JToken value)
        {
            if (component == null || string.IsNullOrEmpty(fieldName))
                return false;

            if (component is UnityEngine.Object && GraphicsMutationGuard.Validate(component) != null)
                return false;

            var field = ResolveVolumeField(component.GetType(), fieldName);
            if (field == null)
                return false;

            var param = field.GetValue(component);
            if (param == null)
                return false;

            // Set value with type conversion, then enable override on success
            var valueProp = param.GetType().GetProperty("value");
            if (valueProp == null)
                return false;

            try
            {
                object converted = ConvertToParameterType(value, valueProp.PropertyType);
                valueProp.SetValue(param, converted);

                var overrideProp = param.GetType().GetProperty("overrideState");
                if (overrideProp != null)
                    overrideProp.SetValue(param, true);

                return true;
            }
            catch (Exception ex)
            {
                McpLog.Warn($"[VolumeOps] Failed to set '{fieldName}': {ex.Message}");
                return false;
            }
        }

        // --- Helper: Convert JToken to target parameter type ---
        private static object ConvertToParameterType(JToken value, Type targetType)
        {
            if (value == null || value.Type == JTokenType.Null)
            {
                if (targetType.IsValueType && Nullable.GetUnderlyingType(targetType) == null)
                    throw new ArgumentException($"Cannot assign null to {targetType.Name}.");
                return null;
            }

            // Handle Color
            if (targetType == typeof(Color))
            {
                if (value is JArray arr && arr.Count >= 3)
                {
                    float r = arr[0].ReadScalar<float>();
                    float g = arr[1].ReadScalar<float>();
                    float b = arr[2].ReadScalar<float>();
                    float a = arr.Count >= 4 ? arr[3].ReadScalar<float>() : 1f;
                    return new Color(r, g, b, a);
                }
                // Try hex string
                if (value.Type == JTokenType.String)
                {
                    if (ColorUtility.TryParseHtmlString(value.ToString(), out Color c))
                        return c;
                }
            }

            // Handle Vector2
            if (targetType == typeof(Vector2))
            {
                if (value is JArray arr && arr.Count >= 2)
                    return new Vector2(arr[0].ReadScalar<float>(), arr[1].ReadScalar<float>());
            }

            // Handle Vector3
            if (targetType == typeof(Vector3))
            {
                if (value is JArray arr && arr.Count >= 3)
                    return new Vector3(arr[0].ReadScalar<float>(), arr[1].ReadScalar<float>(), arr[2].ReadScalar<float>());
            }

            // Handle Vector4
            if (targetType == typeof(Vector4))
            {
                if (value is JArray arr && arr.Count >= 4)
                    return new Vector4(arr[0].ReadScalar<float>(), arr[1].ReadScalar<float>(), arr[2].ReadScalar<float>(), arr[3].ReadScalar<float>());
            }

            // Handle enums
            if (targetType.IsEnum)
            {
                string str = value.ToString();
                if (Enum.TryParse(targetType, str, true, out object enumVal))
                    return enumVal;
                // Try as int
                if (int.TryParse(str, out int intVal))
                    return Enum.ToObject(targetType, intVal);
            }

            // Handle bool
            if (targetType == typeof(bool))
                return ParamCoercion.CoerceBool(value, false);

            // Handle float
            if (targetType == typeof(float))
                return ParamCoercion.CoerceFloat(value, 0f);

            // Handle int
            if (targetType == typeof(int))
                return ParamCoercion.CoerceInt(value, 0);

            // Handle Texture2D (by asset path)
            if (targetType == typeof(Texture2D) || targetType == typeof(Texture))
            {
                string path = value.ToString();
                var texture = AssetDatabase.LoadAssetAtPath<Texture>(AssetPathUtility.GetAssetReferencePath(path, allowPackages: true, allowBuiltIn: true));
                if (texture == null || !targetType.IsInstanceOfType(texture))
                    throw new ArgumentException($"Texture at '{path}' was not found or is not a {targetType.Name}.");
                return texture;
            }

            return PropertyConversion.ConvertToType(value, targetType);
        }

        private static ErrorResponse ValidateStringParameter(ToolParams parameters, string key)
        {
            var token = parameters.GetRaw(key);
            return token != null && token.Type != JTokenType.Null && token.Type != JTokenType.String
                ? new ErrorResponse($"'{key}' must be a string or null.")
                : null;
        }

        // --- Reflection helpers (with field fallback for Volume.sharedProfile etc.) ---
        private static object GetProperty(object obj, string name)
        {
            if (obj == null)
                return null;
            var prop = obj.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            if (prop != null)
                return prop.GetValue(obj);
            // Fallback: try as a field (e.g., Volume.sharedProfile is a public field, not a property)
            var field = obj.GetType().GetField(name, BindingFlags.Public | BindingFlags.Instance);
            return field?.GetValue(obj);
        }

        private static T GetPropertyValue<T>(object obj, string name, T defaultValue)
        {
            var val = GetProperty(obj, name);
            if (val is T typed)
                return typed;
            return defaultValue;
        }

        private static void SetProperty(object obj, string name, object value)
        {
            if (obj == null)
                return;
            var prop = obj.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            if (prop != null && prop.CanWrite)
            {
                prop.SetValue(obj, value);
                return;
            }
            // Fallback: try as a field (e.g., Volume.sharedProfile is a public field, not a property)
            var field = obj.GetType().GetField(name, BindingFlags.Public | BindingFlags.Instance);
            field?.SetValue(obj, value);
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Tools.GameObjects;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MCPForUnity.Editor.Tools.Prefabs
{
    [McpForUnityTool("manage_prefabs", AutoRegister = false, Group = "legacy")]
    /// <summary>
    /// Tool to manage Unity Prefabs: create, inspect, modify, and open/save/close prefab stage.
    /// Supports both headless editing (modify_contents) and interactive prefab stage workflows.
    /// </summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    public static class ManagePrefabs
    {
        private static readonly MethodInfo RebuildInspectorTrackers = typeof(ActiveEditorTracker).GetMethod(
            "RebuildAllIfNecessary",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic
        );

        private static void SynchronizeStageInspectors()
        {
            // Native-tick commands can switch stages and synchronously import scripts
            // before another UI update. Flush Unity's pending tracker rebuilds now so
            // Editors for the unloaded stage do not retain destroyed targets. This
            // preserves Unity's selection and each Inspector's valid locked targets.
            if (RebuildInspectorTrackers != null)
                RebuildInspectorTrackers.Invoke(null, null);
            else
                ActiveEditorTracker.sharedTracker.RebuildIfNecessary();
        }

        // Action constants
        private const string ACTION_CREATE_FROM_GAMEOBJECT = "create_from_gameobject";
        private const string ACTION_GET_INFO = "get_info";
        private const string ACTION_GET_HIERARCHY = "get_hierarchy";
        private const string ACTION_MODIFY_CONTENTS = "modify_contents";
        private const string ACTION_OPEN_PREFAB_STAGE = "open_prefab_stage";
        private const string ACTION_SAVE_PREFAB_STAGE = "save_prefab_stage";
        private const string ACTION_CLOSE_PREFAB_STAGE = "close_prefab_stage";
        private const string SupportedActions =
            ACTION_CREATE_FROM_GAMEOBJECT
            + ", "
            + ACTION_GET_INFO
            + ", "
            + ACTION_GET_HIERARCHY
            + ", "
            + ACTION_MODIFY_CONTENTS
            + ", "
            + ACTION_OPEN_PREFAB_STAGE
            + ", "
            + ACTION_SAVE_PREFAB_STAGE
            + ", "
            + ACTION_CLOSE_PREFAB_STAGE
            + ", list_overrides, trace_property, revert_overrides, apply_overrides, preview_modify_contents, apply_preview";

        public static object HandleCommand(JObject @params)
        {
            return HandleCommandCore(@params, false, CancellationToken.None).GetAwaiter().GetResult();
        }

        public static Task<object> HandleCommand(JObject @params, CancellationToken cancellationToken)
        {
            // CommandRegistry invokes this on its existing Unity main-thread dispatcher.
            cancellationToken.ThrowIfCancellationRequested();
            return HandleCommandCore(@params, true, cancellationToken);
        }

        private static async Task<object> HandleCommandCore(JObject @params, bool background, CancellationToken cancellationToken)
        {
            if (@params == null)
            {
                return new ErrorResponse("Parameters cannot be null.");
            }

            string action = @params["action"]?.ToString()?.ToLowerInvariant();
            if (string.IsNullOrEmpty(action))
            {
                return new ErrorResponse($"Action parameter is required. Valid actions are: {SupportedActions}.");
            }
            if ((@params["previewOnly"] != null || @params["preview_only"] != null) && action != ACTION_MODIFY_CONTENTS)
                return new ErrorResponse("preview_only is supported only for modify_contents; no action was performed.");
            if ((@params["previewScope"] != null || @params["preview_scope"] != null) && action != ACTION_MODIFY_CONTENTS)
                return new ErrorResponse("preview_scope is supported only for modify_contents with preview_only=true.");

            try
            {
                switch (action)
                {
                    case "preview_modify_contents":
                        return await PrefabSourcePlans.Preview(@params, background, cancellationToken);
                    case "apply_preview":
                        return await PrefabSourcePlans.Apply(@params, background, cancellationToken);
                    case "trace_property":
                    case "list_overrides":
                    case "revert_overrides":
                    case "apply_overrides":
                    {
                        string target = @params["target"]?.ToString();
                        if (string.IsNullOrWhiteSpace(target))
                            return new ErrorResponse("Override actions require a scene prefab instance target.");
                        GameObject instance = FindSceneObjectByName(target, true, out string error);
                        if (error != null)
                            return new ErrorResponse(error);
                        if (instance == null)
                            return new ErrorResponse($"Scene target '{target}' not found.");
                        if (action == "trace_property")
                            return PrefabInstanceOverrides.TraceProperty(instance, @params);
                        return PrefabInstanceOverrides.Handle(instance, action, @params);
                    }
                    case ACTION_CREATE_FROM_GAMEOBJECT:
                        return CreatePrefabFromGameObject(@params);
                    case ACTION_GET_INFO:
                        return GetInfo(@params);
                    case ACTION_GET_HIERARCHY:
                        return GetHierarchy(@params, cancellationToken);
                    case ACTION_MODIFY_CONTENTS:
                        return ModifyContents(@params);
                    case ACTION_OPEN_PREFAB_STAGE:
                    {
                        string prefabPath = @params["prefabPath"]?.ToString() ?? @params["path"]?.ToString();
                        return OpenPrefabStage(prefabPath);
                    }
                    case ACTION_SAVE_PREFAB_STAGE:
                        return SavePrefabStage(@params);
                    case ACTION_CLOSE_PREFAB_STAGE:
                    {
                        bool saveBeforeClose = @params["saveBeforeClose"]?.ReadScalar<bool?>() ?? false;
                        return ClosePrefabStage(@params, saveBeforeClose);
                    }
                    default:
                        return new ErrorResponse($"Unknown action: '{action}'. Valid actions are: {SupportedActions}.");
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (PrefabContentsPreview.LimitExceededException error)
            {
                return PrefabContentsPreview.LimitResponse(error, NormalizeModificationAliases(@params));
            }
            catch (ArgumentException e)
                when (action == ACTION_GET_HIERARCHY || action == ACTION_MODIFY_CONTENTS || action == "preview_modify_contents" || action == "apply_preview")
            {
                return new ErrorResponse(e.Message);
            }
            catch (InvalidOperationException e) when (action == "preview_modify_contents" || action == "apply_preview")
            {
                return new ErrorResponse(e.Message);
            }
            catch (Exception e)
            {
                McpLog.Error($"[ManagePrefabs] Action '{action}' failed: {e}");
                return new ErrorResponse($"Internal error: {e.Message}");
            }
        }

        #region Create Prefab from GameObject

        /// <summary>
        /// Creates a prefab asset from a GameObject in the scene.
        /// </summary>
        private static object CreatePrefabFromGameObject(JObject @params)
        {
            // 1. Validate and parse parameters
            var validation = ValidateCreatePrefabParams(@params);
            if (!validation.isValid)
            {
                return new ErrorResponse(validation.errorMessage);
            }

            string targetName = validation.targetName;
            string finalPath = validation.finalPath;
            bool includeInactive = validation.includeInactive;
            bool replaceExisting = validation.replaceExisting;
            bool unlinkIfInstance = validation.unlinkIfInstance;

            // 2. Find the source object
            GameObject sourceObject = FindSceneObjectByName(targetName, includeInactive, out string targetError);
            if (targetError != null)
            {
                return new ErrorResponse(targetError);
            }
            if (sourceObject == null)
            {
                return new ErrorResponse(
                    $"GameObject '{targetName}' not found in the active scene or prefab stage{(includeInactive ? " (including inactive objects)" : "")}."
                );
            }

            // 3. Validate source object state
            var objectValidation = ValidateSourceObjectForPrefab(sourceObject, unlinkIfInstance);
            if (!objectValidation.isValid)
            {
                return new ErrorResponse(objectValidation.errorMessage);
            }

            // 4. Check for path conflicts and track if file will be replaced
            var existingAsset = AssetDatabase.LoadMainAssetAtPath(finalPath);
            bool replacingPrefab = replaceExisting && existingAsset is GameObject;
            string replacementGuid = replacingPrefab ? AssetDatabase.AssetPathToGUID(finalPath) : null;

            if (!replaceExisting && existingAsset != null)
            {
                finalPath = AssetDatabase.GenerateUniqueAssetPath(finalPath);
                McpLog.Info($"[ManagePrefabs] Generated unique path: {finalPath}");
            }
            if (IsDirtyStageForAsset(finalPath))
                return new ErrorResponse("The destination prefab is open in a dirty Prefab Stage. Save or discard its pending edits before replacing it.");
            GameObject linkedSource = objectValidation.shouldUnlink ? sourceObject : null;
            var conflict = CheckPrefabSaveDestination(finalPath, replacementGuid, linkedSource);
            if (conflict != null)
                return conflict;
            try
            {
                ValidateRuntimeMaterialPaths(sourceObject, finalPath);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException)
            {
                return new ErrorResponse($"Cannot persist runtime materials: {ex.Message}");
            }

            // 5. Ensure directory exists
            using var folders = new AssetFolderScope();
            folders.EnsureParentDirectory(finalPath);

            using var materials = new RuntimeMaterialTransaction();
            bool saveAttempted = false;
            bool saved = false;
            int? undoGroup = null;
            try
            {
                if (objectValidation.shouldUnlink)
                {
                    // Isolate material overrides, the native unpack, and the new connection from earlier user edits.
                    Undo.IncrementCurrentGroup();
                    undoGroup = Undo.GetCurrentGroup();
                    Undo.SetCurrentGroupName("Create prefab from existing instance");
                }
                var persistResult = PersistRuntimeMaterials(sourceObject, finalPath, folders, materials);
                conflict = CheckPrefabSaveDestination(finalPath, replacementGuid, persistResult.count > 0 ? linkedSource : null);
                if (conflict != null)
                    return conflict;
                if (undoGroup.HasValue)
                {
                    PrefabUtility.UnpackPrefabInstance(sourceObject, PrefabUnpackMode.Completely, InteractionMode.UserAction);
                    conflict = CheckPrefabSaveDestination(finalPath, replacementGuid);
                    if (conflict != null)
                        return conflict;
                }

                materials.CheckCreated();
                saveAttempted = true;
                saved = SavePrefabForCreate(sourceObject, finalPath, undoGroup.HasValue ? InteractionMode.UserAction : InteractionMode.AutomatedAction);
                if (!saved)
                    return new ErrorResponse($"Failed to create prefab asset at '{finalPath}'. Inspect the destination before retrying.");
                materials.Commit();
                folders.Complete();

                // 9. Select the newly created instance
                Selection.activeGameObject = sourceObject;
                // Unity may give the saved asset root a different name from the scene instance.
                GameObject prefabAsset = AssetDatabase.LoadAssetAtPath<GameObject>(finalPath);
                string prefabAssetName = prefabAsset != null ? prefabAsset.name : null;

                var response = new SuccessResponse(
                    $"Prefab created at '{finalPath}' and instance linked.",
                    new
                    {
                        prefabPath = finalPath,
                        instanceId = sourceObject.GetInstanceIDCompat(),
                        instanceName = sourceObject.name,
                        rootObjectName = prefabAssetName,
                        rootObjectPath = prefabAssetName,
                        wasUnlinked = unlinkIfInstance && objectValidation.shouldUnlink,
                        wasReplaced = replacingPrefab,
                        componentCount = sourceObject.GetComponents<Component>().Length,
                        childCount = sourceObject.transform.childCount,
                        materialsPersisted = persistResult.count,
                        verification = SavedVerification(finalPath, Array.Empty<int>(), null, new JObject()),
                    }
                );
                return response;
            }
            catch (Exception e)
            {
                McpLog.Error($"[ManagePrefabs] Error creating prefab at '{finalPath}': {e}");
                return new ErrorResponse($"Error creating prefab at '{finalPath}': {e.Message}");
            }
            finally
            {
                try
                {
                    if (undoGroup.HasValue)
                    {
                        Undo.FlushUndoRecordObjects();
                        if (saved)
                            Undo.CollapseUndoOperations(undoGroup.Value);
                        else
                            Undo.RevertAllDownToGroup(undoGroup.Value);
                        Undo.IncrementCurrentGroup();
                    }
                }
                finally
                {
                    // A failed native save can still have written dependencies.
                    if (saveAttempted && !saved)
                        materials.RetainSavedDependencies(finalPath);
                }
            }
        }

        /// <summary>
        /// Validates parameters for creating a prefab from GameObject.
        /// </summary>
        private static (
            bool isValid,
            string errorMessage,
            string targetName,
            string finalPath,
            bool includeInactive,
            bool replaceExisting,
            bool unlinkIfInstance
        ) ValidateCreatePrefabParams(JObject @params)
        {
            string targetName = @params["target"]?.ToString() ?? @params["name"]?.ToString();
            if (string.IsNullOrEmpty(targetName))
            {
                return (false, "'target' parameter is required for create_from_gameobject.", null, null, false, false, false);
            }

            string pathError = ValidatePrefabStringToken(@params["prefabPath"], "prefabPath");
            if (pathError != null)
                return (false, pathError, targetName, null, false, false, false);

            string requestedPath = @params["prefabPath"]?.ToString();
            if (string.IsNullOrWhiteSpace(requestedPath))
            {
                return (false, "'prefabPath' parameter is required for create_from_gameobject.", targetName, null, false, false, false);
            }

            string sanitizedPath;
            try
            {
                sanitizedPath = AssetPathUtility.GetContainedAssetPath(requestedPath);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException)
            {
                return (false, $"Invalid prefab path: {ex.Message}", targetName, null, false, false, false);
            }
            if (!sanitizedPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
            {
                sanitizedPath += ".prefab";
            }

            // Validate path is within Assets folder
            if (!sanitizedPath.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"Prefab path must be within the Assets folder. Got: '{sanitizedPath}'", targetName, null, false, false, false);
            }

            bool includeInactive = @params["searchInactive"]?.ReadScalar<bool?>() ?? false;
            bool replaceExisting = @params["allowOverwrite"]?.ReadScalar<bool?>() ?? false;
            bool unlinkIfInstance = @params["unlinkIfInstance"]?.ReadScalar<bool?>() ?? false;

            return (true, null, targetName, sanitizedPath, includeInactive, replaceExisting, unlinkIfInstance);
        }

        /// <summary>
        /// Validates source object can be converted to prefab.
        /// </summary>
        private static (bool isValid, string errorMessage, bool shouldUnlink, string existingPrefabPath) ValidateSourceObjectForPrefab(
            GameObject sourceObject,
            bool unlinkIfInstance
        )
        {
            // Check if this is a Prefab Asset (the .prefab file itself in the editor)
            if (PrefabUtility.IsPartOfPrefabAsset(sourceObject))
            {
                return (false, $"GameObject '{sourceObject.name}' is part of a prefab asset. " + "Open the prefab stage to save changes instead.", false, null);
            }

            // Check if this is already a Prefab Instance
            PrefabInstanceStatus status = PrefabUtility.GetPrefabInstanceStatus(sourceObject);
            if (status != PrefabInstanceStatus.NotAPrefab)
            {
                string existingPath = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(sourceObject);

                if (!unlinkIfInstance)
                {
                    return (
                        false,
                        $"GameObject '{sourceObject.name}' is already linked to prefab '{existingPath}'. "
                            + "Set 'unlinkIfInstance' to true to unlink it first, or modify the existing prefab instead.",
                        false,
                        existingPath
                    );
                }

                // Unpacking the outermost root would mutate siblings of a selected child.
                if (PrefabUtility.GetOutermostPrefabInstanceRoot(sourceObject) != sourceObject)
                    return (false, "unlinkIfInstance requires the outermost prefab instance root as target; no objects were unpacked.", false, existingPath);

                // Needs to be unlinked
                return (true, null, true, existingPath);
            }

            return (true, null, false, null);
        }

        /// <summary>
        /// Creates a prefab asset from a GameObject.
        /// </summary>
        private static Func<GameObject, string, InteractionMode, bool> SavePrefabForCreate = (source, path, mode) =>
        {
            PrefabUtility.SaveAsPrefabAssetAndConnect(source, AssetPathUtility.GetContainedAssetPath(path), mode, out bool success);
            return success;
        };

        private static ErrorResponse CheckPrefabSaveDestination(string path, string replacementGuid, GameObject linkedSource = null)
        {
            if (string.IsNullOrEmpty(replacementGuid))
                return AssetPathUtility.IsAssetDestinationOccupied(path) ? new ErrorResponse($"Prefab destination '{path}' is already occupied.") : null;
            string fullPath = AssetPathUtility.GetFullAssetPath(path);
            if (
                !File.Exists(fullPath)
                || !File.Exists(fullPath + ".meta")
                || AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets) != replacementGuid
            )
                return new ErrorResponse($"Prefab destination '{path}' changed before replacement.");
            if (linkedSource != null)
            {
                // Undo can restore a connection only while the original source assets still exist intact.
                // An added nested instance may depend on a prefab that the outer asset never referenced.
                var sources = new HashSet<string>(StringComparer.Ordinal);
                foreach (var child in linkedSource.GetComponentsInChildren<Transform>(true))
                {
                    if (PrefabUtility.IsAnyPrefabInstanceRoot(child.gameObject))
                    {
                        string source = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(child.gameObject);
                        if (!string.IsNullOrEmpty(source))
                            sources.Add(source);
                    }
                }
                string destination = AssetDatabase.GUIDToAssetPath(replacementGuid);
                if (AssetDatabase.GetDependencies(sources.ToArray(), true).Contains(destination, StringComparer.Ordinal))
                    return new ErrorResponse(
                        $"Cannot overwrite '{path}' because the linked instance depends on it. Choose a new prefab path or disable overwrite."
                    );
            }
            return null;
        }

        /// <summary>
        /// Scans all Renderers in the hierarchy and persists any runtime-only materials
        /// (MaterialPropertyBlock overrides or in-memory instances from renderer.material)
        /// as .mat assets so they survive prefab serialization.
        /// </summary>
        private static (int count, List<string> paths) PersistRuntimeMaterials(
            GameObject root,
            string prefabPath,
            AssetFolderScope folders,
            RuntimeMaterialTransaction transaction
        )
        {
            var renderers = SavedRenderers(root);
            var persistedPaths = new List<string>();
            string prefabDir = Path.GetDirectoryName(prefabPath).Replace("\\", "/");
            string materialsFolder = $"{prefabDir}/Materials";

            foreach (var renderer in renderers)
            {
                Material[] sharedMats = renderer.sharedMaterials;
                for (int slot = 0; slot < sharedMats.Length; slot++)
                {
                    Material mat = sharedMats[slot];

                    // Case 1: Material is null but a property block has color data —
                    // this happens after instance mode severs the asset link.
                    // Case 2: Material exists but is not a persistent asset (runtime instance).
                    bool isRuntimeInstance = mat != null && !EditorUtility.IsPersistent(mat);
                    bool isNullWithPropertyBlock = mat == null && HasPropertyBlockColors(renderer, slot);

                    if (!isRuntimeInstance && !isNullWithPropertyBlock)
                        continue;

                    // Derive a candidate path; same-name renderers and earlier prefab saves may already use it.
                    string matPath = GetRuntimeMaterialPath(renderer, slot, materialsFolder);
                    if (matPath == null)
                    {
                        McpLog.Warn($"[ManagePrefabs] Could not build safe material path for '{renderer.gameObject.name}', skipping.");
                        continue;
                    }

                    // Ensure the Materials directory exists (recursive)
                    folders.EnsureFolder(materialsFolder);

                    matPath = AssetDatabase.GenerateUniqueAssetPath(matPath);
                    // Never update an existing asset just because its generated name matches this slot.
                    Shader shader = isRuntimeInstance && mat.shader != null ? mat.shader : RenderPipelineUtility.ResolveShader("Standard");
                    Material persisted = transaction.CreateMaterial(shader, matPath);

                    // Copy properties from the runtime instance if available
                    if (isRuntimeInstance)
                    {
                        persisted.CopyPropertiesFromMaterial(mat);
                    }
                    ApplyPropertyBlockToMaterial(renderer, slot, persisted);
                    EditorUtility.SetDirty(persisted);

                    transaction.Assign(renderer, slot, mat, persisted);
                    persistedPaths.Add(matPath);
                    McpLog.Info($"[ManagePrefabs] Persisted runtime material for '{renderer.gameObject.name}' slot {slot} → {matPath}");
                }
            }

            if (persistedPaths.Count > 0)
            {
                transaction.CheckCreated(save: true);
                McpLog.Info($"[ManagePrefabs] Persisted {persistedPaths.Count} runtime material(s) before prefab save.");
            }

            return (persistedPaths.Count, persistedPaths);
        }

        internal sealed class RuntimeMaterialTransaction : IDisposable
        {
            private readonly List<(Material material, string path)> created = new();
            private readonly List<(Material material, string path, Func<string> verify)> pendingSaves = new();
            private readonly List<(Renderer renderer, int slot, Material previous, Material owned)> assignments = new();
            private readonly HashSet<string> savedDependencies = new(StringComparer.Ordinal);
            private readonly List<Material> retained = new();
            private bool committed;
            private bool disposed;

            internal Material CreateMaterial(Shader shader, string path)
            {
                if (AssetPathUtility.IsAssetDestinationOccupied(path))
                    throw new InvalidOperationException($"Material destination '{path}' is already occupied.");
                var material = new Material(shader);
                created.Add((material, path));
                AssetDatabase.CreateAsset(material, path);
                if (!EditorUtility.IsPersistent(material) || AssetDatabase.LoadAssetAtPath<Material>(path) != material)
                    throw new InvalidOperationException($"Could not persist runtime material at '{path}'.");
                pendingSaves.Add((material, path, AssetPathUtility.CheckBeforeSave(material)));
                return material;
            }

            internal void CheckCreated(bool save = false)
            {
                foreach (var entry in pendingSaves)
                {
                    // Slot logging and asset imports can change the object at this path.
                    string problem = entry.verify();
                    if (problem != null)
                        throw new InvalidOperationException(problem);
                    var contents = AssetDatabase.LoadAllAssetsAtPath(entry.path);
                    if (contents.Length != 1 || contents[0] != entry.material || entry.material == null)
                        throw new InvalidOperationException($"Material container '{entry.path}' changed before saving.");
                    if (save)
                        AssetDatabase.SaveAssetIfDirty(entry.material);
                    else if (EditorUtility.IsDirty(entry.material))
                        throw new InvalidOperationException($"Material '{entry.path}' was edited after preparation.");
                }
                // Summary logging, unpack and Undo callbacks all precede publication.
                foreach (var assignment in assignments)
                {
                    Material[] slots = assignment.renderer != null ? assignment.renderer.sharedMaterials : null;
                    if (slots == null || assignment.slot >= slots.Length || !SameMaterial(slots[assignment.slot], assignment.owned))
                        throw new InvalidOperationException("Renderer materials changed while preparing the prefab.");
                }
            }

            internal void Assign(Renderer renderer, int slot, Material previous, Material owned)
            {
                Material[] current = renderer.sharedMaterials;
                if (slot >= current.Length || !SameMaterial(current[slot], previous))
                    throw new InvalidOperationException("Renderer materials changed while preparing the prefab.");
                Undo.RecordObject(renderer, "Persist runtime materials for prefab");
                assignments.Add((renderer, slot, previous, owned));
                current[slot] = owned;
                renderer.sharedMaterials = current;
                // Keep property blocks, including overrides not baked into the material.
                EditorUtility.SetDirty(renderer);
            }

            internal void Commit() => committed = true;

            internal void RetainSavedDependencies(string prefabPath)
            {
                if (committed)
                    return;
                try
                {
                    foreach (string dependency in AssetDatabase.GetDependencies(prefabPath, false))
                        savedDependencies.Add(dependency);
                }
                catch (Exception ex)
                {
                    // An unreadable saved destination must not lose potentially committed materials.
                    retained.AddRange(created.Select(item => item.material));
                    McpLog.Warn($"[ManagePrefabs] Could not verify saved material dependencies: {ex.Message}");
                }
            }

            private static bool SameMaterial(Material first, Material second) =>
                ReferenceEquals(first, second) || (first != null && second != null && first == second);

            private void RetainExternalDependencies()
            {
                var published = new HashSet<string>(
                    created.Where(item => item.material != null && EditorUtility.IsPersistent(item.material)).Select(item => item.path),
                    StringComparer.Ordinal
                );
                if (published.Count == 0)
                    return;
                // A sibling with additional contents or a replacement at its path
                // survives rollback. Keep its entire saved dependency chain in
                // either creation order, even if its holder has been unloaded.
                foreach (var item in created)
                {
                    if (!published.Contains(item.path))
                        continue;
                    var contents = AssetDatabase.LoadAllAssetsAtPath(item.path);
                    if (contents.Length == 1 && contents[0] == item.material && item.material != null)
                        continue;
                    savedDependencies.Add(item.path);
                    foreach (string dependency in AssetDatabase.GetDependencies(item.path, true))
                        if (published.Contains(dependency))
                            savedDependencies.Add(dependency);
                }
                // Only on failed publication. A callback can save an unrelated
                // asset and unload it before the renderer assignment fails.
                var batch = new List<string>(256);
                void Inspect()
                {
                    foreach (string dependency in AssetDatabase.GetDependencies(batch.ToArray(), false))
                        if (published.Contains(dependency))
                            savedDependencies.Add(dependency);
                    batch.Clear();
                }
                foreach (string path in AssetDatabase.GetAllAssetPaths())
                {
                    if (!path.StartsWith("Assets/", StringComparison.Ordinal) && !path.StartsWith("Packages/", StringComparison.Ordinal))
                        continue;
                    if (published.Contains(path) || AssetDatabase.IsValidFolder(path))
                        continue;
                    batch.Add(path);
                    if (batch.Count == 256)
                        Inspect();
                }
                if (batch.Count > 0)
                    Inspect();
            }

            public void Dispose()
            {
                if (disposed)
                    return;
                disposed = true;
                if (committed)
                    return;
                for (int i = assignments.Count - 1; i >= 0; i--)
                {
                    var assignment = assignments[i];
                    if (assignment.renderer == null)
                        continue;
                    try
                    {
                        Material[] current = assignment.renderer.sharedMaterials;
                        // Deleting the temporary asset turns its serialized slot into a real null.
                        if (
                            assignment.slot < current.Length
                            && (SameMaterial(current[assignment.slot], assignment.owned) || (assignment.owned == null && current[assignment.slot] == null))
                        )
                        {
                            current[assignment.slot] = assignment.previous;
                            assignment.renderer.sharedMaterials = current;
                            EditorUtility.SetDirty(assignment.renderer);
                        }
                    }
                    catch (Exception ex)
                    {
                        retained.Add(assignment.owned);
                        McpLog.Warn($"[ManagePrefabs] Could not restore a runtime material slot: {ex.Message}");
                    }
                }
                if (created.Count == 0)
                    return;
                foreach (var item in created)
                {
                    if (item.material == null)
                        continue;
                    try
                    {
                        // Every prior warning and deletion can run adoption callbacks.
                        RetainExternalDependencies();
                        var exclusive = MaterialLifetimeStore.ExclusiveMaterials(created.Select(candidate => candidate.material));
                        if (
                            !exclusive.Contains(item.material)
                            || savedDependencies.Contains(item.path)
                            || retained.Any(material => SameMaterial(material, item.material))
                        )
                        {
                            McpLog.Warn($"[ManagePrefabs] Preserved shared runtime material '{item.path}' after rollback.");
                            continue;
                        }
                        if (AssetDatabase.LoadAssetAtPath<Material>(item.path) == item.material && AssetDatabase.GetAssetPath(item.material) == item.path)
                        {
                            var contents = AssetDatabase.LoadAllAssetsAtPath(item.path);
                            if (contents.Length != 1 || contents[0] != item.material)
                            {
                                McpLog.Warn($"[ManagePrefabs] Preserved material container '{item.path}' with additional contents.");
                                continue;
                            }
                            if (!AssetDatabase.DeleteAsset(item.path))
                                McpLog.Warn($"[ManagePrefabs] Could not remove runtime material '{item.path}'.");
                        }
                        else if (!EditorUtility.IsPersistent(item.material))
                        {
                            UnityEngine.Object.DestroyImmediate(item.material);
                        }
                    }
                    catch (Exception ex)
                    {
                        McpLog.Warn($"[ManagePrefabs] Preserved runtime material '{item.path}' because cleanup could not be verified: {ex.Message}");
                    }
                }
            }
        }

        private static string GetRuntimeMaterialPath(Renderer renderer, int slot, string materialsFolder)
        {
            string goName = renderer.gameObject.name.Replace(" ", "_");
            if (goName.IndexOfAny(new[] { '/', '\\' }) >= 0)
                throw new ArgumentException($"Renderer name '{renderer.gameObject.name}' must be a single material file name.");
            string suffix = slot > 0 ? $"_slot{slot}" : "";
            return AssetPathUtility.GetContainedAssetPath($"{materialsFolder}/{goName}{suffix}_mat.mat");
        }

        private static IEnumerable<Renderer> SavedRenderers(GameObject root)
        {
            foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
            {
                if (renderer == null || (renderer.hideFlags & HideFlags.DontSaveInEditor) != 0)
                    continue;
                for (Transform current = renderer.transform; current != null; current = current.parent)
                {
                    if ((current.gameObject.hideFlags & HideFlags.DontSaveInEditor) != 0)
                        break;
                    if (current.gameObject == root)
                    {
                        yield return renderer;
                        break;
                    }
                }
            }
        }

        private static void ValidateRuntimeMaterialPaths(GameObject root, string prefabPath)
        {
            string materialsFolder = Path.GetDirectoryName(prefabPath).Replace('\\', '/') + "/Materials";
            string assetsRoot = Path.GetFullPath(Application.dataPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            foreach (Renderer renderer in SavedRenderers(root))
            {
                Material[] materials = renderer.sharedMaterials;
                for (int slot = 0; slot < materials.Length; slot++)
                {
                    Material material = materials[slot];
                    if (material != null ? !EditorUtility.IsPersistent(material) : HasPropertyBlockColors(renderer, slot))
                    {
                        string path = GetRuntimeMaterialPath(renderer, slot, materialsFolder);
                        string fullPath = AssetPathUtility.GetFullAssetPath(path);
                        string parent = Path.GetDirectoryName(fullPath);
                        while (!string.IsNullOrEmpty(parent) && !string.Equals(parent, assetsRoot, StringComparison.OrdinalIgnoreCase))
                        {
                            if (File.Exists(parent))
                                throw new InvalidOperationException($"A file occupies the material output folder '{parent}'.");
                            parent = Path.GetDirectoryName(parent);
                        }
                        // Unity cannot generate a unique asset path until its parent is registered.
                        // Creation validates the selected destination after EnsureFolder below.
                    }
                }
            }
        }

        private static bool HasPropertyBlockColors(Renderer renderer, int slot)
        {
            MaterialPropertyBlock block = new MaterialPropertyBlock();
            renderer.GetPropertyBlock(block, slot);
            if (block.isEmpty)
                renderer.GetPropertyBlock(block);
            return block.HasColor("_BaseColor") || block.HasColor("_Color");
        }

        /// <summary>
        /// Extracts color properties from a MaterialPropertyBlock and applies them to a material.
        /// </summary>
        private static void ApplyPropertyBlockToMaterial(Renderer renderer, int slot, Material mat)
        {
            MaterialPropertyBlock block = new MaterialPropertyBlock();
            renderer.GetPropertyBlock(block, slot);
            // A nonempty per-material block takes precedence over the renderer-level block.
            if (block.isEmpty)
                renderer.GetPropertyBlock(block);

            // Try the standard color property names
            string[] colorProps = { "_BaseColor", "_Color" };
            foreach (string prop in colorProps)
            {
                if (mat.HasProperty(prop) && block.HasColor(prop))
                {
                    mat.SetColor(prop, block.GetColor(prop));
                }
            }
        }

        #endregion

        /// <summary>
        /// Finds a GameObject by instance ID, unique name or full hierarchy path.
        /// The current prefab stage takes precedence over the active scene for names/paths.
        /// </summary>
        private static GameObject FindSceneObjectByName(string target, bool includeInactive, out string error)
        {
            error = null;
            PrefabStage stage = PrefabStageUtility.GetCurrentPrefabStage();
            GameObject stageRoot = stage != null ? stage.prefabContentsRoot : null;
            GameObject[] sceneRoots = SceneManager.GetActiveScene().GetRootGameObjects();

            // Numeric targets are IDs, never a fallback name. Restrict resolved objects
            // to the same scene/stage scope as name lookup (excluding prefab assets).
            if (int.TryParse(target, out int instanceId))
            {
                GameObject byId = GameObjectLookup.FindById(instanceId);
                if (byId == null || (!includeInactive && !byId.activeInHierarchy))
                    return null;
                bool inStage = stageRoot != null && (byId == stageRoot || byId.transform.IsChildOf(stageRoot.transform));
                bool inScene = sceneRoots.Any(root => byId == root || byId.transform.IsChildOf(root.transform));
                return inStage || inScene ? byId : null;
            }
            string numericTarget = target.Trim();
            if (numericTarget.StartsWith("+", StringComparison.Ordinal) || numericTarget.StartsWith("-", StringComparison.Ordinal))
                numericTarget = numericTarget.Substring(1);
            if (numericTarget.Length > 0 && numericTarget.All(c => c >= '0' && c <= '9'))
            {
                error = $"Instance ID '{target}' is outside the supported 32-bit integer range.";
                return null;
            }

            string path = target.StartsWith("/", StringComparison.Ordinal) ? target.Substring(1) : target;
            bool isPath = target.Contains("/");
            GameObject FindUnique(IEnumerable<GameObject> roots, out bool ambiguous)
            {
                var matches = roots
                    .SelectMany(root => root.GetComponentsInChildren<Transform>(includeInactive))
                    .Select(transform => transform.gameObject)
                    .Where(go => includeInactive || go.activeInHierarchy)
                    .Where(go => isPath ? GameObjectLookup.MatchesPath(go, "/" + path) : go.name == target)
                    .Distinct()
                    .Take(2)
                    .ToList();
                ambiguous = matches.Count > 1;
                return matches.Count == 1 ? matches[0] : null;
            }

            GameObject found = null;
            bool ambiguous = false;
            if (stageRoot != null)
                found = FindUnique(new[] { stageRoot }, out ambiguous);
            if (found == null && !ambiguous)
                found = FindUnique(sceneRoots, out ambiguous);
            if (ambiguous)
                error = $"GameObject target '{target}' is ambiguous. Use an instance ID or a unique full hierarchy path (for example 'Parent/Child').";
            return found;
        }

        #region Read Operations

        /// <summary>
        /// Gets basic metadata information about a prefab asset.
        /// </summary>
        private static object GetInfo(JObject @params)
        {
            string prefabPath = @params["prefabPath"]?.ToString() ?? @params["path"]?.ToString();
            if (string.IsNullOrEmpty(prefabPath))
            {
                return new ErrorResponse("'prefabPath' parameter is required for get_info.");
            }

            string sanitizedPath = AssetPathUtility.GetContainedAssetPath(prefabPath);
            if (string.IsNullOrEmpty(sanitizedPath))
            {
                return new ErrorResponse($"Invalid prefab path: '{prefabPath}'.");
            }
            GameObject prefabAsset = AssetDatabase.LoadAssetAtPath<GameObject>(sanitizedPath);
            if (prefabAsset == null)
            {
                return new ErrorResponse($"No prefab asset found at path '{sanitizedPath}'.");
            }

            string guid = PrefabUtilityHelper.GetPrefabGUID(sanitizedPath);
            PrefabAssetType assetType = PrefabUtility.GetPrefabAssetType(prefabAsset);
            string prefabTypeString = assetType.ToString();
            var componentTypes = PrefabUtilityHelper.GetComponentTypeNames(prefabAsset);
            int childCount = PrefabUtilityHelper.CountChildrenRecursive(prefabAsset.transform);
            var (isVariant, parentPrefab, _) = PrefabUtilityHelper.GetVariantInfo(prefabAsset);

            return new SuccessResponse(
                $"Successfully retrieved prefab info.",
                new
                {
                    assetPath = sanitizedPath,
                    guid = guid,
                    prefabType = prefabTypeString,
                    rootObjectName = prefabAsset.name,
                    rootComponentTypes = componentTypes,
                    childCount = childCount,
                    isVariant = isVariant,
                    parentPrefab = parentPrefab,
                }
            );
        }

        /// <summary>
        /// Gets the hierarchical structure of a prefab asset.
        /// Returns all objects in the prefab for full client-side filtering and search.
        /// </summary>
        private static object GetHierarchy(JObject @params, CancellationToken cancellationToken)
        {
            var options = HierarchyPaging.Parse(@params);
            string prefabPath = @params["prefabPath"]?.ToString() ?? @params["path"]?.ToString();
            if (string.IsNullOrEmpty(prefabPath))
            {
                return new ErrorResponse("'prefabPath' parameter is required for get_hierarchy.");
            }

            string sanitizedPath = AssetPathUtility.GetContainedAssetPath(prefabPath);
            if (string.IsNullOrEmpty(sanitizedPath))
            {
                return new ErrorResponse($"Invalid prefab path '{prefabPath}'. Path traversal sequences are not allowed.");
            }

            if (sanitizedPath.Length > HierarchyPaging.StringLimit)
                return new ErrorResponse("Prefab path exceeds the hierarchy metadata string limit.");
            string revision = GetHierarchyRevision(sanitizedPath);
            var state = HierarchyPaging.Resume(options, "prefab:" + sanitizedPath, revision);
            cancellationToken.ThrowIfCancellationRequested();
            return ReadLoadedPrefab(sanitizedPath, prefabContents =>
            {
                var data = BuildHierarchyPage(prefabContents.transform, sanitizedPath, options, state, cancellationToken);
                if (revision != GetHierarchyRevision(sanitizedPath))
                    return new ErrorResponse("stale_cursor: prefab source changed during the read; restart.");
                cancellationToken.ThrowIfCancellationRequested();
                return new SuccessResponse("Successfully retrieved a bounded prefab hierarchy page.", data);
            });
        }

        // The measurement fixture wraps the native load without timing unrelated traversal or receipt serialization.
        private static Func<string, GameObject> LoadHierarchyPrefabContents = PrefabUtility.LoadPrefabContents;

        private static object ReadLoadedPrefab(string sanitizedPath, Func<GameObject, object> read)
        {
            // Unity's synchronous native load reads the full asset; the managed traversal and
            // response budgets below cannot preempt this operation. Never retain its scene.
            GameObject prefabContents = LoadHierarchyPrefabContents(sanitizedPath);
            if (prefabContents == null)
            {
                return new ErrorResponse($"Failed to load prefab contents from '{sanitizedPath}'.");
            }

            try
            {
                return read(prefabContents);
            }
            finally
            {
                // Always unload prefab contents to free memory
                PrefabUtility.UnloadPrefabContents(prefabContents);
            }
        }

        private static string GetHierarchyRevision(string path)
        {
            var file = new FileInfo(AssetPathUtility.GetFullAssetPath(path));
            if (!file.Exists || !path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Prefab asset does not exist at the requested path.");
            return AssetDatabase.AssetPathToGUID(path)
                + ":"
                + AssetDatabase.GetAssetDependencyHash(path)
                + ":"
                + file.Length
                + ":"
                + file.LastWriteTimeUtc.Ticks;
        }

        #endregion

        #region Headless Prefab Editing

        /// <summary>
        /// Modifies a prefab's contents directly without opening the prefab stage.
        /// This is ideal for automated/agentic workflows as it avoids UI, dirty flags, and dialogs.
        /// </summary>
        private static object ModifyContents(JObject @params)
        {
            @params = NormalizeModificationAliases(@params);
            JToken previewToken = @params["previewOnly"] ?? @params["preview_only"];
            if (previewToken != null && previewToken.Type != JTokenType.Boolean)
                return new ErrorResponse("preview_only must be a boolean.");
            bool previewOnly = previewToken?.Value<bool>() == true;
            string previewScope = PrefabContentsPreview.GetScope(@params, previewOnly);
            string prefabPath = @params["prefabPath"]?.ToString() ?? @params["path"]?.ToString();
            if (string.IsNullOrEmpty(prefabPath))
            {
                return new ErrorResponse("'prefabPath' parameter is required for modify_contents.");
            }

            string sanitizedPath = AssetPathUtility.GetContainedAssetPath(prefabPath);
            if (string.IsNullOrEmpty(sanitizedPath))
            {
                return new ErrorResponse($"Invalid prefab path '{prefabPath}'. Path traversal sequences are not allowed.");
            }

            string stringError = ValidateModificationStringTokens(@params);
            if (stringError != null)
                return new ErrorResponse(stringError);
            JToken target = @params["target"];
            if (target?.Type == JTokenType.String && string.IsNullOrWhiteSpace(target.Value<string>()))
                return new ErrorResponse("Omit target to modify the prefab root. A blank target is ambiguous.");
            var selector = target as JObject;
            int[] selectedIndices = null;
            string expectedRevision = null;
            if (selector != null)
            {
                if (
                    selector.Count != 2
                    || selector["hierarchyKey"]?.Type != JTokenType.String
                    || selector["revision"]?.Type != JTokenType.String
                    || string.IsNullOrEmpty((string)selector["revision"])
                )
                    return new ErrorResponse("A prefab hierarchy target requires hierarchyKey and revision from get_hierarchy.");
                selectedIndices = ParseHierarchyKey((string)selector["hierarchyKey"]);
                expectedRevision = (string)selector["revision"];
                VerifyTargetRevision();
            }

            void VerifyTargetRevision()
            {
                if (expectedRevision != null && expectedRevision != GetHierarchyRevision(sanitizedPath))
                    throw new ArgumentException("The prefab hierarchy revision changed. Read get_hierarchy again before selecting the target.");
            }

            GameObject ResolveTarget(GameObject root)
            {
                if (selectedIndices == null)
                    return FindInPrefabContents(root, target?.ToString());
                var current = root.transform;
                foreach (int index in selectedIndices)
                {
                    if (index >= current.childCount)
                        throw new ArgumentException("The hierarchyKey is absent from the prefab. Read get_hierarchy again.");
                    current = current.GetChild(index);
                }
                return current.gameObject;
            }

            if (IsDirtyStageForAsset(sanitizedPath))
                return new ErrorResponse(
                    "The same prefab asset is open in a dirty Prefab Stage. Save or discard its pending edits before modifying isolated contents."
                );

            PrefabContentsPreview.Snapshot baseline = null;
            if (previewOnly)
            {
                if (EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.isPlayingOrWillChangePlaymode)
                    return new ErrorResponse("Prefab preview requires an idle Edit Mode Editor. Wait for editor/state readiness, then retry.");
                GameObject source = AssetDatabase.LoadAssetAtPath<GameObject>(sanitizedPath);
                if (source == null)
                    return new ErrorResponse($"Prefab asset '{sanitizedPath}' was not found.");
                if (previewScope == "components")
                {
                    GameObject sourceTarget = ResolveTarget(source);
                    if (sourceTarget == null)
                        return new ErrorResponse("Preview target was not found in the source prefab.");
                    baseline = PrefabContentsPreview.CaptureComponents(source, sourceTarget, (JObject)@params["componentProperties"]);
                }
                else
                    baseline = PrefabContentsPreview.Capture(source);
            }

            // Load prefab contents in isolated context (no UI)
            GameObject prefabContents = PrefabUtility.LoadPrefabContents(sanitizedPath);
            if (prefabContents == null)
            {
                return new ErrorResponse($"Failed to load prefab contents from '{sanitizedPath}'.");
            }

            bool savedMutation = false;
            try
            {
                // Find target object within the prefab (defaults to root)
                VerifyTargetRevision();
                GameObject targetGo = ResolveTarget(prefabContents);

                if (targetGo == null)
                {
                    string searchedFor = string.IsNullOrEmpty(target?.ToString()) ? "root" : $"'{target}'";
                    return new ErrorResponse($"Target {searchedFor} not found in prefab '{sanitizedPath}'.");
                }

                // Isolated contents have transient object IDs. Capture the original imported
                // identity before the edit can rename or reparent the selected object.
                GlobalObjectId? originalId = null;
                if (!previewOnly)
                {
                    var sourceTarget = SavedTarget(sanitizedPath, HierarchyIndices(prefabContents.transform, targetGo.transform));
                    if (sourceTarget != null)
                        originalId = GlobalObjectId.GetGlobalObjectIdSlow(sourceTarget.gameObject);
                }

                var originalPaths = previewOnly && previewScope != "components" ? PrefabContentsPreview.BindContents(prefabContents) : null;
                var modifyResult = ApplyModificationsToPrefabObject(targetGo, @params, prefabContents, sanitizedPath);
                if (modifyResult.error != null)
                {
                    return modifyResult.error;
                }

                VerifyTargetRevision();
                if (previewOnly)
                    return new SuccessResponse(
                        "Prefab changes previewed without saving. Includes observed load/edit side effects; save callbacks and later runs may differ. Custom callbacks can have external side effects.",
                        new
                        {
                            prefabPath = sanitizedPath,
                            targetName = targetGo.name,
                            modified = modifyResult.modified,
                            saved = false,
                            preview = PrefabContentsPreview.Compare(
                                baseline,
                                previewScope == "components"
                                    ? PrefabContentsPreview.CaptureComponents(prefabContents, targetGo, (JObject)@params["componentProperties"])
                                    : PrefabContentsPreview.Capture(prefabContents, originalPaths)
                            ),
                        }
                    );

                // Skip saving when no modifications were made to avoid unnecessary asset writes
                if (!modifyResult.modified)
                {
                    return new SuccessResponse(
                        $"Prefab '{sanitizedPath}' is already up to date; no changes were applied.",
                        new
                        {
                            prefabPath = sanitizedPath,
                            targetName = targetGo.name,
                            modified = false,
                        }
                    );
                }

                // Save the prefab
                int[] targetIndices = HierarchyIndices(prefabContents.transform, targetGo.transform);
                bool success;
                sanitizedPath = AssetPathUtility.GetContainedAssetPath(sanitizedPath);
                PrefabUtility.SaveAsPrefabAsset(prefabContents, sanitizedPath, out success);

                if (!success)
                {
                    return new ErrorResponse($"Failed to save prefab asset at '{sanitizedPath}'.");
                }
                savedMutation = true;

                McpLog.Info($"[ManagePrefabs] Successfully modified and saved prefab '{sanitizedPath}' (headless).");

                return new SuccessResponse(
                    $"Prefab '{sanitizedPath}' modified and saved successfully.",
                    new
                    {
                        prefabPath = sanitizedPath,
                        targetName = targetGo.name,
                        modified = modifyResult.modified,
                        saved = true,
                        verification = SavedVerification(sanitizedPath, targetIndices, originalId, @params),
                        transform = new
                        {
                            position = new
                            {
                                x = targetGo.transform.localPosition.x,
                                y = targetGo.transform.localPosition.y,
                                z = targetGo.transform.localPosition.z,
                            },
                            rotation = new
                            {
                                x = targetGo.transform.localEulerAngles.x,
                                y = targetGo.transform.localEulerAngles.y,
                                z = targetGo.transform.localEulerAngles.z,
                            },
                            scale = new
                            {
                                x = targetGo.transform.localScale.x,
                                y = targetGo.transform.localScale.y,
                                z = targetGo.transform.localScale.z,
                            },
                        },
                        componentTypes = PrefabUtilityHelper.GetComponentTypeNames(targetGo),
                    }
                );
            }
            catch (Exception) when (savedMutation)
            {
                return new SuccessResponse(
                    "Prefab saved; post-save observation was unavailable.",
                    new
                    {
                        prefabPath = sanitizedPath,
                        saved = true,
                        verification = PostEditVerification.Unavailable("saved_prefab_selected_object", "post_save_observation_failed"),
                    }
                );
            }
            finally
            {
                // Always unload prefab contents to free memory
                try
                {
                    PrefabUtility.UnloadPrefabContents(prefabContents);
                }
                catch (Exception) when (savedMutation)
                {
                    McpLog.Warn("Prefab saved but isolated contents cleanup failed.");
                }
            }
        }

        private static int[] ParseHierarchyKey(string key)
        {
            if (key.Length > 1 + HierarchyPaging.MaxDepth * 11)
                throw new ArgumentException("The prefab hierarchyKey exceeds the depth limit.");
            string[] segments = key.Split('/');
            if (segments[0] != "0" || segments.Length - 1 > HierarchyPaging.MaxDepth)
                throw new ArgumentException("Invalid prefab hierarchyKey.");
            var indices = new int[segments.Length - 1];
            for (int i = 0; i < indices.Length; i++)
            {
                string segment = segments[i + 1];
                if (
                    !int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out indices[i])
                    || indices[i].ToString(CultureInfo.InvariantCulture) != segment
                )
                    throw new ArgumentException("Invalid sibling index in prefab hierarchyKey.");
            }
            return indices;
        }

        /// <summary>
        /// Finds a GameObject within loaded prefab contents by name or path.
        /// </summary>
        private static GameObject FindInPrefabContents(GameObject prefabContents, string target, bool relativePathOnly = false)
        {
            if (string.IsNullOrEmpty(target))
            {
                // Return root if no target specified
                return prefabContents;
            }

            // Transform.Find silently chooses one sibling when names or full paths repeat.
            // Resolve every candidate before choosing a mutation target, including parents/deletions.
            GameObject match = null;
            foreach (Transform t in prefabContents.GetComponentsInChildren<Transform>(true))
            {
                if (relativePathOnly && t == prefabContents.transform)
                    continue;
                bool matches;
                if (!relativePathOnly && !target.Contains("/"))
                    matches = t.name == target;
                else
                {
                    // Consume real parent names. A slash inside a literal name is never a path separator.
                    Transform current = t;
                    int end = target.Length;
                    matches = false;
                    while (current != null && end > 0)
                    {
                        int slash = target.LastIndexOf('/', end - 1);
                        if (end == slash + 1 || current.name != target.Substring(slash + 1, end - slash - 1))
                            break;
                        if (slash < 0)
                        {
                            matches = current.parent == prefabContents.transform || (!relativePathOnly && current == prefabContents.transform);
                            break;
                        }
                        if (current == prefabContents.transform)
                            break;
                        end = slash;
                        current = current.parent;
                    }
                }
                if (matches)
                {
                    if (match != null)
                        throw new ArgumentException($"Prefab selector '{target}' is ambiguous. Use a unique hierarchy path; no changes were saved.");
                    match = t.gameObject;
                }
            }
            return match;
        }

        /// <summary>
        /// Applies modifications to a GameObject within loaded prefab contents.
        /// Returns (modified: bool, error: ErrorResponse or null).
        /// </summary>
        private static (bool modified, ErrorResponse error) ApplyModificationsToPrefabObject(
            GameObject targetGo,
            JObject @params,
            GameObject prefabRoot,
            string editingPrefabPath
        )
        {
            string shapeError = ValidateModificationParameterShapes(@params);
            if (shapeError != null)
                return (false, new ErrorResponse(shapeError));
            var removals = new List<Component>();
            string componentError = ValidatePrefabComponentPlan(targetGo, @params, removals);
            if (componentError != null)
                return (false, new ErrorResponse(componentError));
            bool modified = false;

            // Name change
            string newName = @params["name"]?.ToString();
            if (!string.IsNullOrEmpty(newName) && targetGo.name != newName)
            {
                if (targetGo == prefabRoot)
                    return (
                        false,
                        new ErrorResponse("The prefab root takes its name from the asset filename. Rename the prefab asset to change its root name.")
                    );
                targetGo.name = newName;
                modified = true;
            }

            // Active state
            bool? setActive = @params["setActive"]?.ReadScalar<bool?>();
            if (setActive.HasValue && targetGo.activeSelf != setActive.Value)
            {
                targetGo.SetActive(setActive.Value);
                modified = true;
            }

            // Tag
            string tag = @params["tag"]?.ToString();
            if (tag != null)
            {
                string tagToSet = string.IsNullOrEmpty(tag) ? "Untagged" : tag;
                try
                {
                    if (
                        tag.Length == 0
                        || (tagToSet != "Untagged" && !UnityEditorInternal.InternalEditorUtility.tags.Contains(tagToSet))
                        || !targetGo.CompareTag(tagToSet)
                    )
                    {
                        targetGo.tag = tagToSet;
                        modified = true;
                    }
                }
                catch (Exception ex)
                {
                    return (false, new ErrorResponse($"Failed to set tag to '{tagToSet}': {ex.Message}"));
                }
            }

            // Layer
            string layerName = @params["layer"]?.ToString();
            if (!string.IsNullOrEmpty(layerName))
            {
                int layerId = LayerMask.NameToLayer(layerName);
                if (layerId == -1)
                {
                    return (false, new ErrorResponse($"Invalid layer specified: '{layerName}'. Use a valid layer name."));
                }
                if (targetGo.layer != layerId)
                {
                    targetGo.layer = layerId;
                    modified = true;
                }
            }

            // Parent change (within prefab hierarchy)
            JToken parentToken = @params["parent"];
            if (parentToken != null)
            {
                string parentTarget = parentToken.ToString();
                Transform newParent = null;

                if (string.IsNullOrEmpty(parentTarget) && targetGo != prefabRoot)
                {
                    return (
                        false,
                        new ErrorResponse($"Cannot detach '{targetGo.name}' from the prefab root. Specify a parent name or path within the prefab.")
                    );
                }

                if (!string.IsNullOrEmpty(parentTarget))
                {
                    GameObject parentGo = FindInPrefabContents(prefabRoot, parentTarget);
                    if (parentGo == null)
                    {
                        return (false, new ErrorResponse($"Parent '{parentTarget}' not found in prefab."));
                    }
                    if (parentGo.transform.IsChildOf(targetGo.transform))
                    {
                        return (false, new ErrorResponse($"Cannot parent '{targetGo.name}' to '{parentGo.name}' as it would create a hierarchy loop."));
                    }
                    newParent = parentGo.transform;
                }

                if (targetGo.transform.parent != newParent)
                {
                    targetGo.transform.SetParent(newParent, true);
                    modified = true;
                }
            }

            // Apply explicit local fields after reparenting; omitted fields keep their world-preserving result.
            Vector3? position = VectorParsing.ParseVector3(@params["position"]);
            Vector3? rotation = VectorParsing.ParseVector3(@params["rotation"]);
            Vector3? scale = VectorParsing.ParseVector3(@params["scale"]);

            if (position.HasValue && !targetGo.transform.localPosition.Equals(position.Value))
            {
                targetGo.transform.localPosition = position.Value;
                modified = true;
            }
            if (rotation.HasValue && !targetGo.transform.localEulerAngles.Equals(rotation.Value))
            {
                Vector3 angles = rotation.Value;
                var desired = Quaternion.Euler(angles.x % 360f, angles.y % 360f, angles.z % 360f);
                Quaternion current = targetGo.transform.localRotation;
                // Opposite quaternion signs encode the same orientation.
                var oppositeSign = new Quaternion(-desired.x, -desired.y, -desired.z, -desired.w);
                if (!current.Equals(desired) && !current.Equals(oppositeSign))
                {
                    targetGo.transform.localRotation = desired;
                    modified = true;
                }
            }
            if (scale.HasValue && !targetGo.transform.localScale.Equals(scale.Value))
            {
                targetGo.transform.localScale = scale.Value;
                modified = true;
            }

            var additions = @params["componentsToAdd"] as JArray;
            if (removals.Count > 0 || additions?.Count > 0)
            {
                ErrorResponse error = ApplyPrefabComponentChanges(targetGo, removals, additions);
                if (error != null)
                    return (false, error);
                modified = true;
            }

            // Create child GameObjects (supports single object or array)
            JToken createChildToken = @params["createChild"] ?? @params["create_child"];
            if (createChildToken != null)
            {
                // Handle array of children
                if (createChildToken is JArray childArray)
                {
                    foreach (var childToken in childArray)
                    {
                        var childResult = CreateSingleChildInPrefab(childToken, targetGo, prefabRoot, editingPrefabPath);
                        if (childResult.error != null)
                        {
                            return (false, childResult.error);
                        }
                        if (childResult.created)
                        {
                            modified = true;
                        }
                    }
                }
                else
                {
                    // Handle single child object
                    var childResult = CreateSingleChildInPrefab(createChildToken, targetGo, prefabRoot, editingPrefabPath);
                    if (childResult.error != null)
                    {
                        return (false, childResult.error);
                    }
                    if (childResult.created)
                    {
                        modified = true;
                    }
                }
            }

            // Delete child GameObjects (supports single string or array of paths/names)
            JToken deleteChildToken = @params["deleteChild"] ?? @params["delete_child"];
            if (deleteChildToken != null)
            {
                var deleteResult = RemoveChildren(deleteChildToken, targetGo, prefabRoot);
                if (deleteResult.error != null)
                {
                    return (false, deleteResult.error);
                }
                if (deleteResult.removedCount > 0)
                {
                    modified = true;
                }
            }

            // Set properties on existing components
            JObject componentProperties = @params["componentProperties"] as JObject ?? @params["component_properties"] as JObject;
            if (componentProperties != null && componentProperties.Count > 0)
            {
                var errors = new List<string>();
                var candidates = targetGo.GetComponents<Component>();
                foreach (var entry in componentProperties.Properties())
                {
                    string typeName = entry.Name;
                    Component component = SelectPrefabComponent(typeName, candidates);

                    if (entry.Value is not JObject props || !props.HasValues)
                    {
                        continue;
                    }

                    foreach (var prop in props.Properties())
                    {
                        if (!ComponentOps.SetProperty(component, prop.Name, prop.Value, out string setError))
                        {
                            errors.Add($"{typeName}.{prop.Name}: {setError}");
                        }
                        else
                        {
                            modified = true;
                        }
                    }
                }

                if (errors.Count > 0)
                {
                    return (false, new ErrorResponse($"Failed to set component properties (no changes saved): {string.Join("; ", errors)}"));
                }
            }

            return (modified, null);
        }

        private static readonly string[] ChildFields =
        {
            "name",
            "parent",
            "sourcePrefabPath",
            "source_prefab_path",
            "primitiveType",
            "primitive_type",
            "position",
            "rotation",
            "scale",
            "componentsToAdd",
            "components_to_add",
            "tag",
            "layer",
            "setActive",
            "set_active",
        };

        internal static JObject NormalizeModificationAliases(JObject source)
        {
            var result = (JObject)source.DeepClone();
            foreach (
                string canonical in new[]
                {
                    "prefabPath",
                    "previewOnly",
                    "previewScope",
                    "setActive",
                    "componentsToRemove",
                    "componentProperties",
                    "createChild",
                    "deleteChild",
                }
            )
                ManageGameObject.ResolveParameterAlias(result, canonical, StringCaseUtility.ToSnakeCase(canonical));
            ManageGameObjectCommon.ValidateComponentAdditions(result);
            JToken children = result["createChild"];
            if (children != null)
                foreach (JToken childToken in children is JArray array ? (IEnumerable<JToken>)array : new[] { children })
                {
                    if (childToken is not JObject child)
                        throw new ArgumentException("'create_child' must be an object or array of objects with child properties.");
                    foreach (var field in child.Properties())
                        if (!ChildFields.Contains(field.Name))
                            throw new ArgumentException($"Unsupported create_child key '{field.Name}'. Supported keys: {string.Join(", ", ChildFields)}.");
                    foreach (string canonical in new[] { "sourcePrefabPath", "primitiveType", "setActive" })
                        ManageGameObject.ResolveParameterAlias(child, canonical, StringCaseUtility.ToSnakeCase(canonical));
                    ManageGameObjectCommon.ValidateComponentAdditions(child);
                }
            return result;
        }

        private static string RemovalDependency(Type removed, List<Type> remaining)
        {
            foreach (Type type in remaining)
            foreach (RequireComponent requirement in type.GetCustomAttributes(typeof(RequireComponent), true))
            foreach (Type required in new[] { requirement.m_Type0, requirement.m_Type1, requirement.m_Type2 })
                if (required != null && required.IsAssignableFrom(removed) && !remaining.Any(required.IsAssignableFrom))
                    return $"Cannot remove component '{removed.Name}': '{type.Name}' requires it.";
            return null;
        }

        private static ErrorResponse ApplyPrefabComponentChanges(GameObject target, List<Component> removals, JArray additions)
        {
            int nextAddition = 0;
            int additionCount = additions?.Count ?? 0;
            while (removals.Count > 0 || nextAddition < additionCount)
            {
                // Free singleton slots first, but keep the last provider of a live RequireComponent
                // until its replacement is present (or the dependent itself has been removed).
                string blocked = null;
                if (removals.Count > 0)
                {
                    var present = target.GetComponents<Component>();
                    int ready = removals.FindIndex(component =>
                    {
                        var remaining = present.Where(item => item != null && item != component).Select(item => item.GetType()).ToList();
                        blocked = RemovalDependency(component.GetType(), remaining);
                        return blocked == null;
                    });
                    if (ready >= 0)
                    {
                        Component selected = removals[ready];
                        string typeName = selected.GetType().Name;
                        UnityEngine.Object.DestroyImmediate(selected);
                        if (selected != null)
                            return new ErrorResponse($"Unity did not remove component '{typeName}' from '{target.name}'. No changes saved.");
                        removals.RemoveAt(ready);
                        continue;
                    }
                }
                if (nextAddition == additionCount)
                    return new ErrorResponse(blocked);
                ErrorResponse error = AddPrefabComponent(target, additions[nextAddition++], checkCurrentTypes: removals.Count > 0);
                if (error != null)
                    return error;
            }
            return null;
        }

        private static ErrorResponse AddPrefabComponent(GameObject target, JToken definition, bool checkCurrentTypes = false)
        {
            var (typeName, properties) = ManageGameObjectCommon.ReadComponentAddition(definition);
            if (!ComponentResolver.TryResolve(typeName, out Type type, out string error))
                return new ErrorResponse($"Component type '{typeName}' not found: {error}");
            if (checkCurrentTypes)
            {
                var present = target.GetComponents<Component>().Where(component => component != null).Select(component => component.GetType()).ToList();
                string additionError = GameObjectComponentHelpers.ValidateAdditionPlan(present, new[] { type });
                if (additionError != null)
                    return new ErrorResponse(additionError);
            }

            Component added = target.AddComponent(type);
            if (added == null)
                return new ErrorResponse($"Unity did not add component '{typeName}' to '{target.name}'. No changes saved.");

            if (properties != null)
                foreach (JProperty property in properties.Properties())
                    if (!ComponentOps.SetProperty(added, property.Name, property.Value, out error))
                        return new ErrorResponse($"Failed to set '{typeName}.{property.Name}' on '{target.name}': {error}. No changes saved.");
            return null;
        }

        internal static Component SelectPrefabComponent(string selector, IEnumerable<Component> components) =>
            SelectPrefabComponent(selector, components, component => component != null ? component.GetType() : null);

        private static T SelectPrefabComponent<T>(string selector, IEnumerable<T> candidates, Func<T, Type> getType)
        {
            string typeName = selector;
            int occurrence = -1;
            int bracket = selector.LastIndexOf('[');
            if (bracket >= 0 && selector.EndsWith("]", StringComparison.Ordinal))
            {
                if (
                    !int.TryParse(
                        selector.Substring(bracket + 1, selector.Length - bracket - 2),
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out occurrence
                    )
                )
                    throw new ArgumentException($"Invalid component selector '{selector}'. Use Type[zero-based index].");
                typeName = selector.Substring(0, bracket);
            }
            if (!ComponentResolver.TryResolve(typeName, out Type type, out string error))
                throw new ArgumentException($"Component type '{typeName}' not found: {error}");
            T[] matches = candidates.Where(candidate => type.IsAssignableFrom(getType(candidate))).ToArray();
            if (matches.Length == 0)
                throw new ArgumentException($"Component '{typeName}' not found on the target.");
            if (occurrence >= matches.Length)
                throw new ArgumentException($"Component selector '{selector}' is out of range. Found {matches.Length} matching components.");
            if (occurrence < 0 && matches.Length > 1)
                throw new ArgumentException(
                    $"Component '{typeName}' is ambiguous. Found {matches.Length} matches; specify '{typeName}[index]' with a zero-based index."
                );
            return matches[Math.Max(occurrence, 0)];
        }

        private static string ValidatePrefabComponentPlan(GameObject target, JObject parameters, List<Component> removals = null)
        {
            try
            {
                if (removals != null && parameters["componentsToRemove"] is JArray removed)
                {
                    Component[] original = target.GetComponents<Component>();
                    foreach (JToken token in removed)
                    {
                        Component selected = SelectPrefabComponent(token.ToString(), original);
                        if (removals.Contains(selected))
                            return $"Component '{token}' is already selected for removal.";
                        removals.Add(selected);
                    }
                }
                List<Type> planned = ManageGameObjectCommon.ValidateComponentParameters(parameters, removals != null, target, removals);
                if (removals != null)
                {
                    foreach (Component selected in removals)
                    {
                        string dependency = RemovalDependency(selected.GetType(), planned);
                        if (dependency != null)
                            return dependency;
                    }
                    if (parameters["componentProperties"] is JObject properties)
                        foreach (JProperty entry in properties.Properties())
                            SelectPrefabComponent(entry.Name, planned, type => type);
                }
                return null;
            }
            catch (ArgumentException error)
            {
                return error.Message;
            }
        }

        private static string ValidatePrefabStringToken(JToken token, string field)
        {
            // The default Command JSON parser represents ISO string names/selectors as Date tokens.
            return token != null && token.Type != JTokenType.Null && token.Type != JTokenType.String && token.Type != JTokenType.Date
                ? $"'{field}' must be a string."
                : null;
        }

        private static string ValidateModificationStringTokens(JObject parameters)
        {
            foreach (string field in new[] { "target", "name", "parent" })
            {
                if (field == "target" && parameters[field] is JObject)
                    continue;
                string error = ValidatePrefabStringToken(parameters[field], field);
                if (error != null)
                    return error;
            }
            JToken create = parameters["createChild"] ?? parameters["create_child"];
            if (create != null)
            {
                foreach (JToken entry in create is JArray array ? (IEnumerable<JToken>)array : new[] { create })
                {
                    if (entry is not JObject child)
                        continue;
                    foreach (string field in new[] { "name", "parent" })
                    {
                        string error = ValidatePrefabStringToken(child[field], "create_child." + field);
                        if (error != null)
                            return error;
                    }
                }
            }
            JToken delete = parameters["deleteChild"] ?? parameters["delete_child"];
            if (delete != null)
            {
                foreach (JToken entry in delete is JArray array ? (IEnumerable<JToken>)array : new[] { delete })
                {
                    if (entry is JObject child)
                    {
                        string error = ValidatePrefabStringToken(child["name"], "delete_child.name");
                        if (error != null)
                            return error;
                    }
                }
            }
            return null;
        }

        private static string ValidateModificationParameterShapes(JObject parameters, bool child = false)
        {
            foreach (string field in new[] { "position", "rotation", "scale" })
            {
                JToken token = parameters[field];
                if (token == null || token.Type == JTokenType.Null)
                    continue;
                JToken[] components;
                if (token is JArray vector && vector.Count == 3)
                    components = vector.ToArray();
                else if (token is JObject obj && obj.ContainsKey("x") && obj.ContainsKey("y") && obj.ContainsKey("z"))
                    components = new[] { obj["x"], obj["y"], obj["z"] };
                else
                    return $"{field} must be a three-component array or an object with x, y and z.";
                foreach (JToken component in components)
                {
                    if (component == null || component.Type == JTokenType.Null)
                        return $"{field} components must be finite numbers.";
                    try
                    {
                        component.ReadScalar<float>();
                    }
                    catch (ArgumentException)
                    {
                        return $"{field} components must be finite numbers or numeric strings.";
                    }
                }
            }

            if (child)
                return null;
            JToken removals = parameters["componentsToRemove"];
            if (removals != null && removals.Type != JTokenType.Null)
            {
                if (removals is not JArray components)
                    return "componentsToRemove must be an array.";
                foreach (JToken component in components)
                    if (component.Type != JTokenType.String || string.IsNullOrWhiteSpace(component.Value<string>()))
                        return "componentsToRemove entries must be nonempty component type strings.";
            }

            foreach (string field in new[] { "componentProperties", "component_properties" })
            {
                JToken token = parameters[field];
                if (token == null || token.Type == JTokenType.Null)
                    continue;
                if (token is not JObject properties || properties.Properties().Any(property => property.Value is not JObject))
                    return $"{field} must be an object whose component entries are property objects.";
            }
            JToken children = parameters["createChild"] ?? parameters["create_child"];
            if (children != null)
            {
                foreach (JToken entry in children is JArray array ? array : new JArray(children.DeepClone()))
                {
                    if (entry is not JObject childParameters)
                        return "'create_child' must be an object or array of objects with child properties.";
                    string error = ValidateModificationParameterShapes(childParameters, true);
                    if (error != null)
                        return $"create_child: {error}";
                }
            }
            return null;
        }

        /// <summary>
        /// Creates a single child GameObject within the prefab contents.
        /// </summary>
        private static (bool created, ErrorResponse error) CreateSingleChildInPrefab(
            JToken createChildToken,
            GameObject defaultParent,
            GameObject prefabRoot,
            string editingPrefabPath
        )
        {
            JObject childParams;
            if (createChildToken is JObject obj)
            {
                childParams = obj;
            }
            else
            {
                return (false, new ErrorResponse("'create_child' must be an object with child properties."));
            }

            // Required: name
            string childName = childParams["name"]?.ToString();
            if (string.IsNullOrEmpty(childName))
            {
                return (false, new ErrorResponse("'create_child.name' is required."));
            }

            // Optional: parent (defaults to the target object)
            string parentName = childParams["parent"]?.ToString();
            Transform parentTransform = defaultParent.transform;
            if (!string.IsNullOrEmpty(parentName))
            {
                GameObject parentGo = FindInPrefabContents(prefabRoot, parentName);
                if (parentGo == null)
                {
                    return (false, new ErrorResponse($"Parent '{parentName}' not found in prefab for create_child."));
                }
                parentTransform = parentGo.transform;
            }

            // Create the GameObject
            GameObject newChild;
            string sourcePrefabPath = childParams["sourcePrefabPath"]?.ToString() ?? childParams["source_prefab_path"]?.ToString();
            string primitiveType = childParams["primitiveType"]?.ToString() ?? childParams["primitive_type"]?.ToString();

            if (!string.IsNullOrEmpty(sourcePrefabPath) && !string.IsNullOrEmpty(primitiveType))
            {
                return (false, new ErrorResponse("'source_prefab_path' and 'primitive_type' are mutually exclusive in create_child."));
            }

            string componentError = ValidatePrefabComponentPlan(null, childParams);
            if (componentError != null)
                return (false, new ErrorResponse(componentError));

            if (!string.IsNullOrEmpty(sourcePrefabPath))
            {
                string sanitizedSourcePath = AssetPathUtility.GetContainedAssetPath(sourcePrefabPath);
                if (string.IsNullOrEmpty(sanitizedSourcePath))
                {
                    return (false, new ErrorResponse($"Invalid source_prefab_path '{sourcePrefabPath}'. Path traversal sequences are not allowed."));
                }

                if (!string.IsNullOrEmpty(editingPrefabPath) && sanitizedSourcePath.Equals(editingPrefabPath, StringComparison.OrdinalIgnoreCase))
                {
                    return (false, new ErrorResponse($"Cannot nest prefab '{sanitizedSourcePath}' inside itself. This would create a circular reference."));
                }

                GameObject sourcePrefabAsset = AssetDatabase.LoadAssetAtPath<GameObject>(sanitizedSourcePath);
                if (sourcePrefabAsset == null)
                {
                    return (false, new ErrorResponse($"Source prefab not found at path: '{sanitizedSourcePath}'."));
                }

                componentError = ValidatePrefabComponentPlan(sourcePrefabAsset, childParams);
                if (componentError != null)
                    return (false, new ErrorResponse(componentError));

                newChild = PrefabUtility.InstantiatePrefab(sourcePrefabAsset, parentTransform) as GameObject;
                if (newChild == null)
                {
                    return (false, new ErrorResponse($"Failed to instantiate prefab from '{sanitizedSourcePath}' as nested child."));
                }
                newChild.name = childName;
            }
            else if (!string.IsNullOrEmpty(primitiveType))
            {
                try
                {
                    PrimitiveType type = (PrimitiveType)Enum.Parse(typeof(PrimitiveType), primitiveType, true);
                    newChild = GameObject.CreatePrimitive(type);
                    newChild.name = childName;
                }
                catch (ArgumentException)
                {
                    return (
                        false,
                        new ErrorResponse($"Invalid primitive type: '{primitiveType}'. Valid types: {string.Join(", ", Enum.GetNames(typeof(PrimitiveType)))}")
                    );
                }
            }
            else
            {
                newChild = new GameObject(childName);
            }

            // Ensure local-space transform (worldPositionStays=false) for all creation modes
            newChild.transform.SetParent(parentTransform, false);

            // Apply transform properties
            Vector3? position = VectorParsing.ParseVector3(childParams["position"]);
            Vector3? rotation = VectorParsing.ParseVector3(childParams["rotation"]);
            Vector3? scale = VectorParsing.ParseVector3(childParams["scale"]);

            if (position.HasValue)
            {
                newChild.transform.localPosition = position.Value;
            }
            if (rotation.HasValue)
            {
                newChild.transform.localEulerAngles = rotation.Value;
            }
            if (scale.HasValue)
            {
                newChild.transform.localScale = scale.Value;
            }

            // Add components
            JArray componentsToAdd = childParams["componentsToAdd"] as JArray ?? childParams["components_to_add"] as JArray;
            componentError = ValidatePrefabComponentPlan(newChild, childParams);
            if (componentError != null)
            {
                UnityEngine.Object.DestroyImmediate(newChild);
                return (false, new ErrorResponse(componentError));
            }
            if (componentsToAdd != null)
            {
                foreach (JToken definition in componentsToAdd)
                {
                    ErrorResponse error = AddPrefabComponent(newChild, definition);
                    if (error != null)
                    {
                        UnityEngine.Object.DestroyImmediate(newChild);
                        return (false, error);
                    }
                }
            }

            // Set tag if specified
            string tag = childParams["tag"]?.ToString();
            if (!string.IsNullOrEmpty(tag))
            {
                try
                {
                    newChild.tag = tag;
                }
                catch (Exception ex)
                {
                    UnityEngine.Object.DestroyImmediate(newChild);
                    return (false, new ErrorResponse($"Failed to set tag '{tag}' on child '{childName}': {ex.Message}"));
                }
            }

            // Set layer if specified
            string layerName = childParams["layer"]?.ToString();
            if (!string.IsNullOrEmpty(layerName))
            {
                int layerId = LayerMask.NameToLayer(layerName);
                if (layerId == -1)
                {
                    UnityEngine.Object.DestroyImmediate(newChild);
                    return (false, new ErrorResponse($"Invalid layer '{layerName}' for child '{childName}'. Use a valid layer name."));
                }
                newChild.layer = layerId;
            }

            // Set active state
            bool? setActive = childParams["setActive"]?.ReadScalar<bool?>() ?? childParams["set_active"]?.ReadScalar<bool?>();
            if (setActive.HasValue)
            {
                newChild.SetActive(setActive.Value);
            }

            McpLog.Info($"[ManagePrefabs] Created child '{childName}' under '{parentTransform.name}' in prefab.");
            return (true, null);
        }

        /// <summary>
        /// Removes child GameObjects from a prefab.
        /// </summary>
        private static (int removedCount, ErrorResponse error) RemoveChildren(JToken deleteChildToken, GameObject targetGo, GameObject prefabRoot)
        {
            int removedCount = 0;

            // Normalize to array
            JArray childrenToDelete;
            if (deleteChildToken is JArray arr)
            {
                childrenToDelete = arr;
            }
            else
            {
                childrenToDelete = new JArray { deleteChildToken };
            }

            // Resolve all paths against the original hierarchy, before deleting an ancestor
            // can make a later descendant (or duplicate) path disappear.
            var resolvedChildren = new List<Transform>();
            foreach (var childToken in childrenToDelete)
            {
                string childPath = childToken.Type == JTokenType.String ? childToken.ToString() : (childToken as JObject)?["name"]?.ToString();
                if (string.IsNullOrEmpty(childPath))
                {
                    return (removedCount, new ErrorResponse("'deleteChild'/'delete_child' entries must be a string or object with 'name' field."));
                }

                // Find the child to remove
                GameObject child = FindInPrefabContents(targetGo, childPath, relativePathOnly: true);
                Transform childToRemove = child != null ? child.transform : null;
                if (childToRemove == null)
                {
                    return (removedCount, new ErrorResponse($"Child '{childPath}' not found under '{targetGo.name}'."));
                }

                if (!resolvedChildren.Contains(childToRemove))
                    resolvedChildren.Add(childToRemove);
            }

            // Only destroy topmost requested objects; descendants are removed with them.
            var removalRoots = resolvedChildren.Where(child => !resolvedChildren.Any(other => other != child && child.IsChildOf(other))).ToList();
            foreach (var childToRemove in removalRoots)
            {
                string childName = childToRemove.name;
                UnityEngine.Object.DestroyImmediate(childToRemove.gameObject);
                removedCount++;
                McpLog.Info($"[ManagePrefabs] Removed child '{childName}' under '{targetGo.name}' in prefab.");
            }

            return (removedCount, null);
        }

        #endregion

        #region Hierarchy Builder

        /// <summary>
        /// Builds one bounded preorder page without retaining loaded prefab objects.
        /// </summary>
        /// <param name="root">The root transform of the prefab.</param>
        /// <param name="mainPrefabPath">Asset path of the main prefab.</param>
        /// <returns>Bounded hierarchy items, scope limits and continuation metadata.</returns>
        private static JObject BuildHierarchyPage(
            Transform root,
            string mainPrefabPath,
            HierarchyPaging.Options options,
            HierarchyPaging.State state,
            CancellationToken cancellationToken
        )
        {
            var budget = new HierarchyPaging.Budget(cancellationToken);
            var items = new JArray();
            int bytes = 0;
            bool outputLimited = false;
            var indices = new List<int>(state.NextPath);
            var ancestors = new List<Transform> { root };
            Transform current = root;
            foreach (int index in indices)
            {
                budget.Spend();
                if (index < 0 || index >= current.childCount)
                    throw new ArgumentException("stale_cursor: prefab hierarchy changed; restart.");
                current = current.GetChild(index);
                ancestors.Add(current);
            }
            while (current != null && items.Count < options.PageSize && budget.Used <= HierarchyPaging.WorkLimit - 512)
            {
                budget.Spend();
                var go = current.gameObject;
                string path = HierarchyPaging.ObjectPath(current, budget);
                var types = HierarchyPaging.ComponentNames(go, budget, true, out int componentCount);
                int nestingDepth = 0;
                string nearestNestedPath = null;
                for (int i = 1; i < ancestors.Count - 1; i++)
                {
                    budget.Spend();
                    if (PrefabUtility.IsAnyPrefabInstanceRoot(ancestors[i].gameObject))
                    {
                        nestingDepth++;
                        nearestNestedPath = budget.Text(PrefabUtilityHelper.GetNestedPrefabPath(ancestors[i].gameObject));
                    }
                }
                bool nested = PrefabUtility.IsAnyPrefabInstanceRoot(go);
                bool isRoot = current == root;
                string nestedPath = nested ? budget.Text(PrefabUtilityHelper.GetNestedPrefabPath(go)) : null;
                var item = new JObject
                {
                    ["name"] = budget.Text(go.name),
                    ["path"] = path,
                    ["hierarchyKey"] = indices.Count == 0 ? "0" : "0/" + string.Join("/", indices),
                    ["instanceId"] = go.GetInstanceIDCompat(),
                    ["activeSelf"] = go.activeSelf,
                    ["childCount"] = current.childCount,
                    ["componentTypes"] = JArray.FromObject(types),
                    ["componentCount"] = componentCount,
                    ["componentTypesTruncated"] = componentCount > HierarchyPaging.ComponentLimit,
                    ["prefab"] = new JObject
                    {
                        ["isRoot"] = isRoot,
                        ["isNestedRoot"] = nested,
                        ["nestingDepth"] =
                            isRoot ? 0
                            : nested ? nestingDepth + 1
                            : -1,
                        ["assetPath"] = nested ? nestedPath : budget.Text(mainPrefabPath),
                        ["parentPath"] =
                            nested && !isRoot
                                ? nestingDepth > 0
                                    ? nearestNestedPath
                                    : budget.Text(AssetDatabase.GetAssetPath(root.gameObject))
                                : null,
                    },
                };
                int itemBytes = HierarchyPaging.CompactBytes(item) + 1;
                if (bytes + itemBytes > HierarchyPaging.OutputLimit - 8192)
                {
                    outputLimited = true;
                    break;
                }
                items.Add(item);
                bytes += itemBytes;
                state.Count++;
                if (current.childCount > 0 && indices.Count < options.Depth)
                {
                    budget.Spend();
                    indices.Add(0);
                    current = current.GetChild(0);
                    ancestors.Add(current);
                    continue;
                }
                state.DepthLimited |= current.childCount > 0 && indices.Count == options.Depth;
                current = null;
                while (indices.Count > 0)
                {
                    budget.Spend();
                    int last = indices.Count - 1;
                    Transform parent = ancestors[last];
                    int next = indices[last] + 1;
                    ancestors.RemoveAt(ancestors.Count - 1);
                    if (next < parent.childCount)
                    {
                        indices[last] = next;
                        current = parent.GetChild(next);
                        ancestors.Add(current);
                        break;
                    }
                    indices.RemoveAt(last);
                }
            }
            budget.Token.ThrowIfCancellationRequested();
            state.NextPath = indices.ToArray();
            return new JObject
            {
                ["prefabPath"] = mainPrefabPath,
                ["revision"] = state.Revision,
                ["items"] = items,
                ["total"] = current == null ? new JValue(state.Count) : JValue.CreateNull(),
                ["total_known"] = current == null,
                ["next_cursor"] = current != null ? HierarchyPaging.Save(state) : null,
                ["truncated"] = current != null,
                ["depth_limited"] = state.DepthLimited,
                ["max_depth"] = options.Depth,
                ["page_size"] = options.PageSize,
                ["work_used"] = budget.Used,
                ["work_limit"] = HierarchyPaging.WorkLimit,
                ["work_limited"] = current != null && !outputLimited && items.Count < options.PageSize,
                ["output_limit_bytes"] = HierarchyPaging.OutputLimit,
                ["output_limited"] = outputLimited,
                ["metadata_truncated"] = budget.Truncated,
                ["component_type_limit"] = HierarchyPaging.ComponentLimit,
                ["string_limit"] = HierarchyPaging.StringLimit,
                ["hierarchy_key_limit"] = 1 + HierarchyPaging.MaxDepth * 11,
                ["cursor_ttl_seconds"] = HierarchyPaging.CursorLifetimeSeconds,
                ["ordering"] = "depth_first_preorder_sibling_index",
                ["consistency"] = "prefab_revision_bound",
                ["scope"] = "Root and descendants through max_depth, inclusive; deeper descendants are excluded.",
                ["instance_id_lifetime"] = "Prefab contents IDs belong to this load only; use hierarchyKey across pages.",
                ["native_load_limitation"] =
                    "Unity LoadPrefabContents synchronously loads the full asset before bounded managed traversal; it cannot be preempted by these limits.",
            };
        }

        #endregion

        #region Prefab Stage

        private static object OpenPrefabStage(string requestedPath)
        {
            if (string.IsNullOrWhiteSpace(requestedPath))
            {
                return new ErrorResponse("Either 'prefabPath' or 'path' parameter is required for open_prefab_stage.");
            }

            string sanitizedPath = AssetPathUtility.GetContainedAssetPath(requestedPath);
            if (sanitizedPath == null)
            {
                return new ErrorResponse($"Invalid prefab path (path traversal detected): '{requestedPath}'.");
            }

            if (!sanitizedPath.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
            {
                return new ErrorResponse($"Prefab path must be within the Assets folder. Got: '{sanitizedPath}'.");
            }

            if (!sanitizedPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
            {
                return new ErrorResponse($"Prefab path must end with '.prefab'. Got: '{sanitizedPath}'.");
            }

            try
            {
                GameObject prefabAsset = AssetDatabase.LoadAssetAtPath<GameObject>(sanitizedPath);
                if (prefabAsset == null)
                {
                    return new ErrorResponse($"Prefab asset not found at '{sanitizedPath}'.");
                }

                var prefabStage = PrefabStageUtility.OpenPrefab(sanitizedPath);
                SynchronizeStageInspectors();
                bool enteredStage =
                    prefabStage != null
                    && string.Equals(prefabStage.assetPath, sanitizedPath, StringComparison.OrdinalIgnoreCase)
                    && prefabStage.prefabContentsRoot != null;

                if (!enteredStage)
                {
                    return new ErrorResponse(
                        $"Failed to open prefab stage for '{sanitizedPath}'. PrefabStageUtility.OpenPrefab did not enter the requested prefab stage."
                    );
                }

                return new SuccessResponse(
                    $"Opened prefab stage for '{sanitizedPath}'.",
                    new
                    {
                        prefabPath = sanitizedPath,
                        openedPrefabPath = prefabStage.assetPath,
                        rootName = prefabStage.prefabContentsRoot.name,
                        enteredPrefabStage = enteredStage,
                    }
                );
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Error opening prefab stage: {e.Message}");
            }
        }

        private static int[] HierarchyIndices(Transform root, Transform target)
        {
            var indices = new Stack<int>();
            for (Transform current = target; current != root; current = current.parent)
            {
                if (current == null || indices.Count >= 64)
                    return null;
                indices.Push(current.GetSiblingIndex());
            }
            return indices.ToArray();
        }

        private static Transform SavedTarget(string path, int[] indices)
        {
            if (indices == null || indices.Length > 64)
                return null;
            var root = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (root == null)
                return null;
            Transform selected = root.transform;
            foreach (int index in indices)
            {
                if (selected == null || index < 0 || index >= selected.childCount)
                    return null;
                selected = selected.GetChild(index);
            }
            return selected;
        }

        internal static JObject SavedVerification(string path, int[] indices, GlobalObjectId? originalId, JObject requested)
        {
            try
            {
                Transform selected = SavedTarget(path, indices);
                if (selected == null)
                    return PostEditVerification.Unavailable("saved_prefab_target", "saved_target_unavailable");
                if (
                    (indices.Length > 0 || originalId.HasValue)
                    && (
                        !originalId.HasValue
                        || originalId.Value.targetObjectId == 0
                        || !originalId.Value.Equals(GlobalObjectId.GetGlobalObjectIdSlow(selected.gameObject))
                    )
                )
                    return PostEditVerification.Unavailable("saved_prefab_target", "saved_target_identity_changed");
                var observations = new PostEditVerification.Batch();
                var transformValues = new Dictionary<string, JToken>();
                var properties = requested["componentProperties"] as JObject ?? requested["component_properties"] as JObject;
                List<Component> components = PostEditVerification.Components(selected.gameObject, out bool componentsComplete);
                bool ambiguous = !componentsComplete || properties?.Count > 16;
                var expectations = new Dictionary<Component, IEnumerable<KeyValuePair<string, JToken>>>();
                foreach (JProperty entry in (properties?.Properties() ?? Enumerable.Empty<JProperty>()).Take(16))
                {
                    if (!componentsComplete || entry.Value is not JObject values)
                    {
                        ambiguous = true;
                        continue;
                    }
                    Component selectedComponent;
                    try
                    {
                        selectedComponent = SelectPrefabComponent(entry.Name, components);
                    }
                    catch (ArgumentException)
                    {
                        ambiguous = true;
                        continue;
                    }
                    var pairs = values.Properties().Select(value => new KeyValuePair<string, JToken>(value.Name, value.Value));
                    expectations[selectedComponent] = expectations.TryGetValue(selectedComponent, out var earlier) ? earlier.Concat(pairs) : pairs;
                }
                foreach (var pair in new[] { ("position", "localPosition"), ("rotation", "localEulerAngles"), ("scale", "localScale") })
                    if (requested[pair.Item1] != null)
                        transformValues[pair.Item2] = requested[pair.Item1];
                observations.CaptureProperties(
                    selected,
                    expectations.TryGetValue(selected, out var transformExpected) ? transformValues.Concat(transformExpected) : transformValues
                );
                foreach (Component component in components)
                {
                    if (component == selected)
                        continue;
                    observations.CaptureProperties(component, component != null && expectations.TryGetValue(component, out var expected) ? expected : null);
                }
                JObject result = observations.Observe();
                result["scope"] = "saved_prefab_selected_object_fields_and_component_references; no_child_traversal";
                result["asset_guid"] = AssetDatabase.AssetPathToGUID(path);
                result["active_self"] = selected.gameObject.activeSelf;
                var objectValues = new JArray();
                foreach (string field in new[] { "name", "tag", "layer" })
                {
                    string desired = requested[field]?.ToString();
                    if (desired == null || field != "tag" && desired.Length == 0)
                        continue;
                    if (field == "tag" && desired.Length == 0)
                        desired = "Untagged";
                    string actual =
                        field == "name" ? selected.name
                        : field == "tag" ? selected.gameObject.tag
                        : LayerMask.LayerToName(selected.gameObject.layer);
                    bool matches = string.Equals(desired, actual, StringComparison.Ordinal);
                    objectValues.Add(
                        new JObject
                        {
                            ["property"] = field,
                            ["value"] = actual.Length > 256 ? actual.Substring(0, 256) : actual,
                            ["value_truncated"] = actual.Length > 256,
                            ["matches_requested"] = matches,
                        }
                    );
                    if (!matches)
                    {
                        var findings = (JArray)result["findings"];
                        if (findings.Count < PostEditVerification.MaxFindings)
                            findings.Add(new JObject { ["code"] = "retained_value_differs", ["property_path"] = field });
                        else
                        {
                            ambiguous = true;
                            result["findings_truncated"] = true;
                        }
                        result["status"] = "issues_found";
                        result["further_fixes_required"] = true;
                    }
                }
                result["gameobject_values"] = objectValues;
                if (requested["setActive"]?.Type == JTokenType.Boolean && (bool)requested["setActive"] != selected.gameObject.activeSelf)
                {
                    ((JArray)result["findings"]).Add(new JObject { ["code"] = "retained_active_state_differs" });
                    result["status"] = "issues_found";
                    result["further_fixes_required"] = true;
                }
                var particleIssue = Vfx.VfxObservation.MissingParticleMaterial(selected.gameObject);
                if (particleIssue != null)
                {
                    var issues = (JArray)result["findings"];
                    if (issues.Count < PostEditVerification.MaxFindings)
                        issues.Add(particleIssue);
                    else
                        result["findings_truncated"] = true;
                    result["status"] = "issues_found";
                    result["further_fixes_required"] = true;
                }
                if (ambiguous || requested["createChild"] != null || requested["deleteChild"] != null || requested["parent"] != null)
                {
                    result["complete"] = false;
                    if ((string)result["status"] == "passed")
                    {
                        result["status"] = "incomplete";
                        result["further_fixes_required"] = JValue.CreateNull();
                    }
                }
                return result;
            }
            catch (Exception)
            {
                return PostEditVerification.Unavailable("saved_prefab_selected_object", "saved_state_readback_failed");
            }
        }

        internal static bool IsDirtyStageForAsset(string canonicalPath)
        {
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            return stage != null && stage.scene.isDirty && string.Equals(stage.assetPath, canonicalPath, StringComparison.OrdinalIgnoreCase);
        }

        private static string ValidateExpectedStagePath(JObject parameters, PrefabStage stage)
        {
            JToken token = parameters["prefabPath"] ?? parameters["path"];
            if (token == null)
                return null;
            if (token.Type != JTokenType.String || string.IsNullOrWhiteSpace(token.Value<string>()))
                return "Expected prefab path must be a nonempty string.";
            string path;
            try
            {
                path = AssetPathUtility.GetContainedAssetPath(token.Value<string>());
            }
            catch (Exception e) when (e is ArgumentException || e is IOException || e is UnauthorizedAccessException)
            {
                return $"Invalid expected prefab path: {e.Message}";
            }
            if (!path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                return "Expected prefab path must end with '.prefab'.";
            if (stage == null || !string.Equals(stage.assetPath, path, StringComparison.OrdinalIgnoreCase))
                return $"Expected prefab stage '{path}' is not the current prefab stage.";
            return null;
        }

        private static JObject SavedStageVerification(string path)
        {
            var report = SavedVerification(path, Array.Empty<int>(), null, new JObject());
            try
            {
                var root = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (root == null || report["findings"] is not JArray findings)
                    return report;
                const int maxObjects = 2048;
                var pending = new Queue<Transform>();
                pending.Enqueue(root.transform);
                int observed = 0;
                bool complete = true;
                while (pending.Count > 0)
                {
                    var current = pending.Dequeue();
                    observed++;
                    if (current != root.transform && Vfx.VfxObservation.MissingParticleMaterial(current.gameObject) is JObject issue)
                    {
                        if (findings.Count < PostEditVerification.MaxFindings)
                            findings.Add(issue);
                        else
                            report["findings_truncated"] = true;
                        report["status"] = "issues_found";
                        report["further_fixes_required"] = true;
                    }
                    for (int i = 0; i < current.childCount; i++)
                    {
                        if (observed + pending.Count >= maxObjects)
                        {
                            complete = false;
                            break;
                        }
                        pending.Enqueue(current.GetChild(i));
                    }
                }
                report["scope"] = "saved_prefab_root_fields_and_component_references; particle_materials_up_to_2048_objects";
                report["particle_objects_scanned"] = observed;
                if (!complete)
                {
                    report["complete"] = false;
                    if ((string)report["status"] == "passed")
                    {
                        report["status"] = "incomplete";
                        report["further_fixes_required"] = JValue.CreateNull();
                    }
                }
                return report;
            }
            catch (Exception)
            {
                return PostEditVerification.Unavailable("saved_prefab_stage", "saved_state_readback_failed");
            }
        }

        private static object SavePrefabStage(JObject parameters)
        {
            try
            {
                var prefabStage = PrefabStageUtility.GetCurrentPrefabStage();
                string pathError = ValidateExpectedStagePath(parameters, prefabStage);
                if (pathError != null)
                    return new ErrorResponse(pathError);
                if (prefabStage == null)
                {
                    return new ErrorResponse("Not currently in prefab editing mode. Open a prefab stage first with open_prefab_stage.");
                }

                if (!TrySavePrefabStage(prefabStage, out string prefabPath, out string errorMessage, out var materialPaths))
                {
                    return new ErrorResponse(errorMessage);
                }

                return new SuccessResponse(
                    $"Saved prefab stage changes for '{prefabPath}'.",
                    new
                    {
                        prefabPath,
                        saved = true,
                        materialPaths,
                        materialsPersisted = materialPaths.Count,
                        stage_dirty = prefabStage.scene.isDirty,
                        verification = SavedStageVerification(prefabPath),
                    }
                );
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Error saving prefab stage: {e.Message}");
            }
        }

        private static object ClosePrefabStage(JObject parameters, bool saveBeforeClose = false)
        {
            try
            {
                var prefabStage = PrefabStageUtility.GetCurrentPrefabStage();
                string pathError = ValidateExpectedStagePath(parameters, prefabStage);
                if (pathError != null)
                    return new ErrorResponse(pathError);
                if (prefabStage == null)
                {
                    return new SuccessResponse("Not currently in prefab editing mode.");
                }

                var materialPaths = new List<string>();
                if (saveBeforeClose)
                {
                    if (!TrySavePrefabStage(prefabStage, out _, out string errorMessage, out materialPaths))
                    {
                        return new ErrorResponse(errorMessage);
                    }
                }

                string prefabPath = prefabStage.assetPath;
                StageUtility.GoToMainStage();
                SynchronizeStageInspectors();
                if (PrefabStageUtility.GetCurrentPrefabStage() != null)
                {
                    return new ErrorResponse($"Failed to exit prefab stage for '{prefabPath}'. The stage switch was cancelled or unsuccessful.");
                }
                return new SuccessResponse(
                    $"Exited prefab stage for '{prefabPath}'.",
                    new
                    {
                        prefabPath,
                        materialPaths,
                        materialsPersisted = materialPaths.Count,
                        verification = saveBeforeClose ? SavedStageVerification(prefabPath) : null,
                    }
                );
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Error closing prefab stage: {e.Message}");
            }
        }

        private static bool TrySavePrefabStage(PrefabStage prefabStage, out string prefabPath, out string errorMessage, out List<string> materialPaths)
        {
            prefabPath = prefabStage.assetPath;
            materialPaths = new List<string>();
            errorMessage = null;

            if (prefabStage.prefabContentsRoot == null)
            {
                errorMessage = $"Failed to save prefab stage for '{prefabPath}'. The prefab contents root is missing.";
                return false;
            }

            prefabPath = AssetPathUtility.GetContainedAssetPath(prefabPath);
            var root = prefabStage.prefabContentsRoot;
            ValidateRuntimeMaterialPaths(root, prefabPath);
            using var folders = new AssetFolderScope();
            using var materials = new RuntimeMaterialTransaction();
            bool attempted = false,
                saved = false;
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            try
            {
                var persisted = PersistRuntimeMaterials(root, prefabPath, folders, materials);
                if (PrefabStageUtility.GetCurrentPrefabStage() != prefabStage || prefabStage.prefabContentsRoot != root || prefabStage.assetPath != prefabPath)
                    throw new InvalidOperationException("The prefab stage changed during material preparation.");
                Undo.FlushUndoRecordObjects();
                materials.CheckCreated();
                attempted = true;
                PrefabUtility.SaveAsPrefabAsset(root, prefabPath, out saved);
                if (!saved)
                {
                    errorMessage = $"Failed to save prefab stage for '{prefabPath}'. The file may be read-only or the disk may be full.";
                    return false;
                }
                materials.Commit();
                folders.Complete();
                materialPaths = persisted.paths;
            }
            finally
            {
                try
                {
                    Undo.FlushUndoRecordObjects();
                    if (saved)
                        Undo.CollapseUndoOperations(group);
                    else
                        Undo.RevertAllDownToGroup(group);
                    Undo.IncrementCurrentGroup();
                }
                finally
                {
                    if (attempted && !saved)
                        materials.RetainSavedDependencies(prefabPath);
                }
            }
            prefabStage.ClearDirtiness();
            return true;
        }

        #endregion
    }
}

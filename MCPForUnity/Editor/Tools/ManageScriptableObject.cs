using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Services.Transport;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Tools
{
    /// <summary>
    /// Single tool for ScriptableObject workflows:
    /// - action=create: create a ScriptableObject asset (and optionally apply patches)
    /// - action=modify: apply serialized property patches to an existing asset
    ///
    /// Patching is performed via SerializedObject/SerializedProperty paths (Unity-native), not reflection.
    /// </summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    [McpForUnityTool("manage_scriptable_object", AutoRegister = false, Group = "scripting_ext")]
    public static class ManageScriptableObject
    {
        private const string CodeCompilingOrReloading = "compiling_or_reloading";
        private const string CodeInvalidParams = "invalid_params";
        private const string CodeTypeNotFound = "type_not_found";
        private const string CodeInvalidFolderPath = "invalid_folder_path";
        private const string CodeTargetNotFound = "target_not_found";
        private const string CodeAssetCreateFailed = "asset_create_failed";

        // Narrow failure seam for native replacement regression tests.
        internal static Action<string> BeforeReplacementOperation;

        // Growth limits do not prevent edits/shrinks of pre-existing larger arrays.
        private const int MaxArrayGrowthSize = 1_048_576;
        private const long MaxRequestArrayGrowth = 2_097_152;
        private const long MaxGrowthInspectionWork = 4_194_304;
        private const long MaxRequestCopiedCharacters = 33_554_432; // 64 MiB of UTF-16 character payload.

        private static readonly HashSet<string> ValidActions = new(StringComparer.OrdinalIgnoreCase)
        {
            // NOTE: Action strings are normalized by NormalizeAction() (lowercased, '_'/'-' removed),
            // so we only need the canonical normalized forms here.
            "create",
            "createso",
            "modify",
            "modifyso",
        };

        public static object HandleCommand(JObject @params)
        {
            if (@params == null)
            {
                return new ErrorResponse(CodeInvalidParams);
            }

            if (EditorStateCache.GetActualIsCompiling() || EditorApplication.isUpdating)
            {
                // Unity is transient; treat as retryable on the client side.
                return new ErrorResponse(CodeCompilingOrReloading, new { hint = "retry" });
            }

            // Allow JSON-string parameters for objects/arrays.
            JsonUtil.CoerceJsonStringParameter(@params, "target");
            CoerceJsonStringArrayParameter(@params, "patches");

            string actionRaw = @params["action"]?.ToString();
            if (string.IsNullOrWhiteSpace(actionRaw))
            {
                return new ErrorResponse(CodeInvalidParams, new { message = "'action' is required.", validActions = ValidActions.ToArray() });
            }

            string action = NormalizeAction(actionRaw);
            if (!ValidActions.Contains(action))
            {
                return new ErrorResponse(CodeInvalidParams, new { message = $"Unknown action: '{actionRaw}'.", validActions = ValidActions.ToArray() });
            }

            if (IsCreateAction(action))
            {
                try
                {
                    // Reject either positive alias, including a shadowed one, before any asset work.
                    bool camelDryRun = ParamCoercion.CoerceBool(@params["dryRun"], false);
                    bool snakeDryRun = ParamCoercion.CoerceBool(@params["dry_run"], false);
                    if (camelDryRun || snakeDryRun)
                        return new ErrorResponse(CodeInvalidParams, new { message = "dry_run is supported only for modify." });
                }
                catch (ArgumentException error)
                {
                    return new ErrorResponse(CodeInvalidParams, new { message = error.Message });
                }
                return HandleCreate(@params);
            }

            return HandleModify(@params);
        }

        private static object HandleCreate(JObject @params)
        {
            var patchesToken = @params["patches"];
            if (patchesToken != null && patchesToken.Type != JTokenType.Null && patchesToken is not JArray)
            {
                return new ErrorResponse(CodeInvalidParams, new { message = "'patches' must be an array." });
            }
            if (patchesToken is JArray createPatches)
            {
                for (int i = 0; i < createPatches.Count; i++)
                {
                    if (createPatches[i] is not JObject patch)
                        return new ErrorResponse(CodeInvalidParams, new { message = $"Patch at index {i} must be an object." });
                    string op = patch["op"]?.ToString()?.Trim();
                    if (
                        !string.IsNullOrEmpty(op)
                        && !string.Equals(op, "set", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(op, "array_resize", StringComparison.OrdinalIgnoreCase)
                    )
                        return new ErrorResponse(CodeInvalidParams, new { message = $"Unknown patch operation: '{op}'." });
                    if (
                        (string.IsNullOrEmpty(op) || string.Equals(op, "set", StringComparison.OrdinalIgnoreCase))
                        && patch["value"] == null
                        && patch["ref"] == null
                    )
                        return new ErrorResponse(CodeInvalidParams, new { message = $"Patch at index {i} requires 'value' or 'ref'." });
                    if (
                        string.Equals(op, "array_resize", StringComparison.OrdinalIgnoreCase)
                        && (patch["value"] == null || patch["value"].Type == JTokenType.Null)
                    )
                        return new ErrorResponse(CodeInvalidParams, new { message = $"Patch at index {i} requires integer 'value'." });
                }
            }
            var typeNameToken = @params["typeName"] ?? @params["type_name"];
            var folderPathToken = @params["folderPath"] ?? @params["folder_path"];
            var assetNameToken = @params["assetName"] ?? @params["asset_name"];
            string typeName = typeNameToken?.ToString();
            string folderPath = folderPathToken?.ToString();
            string assetName = assetNameToken?.ToString();
            bool overwrite = @params["overwrite"]?.ReadScalar<bool?>() ?? false;

            if (typeNameToken != null && typeNameToken.Type != JTokenType.Null && typeNameToken.Type != JTokenType.String)
            {
                return new ErrorResponse(CodeInvalidParams, new { message = "'typeName' must be a string." });
            }

            if (string.IsNullOrWhiteSpace(typeName))
            {
                return new ErrorResponse(CodeInvalidParams, new { message = "'typeName' is required." });
            }

            if (folderPathToken != null && folderPathToken.Type != JTokenType.Null && folderPathToken.Type != JTokenType.String)
            {
                return new ErrorResponse(CodeInvalidParams, new { message = "'folderPath' must be a string." });
            }

            if (string.IsNullOrWhiteSpace(folderPath))
            {
                return new ErrorResponse(CodeInvalidParams, new { message = "'folderPath' is required." });
            }

            if (assetNameToken != null && assetNameToken.Type != JTokenType.Null && assetNameToken.Type != JTokenType.String)
            {
                return new ErrorResponse(CodeInvalidParams, new { message = "'assetName' must be a string." });
            }

            if (string.IsNullOrWhiteSpace(assetName))
            {
                return new ErrorResponse(CodeInvalidParams, new { message = "'assetName' is required." });
            }

            if (assetName.Contains("/") || assetName.Contains("\\"))
            {
                return new ErrorResponse(CodeInvalidParams, new { message = "'assetName' must not contain path separators." });
            }

            if (!TryNormalizeFolderPath(folderPath, out var normalizedFolder, out var folderNormalizeError))
            {
                return new ErrorResponse(CodeInvalidFolderPath, new { message = folderNormalizeError, folderPath });
            }

            string fileName = assetName.EndsWith(".asset", StringComparison.OrdinalIgnoreCase) ? assetName : assetName + ".asset";
            string desiredPath;
            try
            {
                normalizedFolder = AssetPathUtility.GetContainedAssetPath(normalizedFolder);
                desiredPath = AssetPathUtility.GetContainedAssetPath($"{normalizedFolder}/{fileName}");
            }
            catch (Exception ex)
            {
                return new ErrorResponse(CodeInvalidFolderPath, new { message = ex.Message, folderPath });
            }

            var resolvedType = ResolveType(typeName);
            if (
                resolvedType == null
                || !typeof(ScriptableObject).IsAssignableFrom(resolvedType)
                || resolvedType.IsAbstract
                || resolvedType.ContainsGenericParameters
            )
            {
                return new ErrorResponse(CodeTypeNotFound, new { message = $"ScriptableObject type not found: '{typeName}'", typeName });
            }

            string finalPath = desiredPath;

            try
            {
                finalPath = AssetPathUtility.GetContainedAssetPath(finalPath);
            }
            catch (Exception ex)
            {
                return new ErrorResponse(CodeAssetCreateFailed, new { message = ex.Message, path = finalPath });
            }

            if (patchesToken is JArray sizePatches)
            {
                foreach (JObject patch in sizePatches)
                {
                    string path = patch["propertyPath"]?.ToString() ?? patch["property_path"]?.ToString() ?? patch["path"]?.ToString();
                    if (string.IsNullOrWhiteSpace(path))
                        continue;
                    string op = patch["op"]?.ToString()?.Trim().ToLowerInvariant();
                    if (string.IsNullOrEmpty(op))
                        op = "set";
                    if (
                        (op == "array_resize" || (op == "set" && NormalizePropertyPath(path).EndsWith(".Array.size", StringComparison.Ordinal)))
                        && !TryReadArraySize(patch["value"], out _)
                    )
                        return new ErrorResponse(
                            CodeInvalidParams,
                            new { message = "Serialized array growth rejected: Array size must be a non-negative Int32 value." }
                        );
                }
            }

            ScriptableObject instance;
            try
            {
                instance = ScriptableObject.CreateInstance(resolvedType);
                if (instance == null)
                {
                    return new ErrorResponse(CodeAssetCreateFailed, new { message = "CreateInstance returned null.", typeName = resolvedType.FullName });
                }
            }
            catch (Exception ex)
            {
                return new ErrorResponse(CodeAssetCreateFailed, new { message = ex.Message, typeName = resolvedType.FullName });
            }

            if (patchesToken is JArray budgetPatches && !TryValidateArrayGrowth(instance, budgetPatches, out var growthError))
            {
                UnityEngine.Object.DestroyImmediate(instance);
                return new ErrorResponse(CodeInvalidParams, new { message = growthError });
            }
            using var folders = new AssetFolderScope();
            try
            {
                folders.EnsureFolder(normalizedFolder);
            }
            catch (Exception ex)
            {
                UnityEngine.Object.DestroyImmediate(instance);
                return new ErrorResponse(CodeInvalidFolderPath, new { message = ex.Message, folderPath = normalizedFolder });
            }

            // GUID-preserving overwrite logic
            bool isNewAsset = true;
            Func<string> checkBeforeSave = null;
            try
            {
                if (!overwrite)
                    finalPath = AssetPathUtility.GetContainedAssetPath(AssetDatabase.GenerateUniqueAssetPath(desiredPath));
                if (overwrite)
                {
                    var existingAsset = AssetDatabase.LoadMainAssetAtPath(finalPath) as ScriptableObject;
                    if (existingAsset == null && AssetPathUtility.IsAssetDestinationOccupied(finalPath))
                        throw new IOException($"'{finalPath}' does not have a ScriptableObject main asset.");
                    if (existingAsset != null && !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(existingAsset, out string _, out long _))
                        throw new IOException("The existing main asset has no stable identity.");
                    if (existingAsset != null && existingAsset.GetType() == resolvedType)
                    {
                        // Preserve GUID by overwriting existing asset data in-place
                        AssetPathUtility.GetFullAssetPath(finalPath);
                        if (AssetPathUtility.PendingAssetEdits(existingAsset) is string pending)
                            throw new InvalidOperationException(pending);
                        checkBeforeSave = AssetPathUtility.CheckBeforeSave(existingAsset);
                        EditorUtility.CopySerialized(instance, existingAsset);

                        // Fix for "Main Object Name does not match filename" warning:
                        // CopySerialized overwrites the name with the (empty) name of the new instance.
                        // We must restore the correct name to match the filename.
                        existingAsset.name = Path.GetFileNameWithoutExtension(finalPath);

                        UnityEngine.Object.DestroyImmediate(instance); // Destroy temporary instance
                        instance = existingAsset; // Proceed with patching the existing asset
                        isNewAsset = false;

                        // Mark dirty to ensure changes are picked up
                        EditorUtility.SetDirty(instance);
                    }
                    else if (existingAsset != null)
                    {
                        // A successful type change still replaces the GUID, but a failed replacement
                        // must retain the original asset, including its live unsaved state.
                        object result = ReplaceScriptableObject(instance, existingAsset, finalPath, patchesToken as JArray);
                        folders.Complete();
                        return result;
                    }
                }

                if (isNewAsset)
                {
                    // Ensure the new instance has the correct name before creating asset to avoid warnings
                    instance.name = Path.GetFileNameWithoutExtension(finalPath);
                    if (AssetPathUtility.IsAssetDestinationOccupied(finalPath))
                        throw new IOException($"The destination '{finalPath}' is already occupied.");
                    AssetDatabase.CreateAsset(instance, finalPath);
                    if (
                        !EditorUtility.IsPersistent(instance)
                        || !string.Equals(AssetDatabase.GetAssetPath(instance), finalPath, StringComparison.OrdinalIgnoreCase)
                    )
                        throw new IOException($"Unity could not create the asset at '{finalPath}'.");
                }
            }
            catch (Exception ex)
            {
                if (instance != null && !EditorUtility.IsPersistent(instance))
                    UnityEngine.Object.DestroyImmediate(instance);
                return new ErrorResponse(CodeAssetCreateFailed, new { message = ex.Message, path = finalPath });
            }

            checkBeforeSave ??= AssetPathUtility.CheckBeforeSave(instance);
            string guid = AssetDatabase.AssetPathToGUID(finalPath);
            object patchResults = null;
            var warnings = new List<string>();

            if (patchesToken is JArray patches && patches.Count > 0)
            {
                AssetPathUtility.GetFullAssetPath(finalPath);
                var patchApply = ApplyPatchesCore(instance, patches, saveAssets: false);
                patchResults = patchApply.results;
                warnings.AddRange(patchApply.warnings);
            }

            try
            {
                AssetPathUtility.GetFullAssetPath(finalPath);
                EditorUtility.SetDirty(instance);
                if (checkBeforeSave() is string conflict)
                    warnings.Add(conflict);
                else
                    AssetDatabase.SaveAssetIfDirty(instance);
            }
            catch (Exception exception)
            {
                warnings.Add("Asset was created but final persistence did not complete: " + exception.GetBaseException().Message);
            }

            var response = new SuccessResponse(
                "ScriptableObject created.",
                new
                {
                    guid,
                    path = finalPath,
                    typeNameResolved = resolvedType.FullName,
                    patchResults,
                    mode = "best_effort",
                    verification = PatchVerification(instance, patchesToken as JArray, patchResults, warnings),
                    warnings = warnings.Count > 0 ? warnings : null,
                }
            );
            folders.Complete();
            return response;
        }

        private static object ReplaceScriptableObject(ScriptableObject replacement, ScriptableObject original, string finalPath, JArray patches)
        {
            // Keep temporary paths independent of the caller's folder depth. A sibling backup
            // can exceed native/managed path limits even when the original path is readable.
            string temporaryRoot = $"Assets/__mcp_so_replacement_{Guid.NewGuid():N}";
            string stagePath = $"{temporaryRoot}/new/{Path.GetFileName(finalPath)}";
            string backupPath = $"{temporaryRoot}/original/{Path.GetFileName(finalPath)}";
            string originalGuid = AssetDatabase.AssetPathToGUID(finalPath, AssetPathToGUIDOptions.OnlyExistingAssets);
            string replacementGuid = null;
            bool stageCreationAttempted = false;
            var dirtyOriginalStates = new List<(UnityEngine.Object target, UnityEngine.Object snapshot)>();
            bool originalAtBackup = false;
            bool originalMoved = false;
            (string asset, string meta) savedOriginal = default,
                ownedOriginal = default,
                ownedReplacement = default;
            byte[] originalBytes = null;
            byte[] originalMeta = null;
            Action checkReplacement = null;
            Dictionary<UnityEngine.Object, int> originalEdits = null;
            void CaptureEdits(string path) =>
                originalEdits = AssetDatabase.LoadAllAssetsAtPath(path).Where(a => a != null).ToDictionary(a => a, a => EditorUtility.GetDirtyCount(a));
            void RequireEdits(string path)
            {
                var current = AssetDatabase.LoadAllAssetsAtPath(path).Where(a => a != null).ToArray();
                if (
                    originalEdits == null
                    || originalEdits.Count != current.Length
                    || current.Any(a => !originalEdits.TryGetValue(a, out int count) || EditorUtility.GetDirtyCount(a) != count)
                )
                    throw new IOException($"Original objects at '{path}' changed during replacement. Inspect the retained edits.");
            }
            Dictionary<UnityEngine.Object, string> originalValues = null;
            void AcceptMovedOriginal(string path)
            {
                // Unity can flush existing dirty values during a move. Do not adopt
                // an intervening save or live edit as part of the operation.
                originalEdits = null;
                var version = ReplacementVersion(path);
                var assets = AssetDatabase.LoadAllAssetsAtPath(path).Where(a => a != null).ToArray();
                bool MatchesOriginal() =>
                    assets.Length == originalValues.Count
                    && assets.All(a => a != null && originalValues.TryGetValue(a, out string before) && EditorJsonUtility.ToJson(a) == before);
                if (version.meta != savedOriginal.meta || !MatchesOriginal())
                    throw new IOException($"Original changed while moving to '{path}'. Inspect the retained asset.");
                if (version.asset != ownedOriginal.asset)
                {
                    if (dirtyOriginalStates.Count == 0 || assets.Any(EditorUtility.IsDirty))
                        throw new IOException($"Original was edited while moving to '{path}'. Inspect the retained asset.");
                    // A clean object can still cache an older value. Check the serialized
                    // move result independently before treating those bytes as ours.
                    AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
                    RequireReplacementVersion(path, version);
                    assets = AssetDatabase.LoadAllAssetsAtPath(path).Where(a => a != null).ToArray();
                    if (!MatchesOriginal() || assets.Any(EditorUtility.IsDirty))
                        throw new IOException($"Moved original at '{path}' differs from its pre-move values. Inspect the retained asset.");
                }
                ownedOriginal = version;
                CaptureEdits(path);
            }
            using var temporaryFolders = new AssetFolderScope();
            try
            {
                GetReplacementFullPath(finalPath);
                if (string.IsNullOrEmpty(originalGuid) || AssetDatabase.LoadMainAssetAtPath(finalPath) != original)
                    throw new IOException("The original asset changed before replacement began.");
                CaptureEdits(finalPath);
                foreach (var asset in AssetDatabase.LoadAllAssetsAtPath(finalPath).Where(asset => asset != null && EditorUtility.IsDirty(asset)))
                {
                    UnityEngine.Object snapshot =
                        asset is ScriptableObject ? ScriptableObject.CreateInstance(asset.GetType()) : UnityEngine.Object.Instantiate(asset);
                    dirtyOriginalStates.Add((asset, snapshot));
                    // Copy again even after Instantiate, so self/cross references point at the
                    // original objects rather than any references remapped by cloning.
                    EditorUtility.CopySerialized(asset, snapshot);
                }
                originalBytes = File.ReadAllBytes(GetReplacementFullPath(finalPath));
                originalMeta = File.ReadAllBytes(AssetPathUtility.GetFullAssetPath(finalPath + ".meta"));
                savedOriginal = ownedOriginal = (AtomicAssetFile.Digest(originalBytes), AtomicAssetFile.Digest(originalMeta));
                EnsureReplacementDestinationEmpty(temporaryRoot);
                temporaryFolders.EnsureParentDirectory(stagePath);
                temporaryFolders.EnsureParentDirectory(backupPath);
                EnsureReplacementDestinationEmpty(stagePath);
                replacement.name = Path.GetFileNameWithoutExtension(finalPath);
                BeforeReplacementOperation?.Invoke("create");
                EnsureReplacementDestinationEmpty(stagePath);
                stageCreationAttempted = true;
                BeforeReplacementOperation?.Invoke("create_partial");
                EnsureReplacementDestinationEmpty(stagePath);
                AssetDatabase.CreateAsset(replacement, stagePath);
                replacementGuid = AssetDatabase.AssetPathToGUID(stagePath, AssetPathToGUIDOptions.OnlyExistingAssets);
                if (!EditorUtility.IsPersistent(replacement) || AssetDatabase.GetAssetPath(replacement) != stagePath || string.IsNullOrEmpty(replacementGuid))
                    throw new IOException($"Unity could not create the replacement at '{stagePath}'.");
                ownedReplacement = ReplacementVersion(stagePath);
                replacement = SaveAndImportReplacement(replacement, stagePath, replacementGuid, "stage", ref ownedReplacement, ref checkReplacement);

                // Moving the original retains its loaded object and GUID. In particular, never save
                // all assets here: the original may have unsaved data that must survive rollback.
                RequireEdits(finalPath);
                RequireReplacementVersion(finalPath, savedOriginal);
                if (AssetDatabase.LoadMainAssetAtPath(finalPath) != original)
                    throw new IOException("The original main asset changed during staging.");
                originalValues = originalEdits.Keys.ToDictionary(a => a, a => EditorJsonUtility.ToJson(a));
                MoveReplacementAsset(finalPath, backupPath, originalGuid, () =>
                {
                    originalMoved = originalAtBackup = true;
                    BeforeReplacementOperation?.Invoke("original_moved");
                    AcceptMovedOriginal(backupPath);
                });
                checkReplacement();
                RequireReplacementVersion(stagePath, ownedReplacement);
                MoveReplacementAsset(stagePath, finalPath, replacementGuid, () => stageCreationAttempted = false);
                checkReplacement = null;
                RequireReplacementVersion(finalPath, ownedReplacement);
                object patchResults = null;
                var warnings = new List<string>();
                if (patches != null && patches.Count > 0)
                {
                    GetReplacementFullPath(finalPath);
                    var patchApply = ApplyPatchesCore(replacement, patches, saveAssets: false, excludedReferencePath: backupPath);
                    patchResults = patchApply.results;
                    warnings.AddRange(patchApply.warnings);
                }
                replacement = SaveAndImportReplacement(replacement, finalPath, replacementGuid, "final", ref ownedReplacement, ref checkReplacement);
                RequireEdits(backupPath);
                RequireReplacementVersion(backupPath, ownedOriginal);

                // This is the destructive commit, after every replacement operation has succeeded.
                // A cleanup failure must not falsely report that the validated replacement failed.
                try
                {
                    DeleteReplacementAsset(backupPath, originalGuid);
                }
                catch (Exception cleanupError)
                {
                    warnings.Add($"Replacement saved; original backup cleanup failed at '{backupPath}': {cleanupError.Message}");
                }
                return new SuccessResponse(
                    "ScriptableObject created.",
                    new
                    {
                        guid = replacementGuid,
                        path = finalPath,
                        typeNameResolved = replacement.GetType().FullName,
                        patchResults,
                        mode = "best_effort",
                        verification = PatchVerification(replacement, patches, patchResults, warnings),
                        warnings = warnings.Count > 0 ? warnings : null,
                    }
                );
            }
            catch (Exception error)
            {
                var rollbackErrors = new List<string>();
                bool originalRestored = false;
                string recoveryPath = null;
                try
                {
                    GetReplacementFullPath(finalPath);
                    string currentGuid = AssetDatabase.AssetPathToGUID(finalPath, AssetPathToGUIDOptions.OnlyExistingAssets);
                    if (originalAtBackup)
                        RequireEdits(backupPath);
                    if (!string.IsNullOrEmpty(replacementGuid) && currentGuid == replacementGuid)
                    {
                        checkReplacement?.Invoke();
                        RequireReplacementVersion(finalPath, ownedReplacement);
                        DeleteReplacementAsset(finalPath, replacementGuid);
                    }
                    if (originalAtBackup || ReplacementFileHasGuid(backupPath, originalGuid))
                    {
                        originalAtBackup = true;
                        BeforeReplacementOperation?.Invoke("rollback_restore");
                        RequireEdits(backupPath);
                        RequireReplacementVersion(backupPath, ownedOriginal);
                        MoveReplacementAsset(backupPath, finalPath, originalGuid, () =>
                        {
                            originalAtBackup = false;
                            AcceptMovedOriginal(finalPath);
                        });
                    }
                    originalRestored =
                        AssetDatabase.AssetPathToGUID(finalPath, AssetPathToGUIDOptions.OnlyExistingAssets) == originalGuid
                        && original != null
                        && AssetDatabase.LoadMainAssetAtPath(finalPath) == original;
                    if (!originalMoved && originalBytes != null && originalMeta != null)
                        RequireReplacementVersion(finalPath, savedOriginal);
                    if (!originalRestored)
                        throw new IOException("The original asset could not be restored to its original path.");
                }
                catch (Exception rollbackError)
                {
                    originalRestored = false;
                    rollbackErrors.Add(rollbackError.Message);
                    // Keep the original backup and its meta file available for manual recovery.
                    recoveryPath = originalAtBackup ? backupPath : finalPath;
                }
                if (stageCreationAttempted)
                {
                    try
                    {
                        // CreateAsset can register the candidate and then throw from a callback.
                        if (string.IsNullOrEmpty(replacementGuid) && replacement != null && AssetDatabase.GetAssetPath(replacement) == stagePath)
                            replacementGuid = AssetDatabase.AssetPathToGUID(stagePath, AssetPathToGUIDOptions.OnlyExistingAssets);
                        if (ownedReplacement.asset != null)
                        {
                            checkReplacement?.Invoke();
                            RequireReplacementVersion(stagePath, ownedReplacement);
                        }
                        DeleteReplacementAsset(stagePath, replacementGuid, allowUnregistered: true);
                    }
                    catch (Exception cleanupError)
                    {
                        rollbackErrors.Add($"Replacement cleanup at '{stagePath}' failed: {cleanupError.Message}");
                    }
                }
                // MoveAsset can serialize dirty data and clear dirty flags. Restore the saved
                // bytes independently of the live unsaved values, even if the backup must remain.
                bool restoreDirty = false;
                if (originalMoved && originalBytes != null && originalMeta != null)
                {
                    try
                    {
                        string retainedPath = originalAtBackup ? backupPath : finalPath;
                        string fullPath = GetReplacementFullPath(retainedPath);
                        RequireEdits(retainedPath);
                        RequireReplacementVersion(retainedPath, ownedOriginal);
                        if (!ReplacementFileHasGuid(retainedPath, originalGuid) || ownedOriginal.meta != savedOriginal.meta)
                            throw new IOException($"Original metadata changed at '{retainedPath}'.");
                        if (ownedOriginal.asset != savedOriginal.asset)
                            AtomicAssetFile.Replace(fullPath, originalBytes, ownedOriginal.asset, () => RequireReplacementVersion(retainedPath, ownedOriginal));
                        AssetDatabase.ImportAsset(retainedPath, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
                        RequireReplacementVersion(retainedPath, savedOriginal);
                        restoreDirty = true;
                        if (!ReplacementFileHasGuid(retainedPath, originalGuid) || !File.ReadAllBytes(fullPath).SequenceEqual(originalBytes))
                            throw new IOException($"Original saved bytes were not retained at '{retainedPath}'.");
                        if (original == null || AssetDatabase.LoadMainAssetAtPath(retainedPath) != original)
                            throw new IOException("Importing the original did not retain its loaded object identity.");
                    }
                    catch (Exception restoreError)
                    {
                        originalRestored = false;
                        rollbackErrors.Add($"Restoring original saved bytes failed: {restoreError.Message}");
                    }
                }
                if (restoreDirty)
                    foreach (var state in dirtyOriginalStates)
                    {
                        try
                        {
                            if (state.target == null)
                                throw new IOException("An original dirty object was lost during rollback.");
                            EditorUtility.CopySerialized(state.snapshot, state.target);
                            EditorUtility.SetDirty(state.target);
                        }
                        catch (Exception stateError)
                        {
                            originalRestored = false;
                            rollbackErrors.Add($"Restoring original unsaved data failed: {stateError.Message}");
                        }
                    }
                return new ErrorResponse(
                    CodeAssetCreateFailed,
                    new
                    {
                        message = error.Message,
                        path = finalPath,
                        originalRestored,
                        recoveryPath,
                        rollbackError = rollbackErrors.Count > 0 ? string.Join(" ", rollbackErrors) : null,
                    }
                );
            }
            finally
            {
                foreach (var state in dirtyOriginalStates)
                    if (state.snapshot != null)
                        UnityEngine.Object.DestroyImmediate(state.snapshot);
                if (replacement != null && !EditorUtility.IsPersistent(replacement))
                    UnityEngine.Object.DestroyImmediate(replacement);
            }
        }

        private static bool ReplacementFileHasGuid(string path, string guid)
        {
            string fullPath = GetReplacementFullPath(path);
            return File.Exists(fullPath)
                && File.Exists(fullPath + ".meta")
                && Regex.IsMatch(File.ReadAllText(fullPath + ".meta"), @"(?m)^guid: *" + Regex.Escape(guid) + @"\r?$");
        }

        private static (string asset, string meta) ReplacementVersion(string path)
        {
            string fullPath = GetReplacementFullPath(path);
            return (AtomicAssetFile.DigestFile(fullPath), AtomicAssetFile.DigestFile(fullPath + ".meta"));
        }

        private static void RequireReplacementVersion(string path, (string asset, string meta) owned)
        {
            if (ReplacementVersion(path) != owned)
                throw new IOException($"Concurrent asset or metadata change at '{path}'. Inspect retained files before retrying.");
        }

        private static ScriptableObject SaveAndImportReplacement(
            ScriptableObject asset,
            string path,
            string guid,
            string phase,
            ref (string asset, string meta) owned,
            ref Action checkReplacement
        )
        {
            Type type = asset.GetType();
            var checkBeforeSave = AssetPathUtility.CheckBeforeSave(asset);
            EditorUtility.SetDirty(asset);
            Action GuardEdits()
            {
                int count = EditorUtility.GetDirtyCount(asset);
                return () =>
                {
                    if (asset == null || EditorUtility.GetDirtyCount(asset) != count || checkBeforeSave() != null)
                        throw new IOException($"Replacement '{path}' has unowned changes. Inspect it before retrying.");
                };
            }
            checkReplacement = GuardEdits();
            BeforeReplacementOperation?.Invoke(phase + "_save");
            checkReplacement();
            RequireReplacementVersion(path, owned);
            // Only this branch uses targeted saving, which does not invoke OnWillSaveAssets.
            // Saving the original backup or unrelated dirty assets would make rollback lossy.
            if (checkBeforeSave() is string conflict)
                throw new IOException(conflict);
            AssetDatabase.SaveAssetIfDirty(asset);
            owned = ReplacementVersion(path);
            if (EditorUtility.IsDirty(asset))
                throw new IOException($"Unity did not save the replacement at '{path}'.");
            checkReplacement = GuardEdits();
            BeforeReplacementOperation?.Invoke(phase + "_import");
            checkReplacement();
            RequireReplacementVersion(path, owned);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
            checkReplacement();
            RequireReplacementVersion(path, owned);
            var imported = AssetDatabase.LoadMainAssetAtPath(path) as ScriptableObject;
            if (imported == null || imported.GetType() != type || AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets) != guid)
                throw new IOException($"Unity could not import the replacement at '{path}'.");
            return imported;
        }

        private static string GetReplacementFullPath(string path)
        {
            // AssetDatabase operations touch both paths; neither may traverse a link or junction.
            string fullPath = AssetPathUtility.GetFullAssetPath(path);
            AssetPathUtility.GetFullAssetPath(path + ".meta");
            return fullPath;
        }

        private static void EnsureReplacementDestinationEmpty(string path)
        {
            string fullPath = GetReplacementFullPath(path);
            if (
                File.Exists(fullPath)
                || Directory.Exists(fullPath)
                || File.Exists(fullPath + ".meta")
                || Directory.Exists(fullPath + ".meta")
                || !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets))
            )
                throw new IOException($"The replacement destination '{path}' is already occupied.");
        }

        private static void MoveReplacementAsset(string source, string destination, string expectedGuid, Action moved = null)
        {
            GetReplacementFullPath(source);
            EnsureReplacementDestinationEmpty(destination);
            if (AssetDatabase.AssetPathToGUID(source, AssetPathToGUIDOptions.OnlyExistingAssets) != expectedGuid)
                throw new IOException($"The asset at '{source}' changed during replacement.");
            string error = AssetDatabase.MoveAsset(source, destination);
            if (!string.IsNullOrEmpty(error))
                throw new IOException(error);
            moved?.Invoke();
            if (AssetDatabase.AssetPathToGUID(destination, AssetPathToGUIDOptions.OnlyExistingAssets) != expectedGuid)
                throw new IOException($"Unity did not move the expected asset to '{destination}'.");
        }

        private static void DeleteReplacementAsset(string path, string expectedGuid, bool allowUnregistered = false)
        {
            string fullPath = GetReplacementFullPath(path);
            string currentGuid = AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets);
            if (string.IsNullOrEmpty(currentGuid) && !File.Exists(fullPath) && !File.Exists(fullPath + ".meta"))
                return;
            if (!string.IsNullOrEmpty(currentGuid) && currentGuid != expectedGuid)
                throw new IOException($"The asset at '{path}' changed during replacement cleanup.");
            if (!string.IsNullOrEmpty(currentGuid))
            {
                if (!AssetDatabase.DeleteAsset(path))
                    throw new IOException($"Unity could not delete the asset at '{path}'.");
            }
            else
            {
                // Only our unique staging path owns partial files from a failed CreateAsset.
                if (!allowUnregistered)
                    throw new IOException($"The asset at '{path}' is no longer registered; its files were retained.");
                File.Delete(GetReplacementFullPath(path));
                File.Delete(AssetPathUtility.GetFullAssetPath(path + ".meta"));
            }
            if (File.Exists(GetReplacementFullPath(path)) || File.Exists(AssetPathUtility.GetFullAssetPath(path + ".meta")))
                throw new IOException($"Replacement cleanup left files at '{path}'.");
        }

        private static object HandleModify(JObject @params)
        {
            bool dryRun = @params["dryRun"]?.ReadScalar<bool?>() ?? @params["dry_run"]?.ReadScalar<bool?>() ?? false;
            if (!TryResolveTarget(@params["target"], !dryRun, out var target, out var targetPath, out var targetGuid, out var err))
            {
                return err;
            }

            var patchesToken = @params["patches"];
            if (patchesToken == null || patchesToken.Type == JTokenType.Null)
            {
                return new ErrorResponse(
                    CodeInvalidParams,
                    new
                    {
                        message = "'patches' is required.",
                        targetPath,
                        targetGuid,
                    }
                );
            }

            if (patchesToken is not JArray patches)
            {
                return new ErrorResponse(
                    CodeInvalidParams,
                    new
                    {
                        message = "'patches' must be an array.",
                        targetPath,
                        targetGuid,
                    }
                );
            }

            if (!TryValidateArrayGrowth(target, patches, out var growthError))
                return new ErrorResponse(
                    CodeInvalidParams,
                    new
                    {
                        message = growthError,
                        targetPath,
                        targetGuid,
                    }
                );

            // Phase 5: Dry-run mode - validate patches without applying

            if (dryRun)
            {
                var validationResults = ValidatePatches(target, patches);
                return new SuccessResponse(
                    "Dry-run validation complete.",
                    new
                    {
                        targetGuid,
                        targetPath,
                        targetTypeName = target.GetType().FullName,
                        dryRun = true,
                        valid = validationResults.All(r => r.Value<bool>("ok")),
                        validationResults,
                    }
                );
            }

            try
            {
                AssetPathUtility.GetFullAssetPath(targetPath);
            }
            catch (Exception ex)
            {
                return new ErrorResponse(
                    CodeInvalidParams,
                    new
                    {
                        message = ex.Message,
                        targetPath,
                        targetGuid,
                    }
                );
            }
            var (results, warnings) = ApplyPatches(target, patches);

            return new SuccessResponse(
                "Serialized properties patched.",
                new
                {
                    targetGuid,
                    targetPath,
                    targetTypeName = target.GetType().FullName,
                    results,
                    mode = "best_effort",
                    verification = PatchVerification(target, patches, results, warnings),
                    warnings = warnings.Count > 0 ? warnings : null,
                }
            );
        }

        private static bool TryReadArraySize(JToken token, out int size)
        {
            size = -1;
            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Boolean)
                return false;
            try
            {
                long value = token.ReadScalar<long>();
                if (value < 0 || value > int.MaxValue)
                    return false;
                size = (int)value;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void CheckArraySizeChange(int oldSize, int newSize)
        {
            if (newSize < 0 || (newSize > oldSize && newSize > MaxArrayGrowthSize))
                throw new InvalidOperationException($"Array growth exceeds {MaxArrayGrowthSize} elements.");
        }

        private static bool TryValidateArrayGrowth(UnityEngine.Object target, JArray patches, out string error)
        {
            try
            {
                using var serialized = new SerializedObject(target);
                serialized.Update();
                var plan = new ArrayGrowthPlan(serialized);
                foreach (var token in patches)
                {
                    plan.Inspect();
                    if (token is not JObject patch)
                        continue;
                    string path = patch["propertyPath"]?.ToString() ?? patch["property_path"]?.ToString() ?? patch["path"]?.ToString();
                    if (string.IsNullOrWhiteSpace(path))
                        continue;
                    path = NormalizePropertyPath(path);
                    string op = patch["op"]?.ToString()?.Trim().ToLowerInvariant();
                    if (string.IsNullOrEmpty(op))
                        op = "set";
                    if (op == "array_resize" || (op == "set" && path.EndsWith(".Array.size", StringComparison.Ordinal)))
                    {
                        if (!TryReadArraySize(patch["value"], out int size))
                            throw new InvalidOperationException("Array size must be a non-negative Int32 value.");
                        plan.Resize(
                            path.EndsWith(".Array.size", StringComparison.Ordinal) ? path.Substring(0, path.Length - ".Array.size".Length) : path,
                            size
                        );
                    }
                    else if (op == "set" && (patch["value"] != null || patch["ref"] != null))
                    {
                        plan.EnsureIndices(path);
                        if (patch["value"] != null)
                            plan.Map(path, patch["value"], 0);
                    }
                }
                error = null;
                return true;
            }
            catch (Exception ex)
            {
                error = "Serialized array growth rejected: " + ex.Message;
                return false;
            }
        }

        // A read-only size model: no arraySize/intValue setters, Apply, clone or asset writes.
        // Resizes never refund work; aliases model elements appended from an existing prototype.
        private sealed class ArrayGrowthPlan
        {
            private readonly SerializedObject _serialized;
            private readonly Dictionary<string, int> _sizes = new(StringComparer.Ordinal);
            private readonly Dictionary<string, int> _peakSizes = new(StringComparer.Ordinal);
            private readonly Dictionary<string, int> _strings = new(StringComparer.Ordinal);
            private readonly Dictionary<string, int> _arrayPeaks = new(StringComparer.Ordinal);
            private readonly Dictionary<string, int> _stringPeaks = new(StringComparer.Ordinal);
            private readonly Dictionary<string, List<(int start, int end, string source)>> _copies = new(StringComparer.Ordinal);
            private long _growth;
            private long _work;
            private long _characters;

            private static string Shape(string path) => Regex.Replace(path, @"\.Array\.data\[\d+\]", ".Array.data[*]");

            public ArrayGrowthPlan(SerializedObject serialized)
            {
                _serialized = serialized;
            }

            public void Inspect()
            {
                if (++_work > MaxGrowthInspectionWork)
                    throw new InvalidOperationException($"Request inspection exceeds {MaxGrowthInspectionWork} serialized nodes.");
            }

            private SerializedProperty Resolve(string path, int depth = 0)
            {
                if (depth > 20)
                    throw new InvalidOperationException("Array nesting exceeds 20 levels.");
                foreach (Match match in Regex.Matches(path, @"\.Array\.data\[(\d+)\]"))
                {
                    Inspect();
                    if (!int.TryParse(match.Groups[1].Value, out int index) || index == int.MaxValue)
                        throw new InvalidOperationException("Array index is outside the supported Int32 range.");
                    string arrayPath = path.Substring(0, match.Index);
                    if (_copies.TryGetValue(arrayPath, out var copies))
                    {
                        var copy = copies.LastOrDefault(c => index >= c.start && index < c.end);
                        if (copy.source != null)
                        {
                            string suffix = path.Substring(match.Index + match.Length);
                            return Resolve(copy.source + suffix, depth + 1);
                        }
                    }
                }
                return _serialized.FindProperty(path);
            }

            private int Size(string path)
            {
                if (_sizes.TryGetValue(path, out int size))
                    return size;
                using var resolved = Resolve(path);
                return SizeFromResolved(path, resolved);
            }

            private int SizeFromResolved(string path, SerializedProperty resolved)
            {
                if (_sizes.TryGetValue(path, out int size))
                    return size;
                // Appended elements have unspecified content. Budget subsequent writes as if
                // their nested arrays were empty, rather than crediting guessed copied sizes.
                return resolved == null || resolved.propertyPath != path ? 0
                    : resolved.isArray ? resolved.arraySize
                    : 0;
            }

            public void EnsureIndices(string path)
            {
                foreach (Match match in Regex.Matches(path, @"\.Array\.data\[(\d+)\]"))
                {
                    if (!int.TryParse(match.Groups[1].Value, out int index) || index == int.MaxValue)
                        throw new InvalidOperationException("Array index is outside the supported Int32 range.");
                    string arrayPath = path.Substring(0, match.Index);
                    if (index >= Size(arrayPath))
                        Resize(arrayPath, checked(index + 1));
                }
            }

            public void Resize(string path, int size)
            {
                Inspect();
                using var property = Resolve(path);
                if (property != null && (!property.isArray || property.propertyType == SerializedPropertyType.String))
                    return;
                int oldSize = SizeFromResolved(path, property);
                if (size > oldSize)
                {
                    if (size > MaxArrayGrowthSize)
                        throw new InvalidOperationException($"Growing '{path}' exceeds {MaxArrayGrowthSize} elements.");
                    long characters = 0;
                    long cost = TypeCost(ElementType(TypeAt(path)), 0);
                    if (oldSize > 0)
                    {
                        // Unity leaves appended content unspecified. Use the most expensive
                        // retained prototype, not an assumption that only the last is copied.
                        int retained = Math.Min(oldSize, property?.arraySize ?? 0);
                        using var sample = retained == 0 ? null : property.GetArrayElementAtIndex(0);
                        bool compound =
                            sample == null
                            || sample.isArray
                            || sample.propertyType == SerializedPropertyType.Generic
                            || sample.propertyType == SerializedPropertyType.ManagedReference
                            || sample.propertyType == SerializedPropertyType.String;
                        if (compound)
                        {
                            for (int i = 0; i < retained; i++)
                            {
                                long candidateCharacters = 0;
                                long candidateCost = ElementCost(path + $".Array.data[{i}]", 0, ref candidateCharacters);
                                cost = Math.Max(cost, candidateCost);
                                characters = Math.Max(characters, candidateCharacters);
                                if (cost > MaxRequestArrayGrowth || characters > MaxRequestCopiedCharacters)
                                    throw new InvalidOperationException("Copied element exceeds the request growth budget.");
                            }
                            long plannedCharacters = 0;
                            cost = Math.Max(cost, ElementCost(path + $".Array.data[{oldSize - 1}]", 0, ref plannedCharacters));
                            characters = Math.Max(characters, plannedCharacters);
                        }
                    }
                    long added = checked((long)(size - oldSize) * cost);
                    _growth = checked(_growth + added);
                    _characters = checked(_characters + checked((long)(size - oldSize) * characters));
                    if (_growth > MaxRequestArrayGrowth)
                        throw new InvalidOperationException($"Request exceeds {MaxRequestArrayGrowth} added serialized elements/fields.");
                    if (_characters > MaxRequestCopiedCharacters)
                        throw new InvalidOperationException($"Request exceeds {MaxRequestCopiedCharacters} copied string characters.");
                    if (oldSize > 0)
                    {
                        if (!_copies.TryGetValue(path, out var copies))
                            _copies[path] = copies = new();
                        string source = path + $".Array.data[{oldSize - 1}]";
                        using var sourceProperty = Resolve(source);
                        source = sourceProperty?.propertyPath ?? source;
                        copies.Add((oldSize, size, source));
                    }
                }
                if (size < oldSize)
                {
                    if (_copies.TryGetValue(path, out var copies))
                    {
                        copies.RemoveAll(c => c.start >= size);
                        for (int i = 0; i < copies.Count; i++)
                            if (copies[i].end > size)
                                copies[i] = (copies[i].start, size, copies[i].source);
                    }
                    string prefix = path + ".Array.data[";
                    foreach (string child in _sizes.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
                    {
                        int end = child.IndexOf(']', prefix.Length);
                        if (end >= 0 && int.TryParse(child.Substring(prefix.Length, end - prefix.Length), out int index) && index >= size)
                            _sizes.Remove(child);
                    }
                }
                _sizes[path] = size;
                _peakSizes[path] = Math.Max(size, _peakSizes.TryGetValue(path, out int peak) ? peak : 0);
                string shape = Shape(path);
                _arrayPeaks[shape] = Math.Max(Math.Max(size, property?.arraySize ?? 0), _arrayPeaks.TryGetValue(shape, out int shapePeak) ? shapePeak : 0);
            }

            private long ElementCost(string path, int depth, ref long characters)
            {
                Inspect();
                if (depth > 20)
                    throw new InvalidOperationException("Array nesting exceeds 20 levels.");
                using var property = Resolve(path);
                string shape = Shape(path);
                if (property == null)
                {
                    if (_stringPeaks.TryGetValue(shape, out int newLength))
                        characters = checked(characters + newLength);
                    Type type = TypeAt(path);
                    if (ElementType(type) != null)
                    {
                        int newSize = _arrayPeaks.TryGetValue(shape, out int plannedSize) ? plannedSize : 0;
                        if (newSize == 0)
                            return 1;
                        long sampleCharacters = 0;
                        long sampleCost = ElementCost(path + $".Array.data[{newSize - 1}]", depth + 1, ref sampleCharacters);
                        characters = checked(characters + checked((long)newSize * sampleCharacters));
                        return checked(1 + checked((long)newSize * sampleCost));
                    }
                    if (type == null || type.IsPrimitive || type.IsEnum || type == typeof(string) || typeof(UnityEngine.Object).IsAssignableFrom(type))
                        return 1;
                    long newCost = 1;
                    foreach (var field in SerializedFields(type))
                        newCost = checked(newCost + ElementCost(path + "." + field.Name, depth + 1, ref characters));
                    return newCost;
                }
                long cost = 1;
                if (property.propertyType == SerializedPropertyType.String)
                {
                    int length = property.stringValue?.Length ?? 0;
                    if (_strings.TryGetValue(path, out int mappedLength))
                        length = Math.Max(length, mappedLength);
                    if (_stringPeaks.TryGetValue(shape, out int peakLength))
                        length = Math.Max(length, peakLength);
                    _stringPeaks[shape] = length;
                    characters = checked(characters + length);
                }
                if (property.isArray && property.propertyType != SerializedPropertyType.String)
                {
                    int size = Math.Max(SizeFromResolved(path, property), property.arraySize);
                    if (_peakSizes.TryGetValue(path, out int peak))
                        size = Math.Max(size, peak);
                    if (_arrayPeaks.TryGetValue(shape, out int shapePeak))
                        size = Math.Max(size, shapePeak);
                    _arrayPeaks[shape] = size;
                    if (size == 0)
                        return cost;
                    using var sample = property.arraySize == 0 ? null : property.GetArrayElementAtIndex(0);
                    if (
                        sample != null
                        && !sample.isArray
                        && sample.propertyType != SerializedPropertyType.Generic
                        && sample.propertyType != SerializedPropertyType.ManagedReference
                        && sample.propertyType != SerializedPropertyType.String
                    )
                        return checked(cost + size);
                    for (int i = 0; i < size; i++)
                    {
                        string elementPath = path + $".Array.data[{i}]";
                        if (i >= property.arraySize && property.arraySize > 0)
                            elementPath = path + $".Array.data[{property.arraySize - 1}]";
                        cost = checked(cost + ElementCost(elementPath, depth + 1, ref characters));
                        if (cost > MaxRequestArrayGrowth)
                            return cost;
                    }
                }
                else if (property.propertyType == SerializedPropertyType.Generic || property.propertyType == SerializedPropertyType.ManagedReference)
                {
                    using var child = property.Copy();
                    using var end = property.GetEndProperty();
                    bool next = child.Next(true);
                    while (next && !SerializedProperty.EqualContents(child, end))
                    {
                        string suffix = child.propertyPath.Substring(property.propertyPath.Length);
                        cost = checked(cost + ElementCost(path + suffix, depth + 1, ref characters));
                        if (cost > MaxRequestArrayGrowth)
                            return cost;
                        next = child.Next(false);
                    }
                }
                return cost;
            }

            private static Type ElementType(Type type) =>
                type?.IsArray == true ? type.GetElementType()
                : type?.IsGenericType == true && type.GetGenericTypeDefinition() == typeof(List<>) ? type.GetGenericArguments()[0]
                : null;

            private Type TypeAt(string path)
            {
                Type type = _serialized.targetObject.GetType();
                foreach (string segment in Regex.Replace(path, @"\.Array\.data\[\d+\]", ".[]").Split('.'))
                {
                    if (segment == "[]")
                    {
                        type = ElementType(type);
                        continue;
                    }
                    System.Reflection.FieldInfo field = null;
                    for (Type declaring = type; declaring != null && field == null; declaring = declaring.BaseType)
                        field = declaring.GetField(
                            segment,
                            System.Reflection.BindingFlags.Instance
                                | System.Reflection.BindingFlags.Public
                                | System.Reflection.BindingFlags.NonPublic
                                | System.Reflection.BindingFlags.DeclaredOnly
                        );
                    type = field?.FieldType;
                    if (type == null)
                        break;
                }
                return type;
            }

            private long TypeCost(Type type, int depth)
            {
                Inspect();
                if (depth > 20)
                    throw new InvalidOperationException("Serialized type nesting exceeds 20 levels.");
                if (
                    type == null
                    || type.IsPrimitive
                    || type.IsEnum
                    || type == typeof(string)
                    || typeof(UnityEngine.Object).IsAssignableFrom(type)
                    || ElementType(type) != null
                )
                    return 1;
                long cost = 1;
                foreach (var field in SerializedFields(type))
                {
                    cost = checked(cost + TypeCost(field.FieldType, depth + 1));
                    if (cost > MaxRequestArrayGrowth)
                        return cost;
                }
                return cost;
            }

            private IEnumerable<System.Reflection.FieldInfo> SerializedFields(Type type)
            {
                for (Type declaring = type; declaring != null && declaring != typeof(object); declaring = declaring.BaseType)
                    foreach (
                        var field in declaring.GetFields(
                            System.Reflection.BindingFlags.Instance
                                | System.Reflection.BindingFlags.Public
                                | System.Reflection.BindingFlags.NonPublic
                                | System.Reflection.BindingFlags.DeclaredOnly
                        )
                    )
                    {
                        Inspect();
                        if (field.IsStatic || field.IsDefined(typeof(NonSerializedAttribute), false))
                            continue;
                        if (field.IsPublic || field.IsDefined(typeof(SerializeField), true) || field.IsDefined(typeof(SerializeReference), true))
                            yield return field;
                    }
            }

            public void Map(string path, JToken value, int depth)
            {
                Inspect();
                if (depth > 20)
                    throw new InvalidOperationException("Patch nesting exceeds 20 levels.");
                if (path.EndsWith(".Array.size", StringComparison.Ordinal))
                {
                    if (!TryReadArraySize(value, out int size))
                        throw new InvalidOperationException("Array size must be a non-negative Int32 value.");
                    Resize(path.Substring(0, path.Length - ".Array.size".Length), size);
                    return;
                }
                using var property = Resolve(path);
                if (property?.propertyType == SerializedPropertyType.String || (property == null && TypeAt(path) == typeof(string)))
                {
                    _strings[path] = Math.Max(
                        value.Type == JTokenType.Null ? 0 : value.ToString().Length,
                        _strings.TryGetValue(path, out int prior) ? prior : 0
                    );
                    string shape = Shape(path);
                    _stringPeaks[shape] = Math.Max(_strings[path], _stringPeaks.TryGetValue(shape, out int peak) ? peak : 0);
                }
                if (value is JArray array && (property == null || (property.isArray && property.propertyType != SerializedPropertyType.String)))
                {
                    Resize(path, array.Count);
                    for (int i = 0; i < array.Count; i++)
                        Map(path + $".Array.data[{i}]", array[i], depth + 1);
                }
                else if (value is JObject obj && (property == null || (property.propertyType == SerializedPropertyType.Generic && !property.isArray)))
                {
                    foreach (var child in obj)
                        Map(path + "." + child.Key, child.Value, depth + 1);
                }
            }
        }

        /// <summary>
        /// Validates patches without applying them (for dry-run mode).
        /// Checks that property paths exist and that value types are compatible.
        /// </summary>
        private static List<JObject> ValidatePatches(UnityEngine.Object target, JArray patches)
        {
            using var accepted = new SerializedObject(target);
            using var trial = new SerializedObject(target);
            var editedRoots = new HashSet<string>(StringComparer.Ordinal);
            var results = new List<JObject>(patches.Count);
            for (int index = 0; index < patches.Count; index++)
            {
                var patch = patches[index] as JObject;
                string path = NormalizePropertyPath((patch?["propertyPath"] ?? patch?["property_path"] ?? patch?["path"])?.ToString()) ?? "";
                string op = (patch?["op"]?.ToString() ?? "set").Trim().ToLowerInvariant();
                if (op.Length == 0)
                    op = "set";
                var receipt = new JObject
                {
                    ["index"] = index,
                    ["propertyPath"] = path,
                    ["op"] = op,
                    ["ok"] = false,
                };
                results.Add(receipt);
                if (patch == null || string.IsNullOrWhiteSpace(path))
                {
                    receipt["message"] = patch == null ? $"Patch at index {index} must be an object." : "Missing required field: propertyPath";
                    continue;
                }

                // Each patch can change exactly one root field. Seed its trial with previously
                // accepted edits, then retain that field only if this row succeeds. Neither
                // serialized buffer is ever applied to the asset.
                string root = path.Split('.')[0];
                using var baseline = editedRoots.Contains(root) ? accepted.FindProperty(root) : null;
                void ResetTrial()
                {
                    trial.Update();
                    if (baseline != null)
                        trial.CopyFromSerializedProperty(baseline);
                }
                ResetTrial();
                bool retain = index + 1 < patches.Count;
                using var before = trial.FindProperty(path);
                if (op == "set" && before == null && path.Contains(".Array.data["))
                {
                    var projected = JObject.FromObject(PreviewIndexedSet(trial, patch, index, path, op));
                    results[index] = projected;
                    if (!projected.Value<bool>("ok") || !retain)
                        continue;
                    // The sparse probe only materialized one additional element per dimension.
                    // Later rows must see the actual requested indices.
                    ResetTrial();
                    receipt = projected;
                }
                else if (before != null && op == "set")
                {
                    receipt["propertyType"] = before.propertyType.ToString();
                    receipt["isArray"] = before.isArray;
                    var value = patch["value"];
                    if (value != null && value.Type != JTokenType.Null)
                    {
                        string detail = null;
                        bool validFormat = before.propertyType switch
                        {
                            SerializedPropertyType.AnimationCurve => VectorParsing.ValidateAnimationCurveFormat(value, out detail),
                            SerializedPropertyType.Quaternion => VectorParsing.ValidateQuaternionFormat(value, out detail),
                            _ => true,
                        };
                        if (detail != null)
                            receipt["message"] = detail;
                        if (!validFormat)
                            continue;
                    }
                }
                if (op == "array_resize")
                {
                    const string suffix = ".Array.size";
                    using var array = trial.FindProperty(
                        path.EndsWith(suffix, StringComparison.Ordinal) ? path.Substring(0, path.Length - suffix.Length) : path
                    );
                    if (array != null && array.isArray)
                        receipt["currentSize"] = array.arraySize;
                }

                var attempted = JObject.FromObject(ApplyPatch(trial, path, op, patch, out bool changed));
                bool ok = attempted.Value<bool>("ok");
                receipt["ok"] = ok;
                if (!ok)
                {
                    receipt["message"] = attempted["message"];
                    continue;
                }
                if (receipt["message"] == null)
                    receipt["message"] = op == "array_resize" ? $"Will resize to {patch["value"]}." : "Property found.";
                if (retain && changed)
                {
                    using var updated = trial.FindProperty(root);
                    accepted.CopyFromSerializedProperty(updated);
                    editedRoots.Add(root);
                }
            }

            return results;
        }

        private static object PreviewIndexedSet(SerializedObject preview, JObject patch, int index, string propertyPath, string op)
        {
            // One appended element per missing index is enough to ask Unity for the
            // serialized type before materializing any growth needed by subsequent rows.
            var projectedPath = new System.Text.StringBuilder();
            string growthMessage = null;
            string elementType = null;
            int start = 0;
            // A set of .Array.size uses the resize operation, which requires an existing parent.
            if (!propertyPath.EndsWith(".Array.size", StringComparison.Ordinal))
            {
                foreach (Match match in Regex.Matches(propertyPath, @"\.Array\.data\[(\d+)\]"))
                {
                    projectedPath.Append(propertyPath, start, match.Index - start);
                    using var array = preview.FindProperty(projectedPath.ToString());
                    if (array == null || !array.isArray)
                    {
                        return new
                        {
                            index,
                            propertyPath,
                            op,
                            ok = false,
                            message = $"Array not found: {propertyPath.Substring(0, match.Index)}",
                        };
                    }
                    // The request-wide growth preflight checked the original index and allocation.
                    int requestedIndex = int.Parse(match.Groups[1].Value);
                    int projectedIndex = Math.Min(requestedIndex, array.arraySize);
                    if (projectedIndex == array.arraySize)
                    {
                        growthMessage ??= $"Will auto-grow array from {array.arraySize} to {requestedIndex + 1}.";
                        array.arraySize = projectedIndex + 1;
                        using var element = array.GetArrayElementAtIndex(projectedIndex);
                        elementType ??= element.propertyType.ToString();
                    }
                    projectedPath.Append($".Array.data[{projectedIndex}]");
                    start = match.Index + match.Length;
                }
            }
            projectedPath.Append(propertyPath, start, propertyPath.Length - start);
            string path = projectedPath.ToString();
            JObject result = JObject.FromObject(ApplyPatch(preview, path, op, patch, out _));
            bool ok = result.Value<bool>("ok");
            return new
            {
                index,
                propertyPath,
                op,
                ok,
                message = ok ? growthMessage ?? "Property found." : result.Value<string>("message")?.Replace(path, propertyPath),
                propertyType = result.Value<string>("resolvedPropertyType"),
                elementType,
            };
        }

        private static JObject PatchVerification(UnityEngine.Object target, JArray patches, object results, List<string> warnings)
        {
            try
            {
                var expected = new Dictionary<string, JToken>(StringComparer.Ordinal);
                bool validPaths = true;
                foreach (JObject patch in (patches ?? new JArray()).Take(65).OfType<JObject>())
                {
                    JToken pathToken = patch["propertyPath"] ?? patch["property_path"] ?? patch["path"];
                    if (pathToken?.Type != JTokenType.String || string.IsNullOrEmpty((string)pathToken) || ((string)pathToken).Length > 512)
                    {
                        validPaths = false;
                        continue;
                    }
                    expected[NormalizePropertyPath((string)pathToken)] = patch["ref"] ?? patch["value"] ?? JValue.CreateNull();
                }
                JObject report = PostEditVerification.CompareProperties(target, expected, enumNumbersAreIndices: true);
                var findings = (JArray)report["findings"];
                var receipts = results is List<object> list ? list.Take(64).Select(JObject.FromObject).ToArray() : Array.Empty<JObject>();
                if (results != null)
                    foreach (JObject receipt in receipts.Where(item => (bool?)item["ok"] == false).Take(32))
                        findings.Add(
                            new JObject
                            {
                                ["code"] = "patch_failed",
                                ["index"] = receipt["index"],
                                ["property_path"] = receipt["propertyPath"],
                            }
                        );
                bool complete = (bool)report["complete"] && validPaths && (patches == null || patches.Count <= 64) && warnings.Count == 0;
                JObject summary = PostEditVerification.Summary((string)report["scope"], report["observed_values"], findings, complete);
                foreach (string key in new[] { "status", "complete", "findings", "findings_truncated", "further_fixes_required" })
                    report[key] = summary[key];
                report["patch_counts"] = new JObject
                {
                    ["scope"] = "first64_patch_receipts",
                    ["applied"] = receipts.Count(item => (string)item["status"] == "applied"),
                    ["failed"] = receipts.Count(item => (string)item["status"] == "failed"),
                    ["skipped"] = receipts.Count(item => (string)item["status"] == "skipped"),
                    ["unknown"] = receipts.Count(item => (string)item["status"] == "unknown"),
                };
                if (warnings.Count > 0)
                    report["reason"] = "patch_or_persistence_observation_incomplete";
                return report;
            }
            catch (Exception)
            {
                return PostEditVerification.Unavailable("patched_serialized_values", "patch_observation_unavailable");
            }
        }

        private static (List<object> results, List<string> warnings) ApplyPatches(UnityEngine.Object target, JArray patches) =>
            ApplyPatchesCore(target, patches, saveAssets: true);

        private static (List<object> results, List<string> warnings) ApplyPatchesCore(
            UnityEngine.Object target,
            JArray patches,
            bool saveAssets,
            string excludedReferencePath = null
        )
        {
            var warnings = new List<string>();
            var results = new List<object>(patches.Count);
            bool anyCommitted = false;
            // Unity saves the entire asset file, including all its sub-assets.
            var checkBeforeSave = saveAssets ? AssetPathUtility.CheckBeforeSave(target) : null;
            bool alreadyDirty =
                saveAssets && AssetDatabase.LoadAllAssetsAtPath(AssetDatabase.GetAssetPath(target)).Any(asset => asset != null && EditorUtility.IsDirty(asset));

            using var so = new SerializedObject(target);
            so.Update();

            for (int i = 0; i < patches.Count; i++)
            {
                if (patches[i] is not JObject patchObj)
                {
                    results.Add(
                        new
                        {
                            propertyPath = "",
                            op = "",
                            ok = false,
                            index = i,
                            status = "failed",
                            message = $"Patch at index {i} must be an object.",
                        }
                    );
                    continue;
                }

                string propertyPath = patchObj["propertyPath"]?.ToString() ?? patchObj["property_path"]?.ToString() ?? patchObj["path"]?.ToString();
                string op = (patchObj["op"]?.ToString() ?? "set").Trim();
                if (string.IsNullOrWhiteSpace(propertyPath))
                {
                    results.Add(
                        new
                        {
                            propertyPath = propertyPath ?? "",
                            op,
                            ok = false,
                            index = i,
                            status = "failed",
                            message = "Missing required field: propertyPath",
                        }
                    );
                    continue;
                }

                if (string.IsNullOrWhiteSpace(op))
                {
                    op = "set";
                }

                var patchResult = ApplyPatch(so, propertyPath, op, patchObj, out bool changed, excludedReferencePath);
                // The legacy changed flag also means a successful setter attempt. Unity's
                // commit result distinguishes retained serialized changes from successful no-ops,
                // including growth staged before an already-null reference assignment.
                bool committed = false;
                if (changed)
                {
                    try
                    {
                        AssetPathUtility.GetFullAssetPath(AssetDatabase.GetAssetPath(target));
                        committed = so.ApplyModifiedProperties();
                        anyCommitted |= committed;
                    }
                    catch (Exception exception)
                    {
                        results.Add(
                            new JObject
                            {
                                ["propertyPath"] = propertyPath,
                                ["index"] = i,
                                ["ok"] = false,
                                ["status"] = "unknown",
                                ["message"] = "Serialized commit did not return: " + exception.GetBaseException().Message,
                            }
                        );
                        warnings.Add("A serialized commit did not return; inspect retained values before retrying.");
                        for (int remaining = i + 1; remaining < patches.Count; remaining++)
                            results.Add(
                                new JObject
                                {
                                    ["index"] = remaining,
                                    ["ok"] = false,
                                    ["status"] = "skipped",
                                    ["message"] = "Not attempted after uncertain commit.",
                                }
                            );
                        break;
                    }
                }
                JObject receipt = JObject.FromObject(patchResult);
                receipt["index"] = i;
                receipt["status"] = receipt.Value<bool>("ok") ? (committed ? "applied" : "skipped") : "failed";
                if (receipt.Value<string>("status") == "skipped")
                    receipt["skip_reason"] = "unchanged";
                results.Add(receipt);

                // Failed patches may have staged growth before resolving their leaf/value.
                so.Update();
            }

            if (anyCommitted)
            {
                try
                {
                    AssetPathUtility.GetFullAssetPath(AssetDatabase.GetAssetPath(target));
                    EditorUtility.SetDirty(target);
                    if (alreadyDirty)
                        warnings.Add("Changes were applied in the Editor. Save the asset explicitly to include its pre-existing unsaved edits.");
                    else if (checkBeforeSave?.Invoke() is string conflict)
                        warnings.Add(conflict);
                    else if (saveAssets)
                        AssetDatabase.SaveAssetIfDirty(target);
                }
                catch (Exception exception)
                {
                    warnings.Add("Patches were attempted but persistence did not complete: " + exception.GetBaseException().Message);
                }
            }

            return (results, warnings);
        }

        private static object ApplyPatch(
            SerializedObject so,
            string propertyPath,
            string op,
            JObject patchObj,
            out bool changed,
            string excludedReferencePath = null
        )
        {
            changed = false;
            try
            {
                // Phase 1.1: Normalize friendly path syntax (e.g., myList[5] → myList.Array.data[5])
                string normalizedPath = NormalizePropertyPath(propertyPath);
                string normalizedOp = op.Trim().ToLowerInvariant();

                switch (normalizedOp)
                {
                    case "array_resize":
                        return ApplyArrayResize(so, normalizedPath, patchObj, out changed);
                    case "set":
                        return ApplySet(so, normalizedPath, patchObj, out changed, excludedReferencePath);
                    default:
                        return new
                        {
                            propertyPath,
                            op,
                            ok = false,
                            message = $"Unknown patch operation: '{op}'.",
                        };
                }
            }
            catch (Exception ex)
            {
                return new
                {
                    propertyPath,
                    op,
                    ok = false,
                    message = ex.Message,
                };
            }
        }

        /// <summary>
        /// Normalizes friendly property path syntax to Unity's internal format.
        /// Converts bracket notation (e.g., myList[5]) to Unity's Array.data format (myList.Array.data[5]).
        /// </summary>
        private static string NormalizePropertyPath(string path)
        {
            if (string.IsNullOrEmpty(path))
                return path;

            // Pattern: word[number] where it's not already in .Array.data[number] format
            // We need to handle cases like: myList[5], nested.list[0].field, etc.
            // But NOT: myList.Array.data[5] (already in Unity format)

            // Replace fieldName[index] with fieldName.Array.data[index]
            // But only if it's not already in Array.data format
            return Regex.Replace(path, @"(\w+)\[(\d+)\]", m =>
            {
                string fieldName = m.Groups[1].Value;
                string index = m.Groups[2].Value;

                // Check if this match is already part of .Array.data[index] pattern
                // by checking if the text immediately before the field name is ".Array."
                // and the field name is "data"
                int matchStart = m.Index;
                if (fieldName == "data" && matchStart >= 7) // Length of ".Array."
                {
                    string preceding = path.Substring(matchStart - 7, 7);
                    if (preceding == ".Array.")
                    {
                        // Already in Unity format (e.g., myList.Array.data[0]), return as-is
                        return m.Value;
                    }
                }

                return $"{fieldName}.Array.data[{index}]";
            });
        }

        /// <summary>
        /// Ensures an array has sufficient capacity for the given index.
        /// Automatically resizes the array if the target index is beyond current bounds.
        /// </summary>
        /// <param name="so">The SerializedObject containing the array</param>
        /// <param name="path">The normalized property path (must be in Array.data format)</param>
        /// <param name="resized">True if the array was resized</param>
        /// <returns>True if the path is valid for setting, false if it cannot be resolved</returns>
        private static bool EnsureArrayCapacity(SerializedObject so, string path, out bool resized)
        {
            resized = false;

            // Match pattern: something.Array.data[N]
            foreach (Match match in Regex.Matches(path, @"\.Array\.data\[(\d+)\]"))
            {
                string arrayPath = path.Substring(0, match.Index);
                if (!int.TryParse(match.Groups[1].Value, out int targetIndex) || targetIndex == int.MaxValue)
                    return false;
                using var arrayProp = so.FindProperty(arrayPath);
                if (arrayProp == null || !arrayProp.isArray)
                    return false;
                if (arrayProp.arraySize <= targetIndex)
                {
                    int newSize = checked(targetIndex + 1);
                    CheckArraySizeChange(arrayProp.arraySize, newSize);
                    arrayProp.arraySize = newSize;
                    resized = true;
                }
            }

            return true;
        }

        private static object ApplyArrayResize(SerializedObject so, string propertyPath, JObject patchObj, out bool changed)
        {
            changed = false;

            // Use ParamCoercion for robust int parsing
            var valueToken = patchObj["value"];
            if (valueToken == null || valueToken.Type == JTokenType.Null)
            {
                return new
                {
                    propertyPath,
                    op = "array_resize",
                    ok = false,
                    message = "array_resize requires integer 'value'.",
                };
            }

            if (!TryReadArraySize(valueToken, out int newSize))
            {
                return new
                {
                    propertyPath,
                    op = "array_resize",
                    ok = false,
                    message = "array_resize requires integer 'value'.",
                };
            }

            newSize = Math.Max(0, newSize);

            // Unity supports resizing either:
            // - the array/list property itself (prop.isArray -> prop.arraySize)
            // - the synthetic leaf property "<array>.Array.size" (prop.intValue)
            //
            // Different Unity versions/serialization edge cases can fail to resolve the synthetic leaf via FindProperty
            // (or can return different property types), so we keep a "best-effort" fallback:
            // - Prefer acting on the requested path if it resolves.
            // - If the requested path doesn't resolve, try to resolve the *array property* and set arraySize directly.
            using SerializedProperty prop = so.FindProperty(propertyPath);
            SerializedProperty arrayProp = null;
            try
            {
                if (propertyPath.EndsWith(".Array.size", StringComparison.Ordinal))
                {
                    // Caller explicitly targeted the synthetic leaf. Resolve the parent array property as a fallback
                    // (Unity sometimes fails to resolve the synthetic leaf in certain serialization contexts).
                    var arrayPath = propertyPath.Substring(0, propertyPath.Length - ".Array.size".Length);
                    arrayProp = so.FindProperty(arrayPath);
                }
                else
                {
                    // Caller targeted either the array property itself (e.g., "items") or some other property.
                    // If it's already an array, we can resize it directly. Otherwise, we attempt to resolve
                    // a synthetic ".Array.size" leaf as a convenience, which some clients may pass.
                    arrayProp = prop != null && prop.isArray ? prop : so.FindProperty(propertyPath + ".Array.size");
                }

                if (prop == null)
                {
                    // If we failed to find the direct property but we *can* find the array property, use that.
                    if (arrayProp != null && arrayProp.isArray)
                    {
                        if (arrayProp.arraySize != newSize)
                        {
                            CheckArraySizeChange(arrayProp.arraySize, newSize);
                            arrayProp.arraySize = newSize;
                            changed = true;
                        }
                        return new
                        {
                            propertyPath,
                            op = "array_resize",
                            ok = true,
                            resolvedPropertyType = "Array",
                            message = $"Set array size to {newSize}.",
                        };
                    }

                    return new
                    {
                        propertyPath,
                        op = "array_resize",
                        ok = false,
                        message = $"Property not found: {propertyPath}",
                    };
                }

                // Unity may represent ".Array.size" as either Integer or ArraySize depending on version.
                if (
                    (prop.propertyType == SerializedPropertyType.Integer || prop.propertyType == SerializedPropertyType.ArraySize)
                    && propertyPath.EndsWith(".Array.size", StringComparison.Ordinal)
                )
                {
                    // We successfully resolved the synthetic leaf; write the size through its intValue.
                    if (prop.intValue != newSize)
                    {
                        CheckArraySizeChange(prop.intValue, newSize);
                        prop.intValue = newSize;
                        changed = true;
                    }
                    return new
                    {
                        propertyPath,
                        op = "array_resize",
                        ok = true,
                        resolvedPropertyType = prop.propertyType.ToString(),
                        message = $"Set array size to {newSize}.",
                    };
                }

                if (prop.isArray)
                {
                    // We resolved the array property itself; write through arraySize.
                    if (prop.arraySize != newSize)
                    {
                        CheckArraySizeChange(prop.arraySize, newSize);
                        prop.arraySize = newSize;
                        changed = true;
                    }
                    return new
                    {
                        propertyPath,
                        op = "array_resize",
                        ok = true,
                        resolvedPropertyType = "Array",
                        message = $"Set array size to {newSize}.",
                    };
                }

                return new
                {
                    propertyPath,
                    op = "array_resize",
                    ok = false,
                    resolvedPropertyType = prop.propertyType.ToString(),
                    message = $"Property is not an array or array-size field: {propertyPath}",
                };
            }
            finally
            {
                if (!ReferenceEquals(arrayProp, prop))
                    arrayProp?.Dispose();
            }
        }

        private static object ApplySet(SerializedObject so, string propertyPath, JObject patchObj, out bool changed, string excludedReferencePath = null)
        {
            changed = false;
            if (propertyPath.EndsWith(".Array.size", StringComparison.Ordinal) && patchObj["value"] != null)
                return ApplyArrayResize(so, propertyPath, patchObj, out changed);
            if (patchObj["value"] == null && patchObj["ref"] == null)
            {
                return new
                {
                    propertyPath,
                    op = "set",
                    ok = false,
                    message = "Missing required field: value or ref",
                };
            }

            // Phase 1.2: Auto-resize arrays if targeting an index beyond current bounds
            if (!EnsureArrayCapacity(so, propertyPath, out _))
            {
                // Could not resolve the array path - try to find the property anyway for a better error message
                using var checkProp = so.FindProperty(propertyPath);
                if (checkProp == null)
                {
                    // Try to provide helpful context about what went wrong
                    var arrayMatch = Regex.Match(propertyPath, @"^(.+?)\.Array\.data\[(\d+)\]");
                    if (arrayMatch.Success)
                    {
                        string arrayPath = arrayMatch.Groups[1].Value;
                        using var arrayProp = so.FindProperty(arrayPath);
                        if (arrayProp == null)
                        {
                            return new
                            {
                                propertyPath,
                                op = "set",
                                ok = false,
                                message = $"Array property not found: {arrayPath}",
                            };
                        }
                        if (!arrayProp.isArray)
                        {
                            return new
                            {
                                propertyPath,
                                op = "set",
                                ok = false,
                                message = $"Property is not an array: {arrayPath}",
                            };
                        }
                    }
                    return new
                    {
                        propertyPath,
                        op = "set",
                        ok = false,
                        message = $"Property not found: {propertyPath}",
                    };
                }
            }

            using var prop = so.FindProperty(propertyPath);
            if (prop == null)
            {
                return new
                {
                    propertyPath,
                    op = "set",
                    ok = false,
                    message = $"Property not found: {propertyPath}",
                };
            }

            if (prop.propertyType == SerializedPropertyType.ObjectReference)
            {
                // Legacy "ref" key takes precedence for backward compatibility.
                // Use TryGetValue to preserve non-JObject ref tokens (e.g. string GUID).
                patchObj.TryGetValue("ref", out JToken refToken);
                var objRefValue = patchObj["value"];
                JToken resolveToken = refToken ?? objRefValue;

                if (resolveToken == null)
                {
                    return new
                    {
                        propertyPath,
                        op = "set",
                        ok = false,
                        resolvedPropertyType = prop.propertyType.ToString(),
                        message = "ObjectReference patch requires a 'ref' or 'value' key.",
                    };
                }

                if (!TrySetObjectReference(prop, resolveToken, excludedReferencePath, out string refError))
                {
                    return new
                    {
                        propertyPath,
                        op = "set",
                        ok = false,
                        resolvedPropertyType = prop.propertyType.ToString(),
                        message = refError,
                    };
                }

                changed = true;
                string refMessage = prop.objectReferenceValue == null ? "Cleared reference." : $"Set reference to '{prop.objectReferenceValue.name}'.";
                return new
                {
                    propertyPath,
                    op = "set",
                    ok = true,
                    resolvedPropertyType = prop.propertyType.ToString(),
                    message = refMessage,
                };
            }

            var valueToken = patchObj["value"];
            if (valueToken == null)
            {
                return new
                {
                    propertyPath,
                    op = "set",
                    ok = false,
                    resolvedPropertyType = prop.propertyType.ToString(),
                    message = "Missing required field: value",
                };
            }

            bool ok = TrySetValue(prop, valueToken, out string message, excludedReferencePath);
            changed = ok;
            return new
            {
                propertyPath,
                op = "set",
                ok,
                resolvedPropertyType = prop.propertyType.ToString(),
                message,
            };
        }

        private static bool TrySetObjectReference(SerializedProperty property, JToken value, string excludedReferencePath, out string error)
        {
#if UNITY_6000_4_OR_NEWER
            var previousReferenceId = property.objectReferenceEntityIdValue;
#else
            int previousReferenceId = property.objectReferenceInstanceIDValue;
#endif
            if (!ComponentOps.SetObjectReference(property, value, out error))
                return false;
            var resolved = property.objectReferenceValue;
            if (excludedReferencePath != null && resolved != null && AssetDatabase.GetAssetPath(resolved) == excludedReferencePath)
            {
#if UNITY_6000_4_OR_NEWER
                property.objectReferenceEntityIdValue = previousReferenceId;
#else
                property.objectReferenceInstanceIDValue = previousReferenceId;
#endif
                error = "The reference targets the original asset that this type replacement will remove.";
                return false;
            }
            return true;
        }

        private static bool TrySetValue(SerializedProperty prop, JToken valueToken, out string message, string excludedReferencePath = null)
        {
            return TrySetValueRecursive(prop, valueToken, out message, 0, excludedReferencePath);
        }

        /// <summary>
        /// Recursively sets values on SerializedProperties, supporting bulk array and object mapping.
        /// </summary>
        /// <param name="prop">The property to set</param>
        /// <param name="valueToken">The JSON value</param>
        /// <param name="message">Output message describing the result</param>
        /// <param name="depth">Current recursion depth (for safety limits)</param>
        private static bool TrySetValueRecursive(SerializedProperty prop, JToken valueToken, out string message, int depth, string excludedReferencePath = null)
        {
            // Container mappings retain valid children, but an entirely rejected child must
            // restore its staged subtree, including array capacity, before its siblings run.
            bool isContainer =
                prop.isArray && prop.propertyType != SerializedPropertyType.String && valueToken is JArray
                || prop.propertyType == SerializedPropertyType.Generic && !prop.isArray && valueToken is JObject;
            if (!isContainer)
                return TrySetValueRecursiveCore(prop, valueToken, out message, depth, excludedReferencePath);

            var so = prop.serializedObject;
            string path = prop.propertyPath;
            string rootPath = path.Split('.')[0];
            using var checkpoint = new SerializedObject(so.targetObjects);
            // Copy pending ancestors too, so newly grown elements exist in the checkpoint.
            using (var rootProperty = so.FindProperty(rootPath))
                checkpoint.CopyFromSerializedProperty(rootProperty);
            bool ok = TrySetValueRecursiveCore(prop, valueToken, out message, depth, excludedReferencePath);
            if (!ok)
            {
                using var checkpointProperty = checkpoint.FindProperty(path);
                so.CopyFromSerializedProperty(checkpointProperty);
            }
            return ok;
        }

        private static bool TrySetValueRecursiveCore(
            SerializedProperty prop,
            JToken valueToken,
            out string message,
            int depth,
            string excludedReferencePath = null
        )
        {
            message = null;
            const int MaxRecursionDepth = 20;

            if (depth > MaxRecursionDepth)
            {
                message = $"Maximum recursion depth ({MaxRecursionDepth}) exceeded. Check for circular references.";
                return false;
            }

            try
            {
                if (prop.propertyPath.EndsWith(".Array.size", StringComparison.Ordinal))
                {
                    if (!TryReadArraySize(valueToken, out int size))
                    {
                        message = "Expected non-negative Int32 array size.";
                        return false;
                    }
                    CheckArraySizeChange(prop.intValue, size);
                    prop.intValue = size;
                    message = "Set array size.";
                    return true;
                }
                // Phase 3.1: Handle bulk array mapping - JArray value for array/list properties
                if (prop.isArray && prop.propertyType != SerializedPropertyType.String && valueToken is JArray jArray)
                {
                    // Resize the array to match the JSON array
                    CheckArraySizeChange(prop.arraySize, jArray.Count);
                    prop.arraySize = jArray.Count;

                    int successCount = 0;
                    var errors = new List<string>();

                    for (int i = 0; i < jArray.Count; i++)
                    {
                        using var elementProp = prop.GetArrayElementAtIndex(i);
                        if (elementProp == null)
                        {
                            errors.Add($"Could not get element at index {i}");
                            continue;
                        }

                        if (TrySetValueRecursive(elementProp, jArray[i], out string elemMessage, depth + 1, excludedReferencePath))
                        {
                            successCount++;
                        }
                        else
                        {
                            errors.Add($"[{i}]: {elemMessage}");
                        }
                    }

                    if (errors.Count > 0)
                    {
                        message = $"Set {successCount}/{jArray.Count} elements. Errors: {string.Join("; ", errors)}";
                        return successCount > 0; // Partial success
                    }

                    message = $"Set array with {jArray.Count} elements.";
                    return true;
                }

                // Phase 3.2: Handle bulk object mapping - JObject value for Generic (struct/class) properties
                if (prop.propertyType == SerializedPropertyType.Generic && !prop.isArray && valueToken is JObject jObj)
                {
                    int successCount = 0;
                    var errors = new List<string>();
                    var so = prop.serializedObject;

                    foreach (var kvp in jObj)
                    {
                        string childPath = prop.propertyPath + "." + kvp.Key;
                        using var childProp = so.FindProperty(childPath);

                        if (childProp == null)
                        {
                            errors.Add($"Property not found: {kvp.Key}");
                            continue;
                        }

                        if (TrySetValueRecursive(childProp, kvp.Value, out string childMessage, depth + 1, excludedReferencePath))
                        {
                            successCount++;
                        }
                        else
                        {
                            errors.Add($"{kvp.Key}: {childMessage}");
                        }
                    }

                    if (errors.Count > 0)
                    {
                        message = $"Set {successCount}/{jObj.Count} fields. Errors: {string.Join("; ", errors)}";
                        return successCount > 0; // Partial success
                    }

                    message = $"Set struct/class with {jObj.Count} fields.";
                    return true;
                }

                // ObjectReference - delegate to shared handler
                if (prop.propertyType == SerializedPropertyType.ObjectReference)
                {
                    if (!TrySetObjectReference(prop, valueToken, excludedReferencePath, out string refError))
                    {
                        message = refError;
                        return false;
                    }
                    message = prop.objectReferenceValue == null ? "Cleared reference." : $"Set reference to '{prop.objectReferenceValue.name}'.";
                    return true;
                }

                // Supported Types: Integer, Boolean, Float, String, Enum, Vector2, Vector3, Vector4, Color
                // Using shared helpers from ParamCoercion and VectorParsing
                switch (prop.propertyType)
                {
                    case SerializedPropertyType.Integer:
                        if (!TryParseIntegerValue(prop, valueToken, out long integerValue, out message))
                            return false;
                        if (prop.type == "long")
                            prop.longValue = integerValue;
                        else
                            prop.intValue = (int)integerValue;
                        message = prop.type == "long" ? "Set long." : "Set int.";
                        return true;

                    case SerializedPropertyType.Boolean:
                        // Use ParamCoercion for robust bool parsing (handles "true", "1", "yes", etc.)
                        if (valueToken == null || valueToken.Type == JTokenType.Null)
                        {
                            message = "Expected boolean value.";
                            return false;
                        }
                        bool boolVal = ParamCoercion.CoerceBool(valueToken, false);
                        prop.boolValue = boolVal;
                        message = "Set bool.";
                        return true;

                    case SerializedPropertyType.Float:
                        if (valueToken == null || valueToken.Type == JTokenType.Null)
                        {
                            message = "Expected floating-point value.";
                            return false;
                        }
                        if (prop.type == "double")
                        {
                            double doubleVal = valueToken.ReadScalar<double>();
                            prop.doubleValue = doubleVal;
                            message = "Set double.";
                            return true;
                        }
                        // Use ParamCoercion for robust float parsing
                        float floatVal = ParamCoercion.CoerceFloat(valueToken, float.NaN);
                        if (float.IsNaN(floatVal))
                        {
                            message = "Expected float value.";
                            return false;
                        }
                        prop.floatValue = floatVal;
                        message = "Set float.";
                        return true;

                    case SerializedPropertyType.String:
                        prop.stringValue = valueToken.Type == JTokenType.Null ? null : Runtime.Serialization.JsonScalarConversion.InvariantText(valueToken);
                        message = "Set string.";
                        return true;

                    case SerializedPropertyType.Enum:
                        return TrySetEnum(prop, valueToken, out message);

                    case SerializedPropertyType.Vector2:
                        // Use VectorParsing for Vector2
                        var v2 = VectorParsing.ParseVector2(valueToken);
                        if (v2 == null)
                        {
                            message = "Expected Vector2 (array or object).";
                            return false;
                        }
                        prop.vector2Value = v2.Value;
                        message = "Set Vector2.";
                        return true;

                    case SerializedPropertyType.Vector3:
                        // Use VectorParsing for Vector3
                        var v3 = VectorParsing.ParseVector3(valueToken);
                        if (v3 == null)
                        {
                            message = "Expected Vector3 (array or object).";
                            return false;
                        }
                        prop.vector3Value = v3.Value;
                        message = "Set Vector3.";
                        return true;

                    case SerializedPropertyType.Vector4:
                        // Use VectorParsing for Vector4
                        var v4 = VectorParsing.ParseVector4(valueToken);
                        if (v4 == null)
                        {
                            message = "Expected Vector4 (array or object).";
                            return false;
                        }
                        prop.vector4Value = v4.Value;
                        message = "Set Vector4.";
                        return true;

                    case SerializedPropertyType.Color:
                        // Use VectorParsing for Color
                        var col = VectorParsing.ParseColor(valueToken);
                        if (col == null)
                        {
                            message = "Expected Color (array or object).";
                            return false;
                        }
                        prop.colorValue = col.Value;
                        message = "Set Color.";
                        return true;

                    case SerializedPropertyType.AnimationCurve:
                        return TrySetAnimationCurve(prop, valueToken, out message);

                    case SerializedPropertyType.Quaternion:
                        return TrySetQuaternion(prop, valueToken, out message);

                    case SerializedPropertyType.Generic:
                        // Generic properties (structs/classes) should be handled above with JObject mapping
                        // If we get here, the value wasn't a JObject
                        if (prop.isArray)
                        {
                            message = $"Expected array (JArray) for array property, got {valueToken?.Type.ToString() ?? "null"}.";
                        }
                        else
                        {
                            message = $"Expected object (JObject) for struct/class property, got {valueToken?.Type.ToString() ?? "null"}.";
                        }
                        return false;

                    default:
                        message =
                            $"Unsupported SerializedPropertyType: {prop.propertyType}. "
                            + "This type cannot be set via MCP patches. Consider editing the .asset file directly "
                            + "or using Unity's Inspector. For complex types, check if there's a supported alternative format.";
                        return false;
                }
            }
            catch (Exception ex)
            {
                message = ex.Message;
                return false;
            }
        }

        private static bool TryParseIntegerValue(SerializedProperty prop, JToken token, out long value, out string message)
        {
            value = 0;
            message = "Expected integer value.";
            if (
                token == null
                || token.Type == JTokenType.Null
                || (token.Type != JTokenType.Integer && token.Type != JTokenType.String && !long.TryParse(token.ToString(), out _))
            )
                return false;

            try
            {
                value = token.ReadScalar<long>();
                if (prop.type != "long" && (value < int.MinValue || value > int.MaxValue))
                {
                    message = "Integer value is outside the Int32 range.";
                    return false;
                }
                message = null;
                return true;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                return false;
            }
        }

        private static bool TrySetEnum(SerializedProperty prop, JToken valueToken, out string message)
        {
            message = null;
            var names = prop.enumNames;
            if (names == null || names.Length == 0)
            {
                message = "Enum has no names.";
                return false;
            }

            if (valueToken.Type == JTokenType.Integer)
            {
                int idx = valueToken.ReadScalar<int>();
                if (idx < 0 || idx >= names.Length)
                {
                    message = $"Enum index out of range: {idx}";
                    return false;
                }
                prop.enumValueIndex = idx;
                message = "Set enum.";
                return true;
            }

            string s = valueToken.ToString();
            for (int i = 0; i < names.Length; i++)
            {
                if (string.Equals(names[i], s, StringComparison.OrdinalIgnoreCase))
                {
                    prop.enumValueIndex = i;
                    message = "Set enum.";
                    return true;
                }
            }
            message = $"Unknown enum name '{s}'.";
            return false;
        }

        /// <summary>
        /// Sets an AnimationCurve property from a JSON structure.
        ///
        /// <para><b>Supported formats:</b></para>
        /// <list type="bullet">
        ///   <item>Wrapped: <c>{ "keys": [ { "time": 0, "value": 1.0 }, ... ] }</c></item>
        ///   <item>Direct array: <c>[ { "time": 0, "value": 1.0 }, ... ]</c></item>
        ///   <item>Null/empty: Sets an empty AnimationCurve</item>
        /// </list>
        ///
        /// <para><b>Keyframe fields:</b></para>
        /// <list type="bullet">
        ///   <item><c>time</c> (float): Keyframe time position. <b>Default: 0</b></item>
        ///   <item><c>value</c> (float): Keyframe value. <b>Default: 0</b></item>
        ///   <item><c>inSlope</c> or <c>inTangent</c> (float): Incoming tangent slope. <b>Default: 0</b></item>
        ///   <item><c>outSlope</c> or <c>outTangent</c> (float): Outgoing tangent slope. <b>Default: 0</b></item>
        ///   <item><c>weightedMode</c> (int): Weighted mode enum (0=None, 1=In, 2=Out, 3=Both). <b>Default: 0 (None)</b></item>
        ///   <item><c>inWeight</c> (float): Incoming tangent weight. <b>Default: 0</b></item>
        ///   <item><c>outWeight</c> (float): Outgoing tangent weight. <b>Default: 0</b></item>
        /// </list>
        ///
        /// <para><b>Note:</b> All keyframe fields are optional. Missing fields gracefully default to 0,
        /// which produces linear interpolation when both tangents are 0.</para>
        /// </summary>
        /// <param name="prop">The SerializedProperty of type AnimationCurve to set</param>
        /// <param name="valueToken">JSON token containing the curve data</param>
        /// <param name="message">Output message describing the result</param>
        /// <returns>True if successful, false if the format is invalid</returns>
        private static bool TrySetAnimationCurve(SerializedProperty prop, JToken valueToken, out string message)
        {
            message = null;

            if (valueToken == null || valueToken.Type == JTokenType.Null)
            {
                // Set to empty curve
                prop.animationCurveValue = new AnimationCurve();
                message = "Set AnimationCurve to empty.";
                return true;
            }

            JArray keysArray = null;

            // Accept either { "keys": [...] } or just [...]
            if (valueToken is JObject curveObj)
            {
                keysArray = curveObj["keys"] as JArray;
                if (keysArray == null)
                {
                    message = "AnimationCurve object requires 'keys' array. Expected: { \"keys\": [ { \"time\": 0, \"value\": 0 }, ... ] }";
                    return false;
                }
            }
            else if (valueToken is JArray directArray)
            {
                keysArray = directArray;
            }
            else
            {
                message =
                    "AnimationCurve requires object with 'keys' or array of keyframes. "
                    + "Expected: { \"keys\": [ { \"time\": 0, \"value\": 0, \"inSlope\": 0, \"outSlope\": 0 }, ... ] }";
                return false;
            }

            try
            {
                AnimationCurve curve = null;
                foreach (var keyToken in keysArray)
                {
                    if (keyToken is not JObject keyObj)
                    {
                        message = "Each keyframe must be an object with 'time' and 'value'.";
                        return false;
                    }

                    ToolParams.CheckKeys(
                        keyObj,
                        "AnimationCurve key",
                        "time",
                        "value",
                        "inSlope",
                        "outSlope",
                        "inTangent",
                        "outTangent",
                        "weightedMode",
                        "inWeight",
                        "outWeight"
                    );
                    float time = keyObj["time"]?.ReadScalar<float?>() ?? 0f;
                    float value = keyObj["value"]?.ReadScalar<float?>() ?? 0f;
                    float inSlope = keyObj["inSlope"]?.ReadCurveTangent() ?? keyObj["inTangent"]?.ReadCurveTangent() ?? 0f;
                    float outSlope = keyObj["outSlope"]?.ReadCurveTangent() ?? keyObj["outTangent"]?.ReadCurveTangent() ?? 0f;

                    var keyframe = new Keyframe(time, value, inSlope, outSlope);

                    // Optional: weighted tangent mode (Unity 2018.1+)
                    if (keyObj["weightedMode"] != null)
                    {
                        int weightedMode = keyObj["weightedMode"].ReadScalar<int>();
                        keyframe.weightedMode = (WeightedMode)weightedMode;
                    }
                    if (keyObj["inWeight"] != null)
                    {
                        keyframe.inWeight = keyObj["inWeight"].ReadScalar<float>();
                    }
                    if (keyObj["outWeight"] != null)
                    {
                        keyframe.outWeight = keyObj["outWeight"].ReadScalar<float>();
                    }

                    curve ??= new AnimationCurve();
                    curve.AddKey(keyframe);
                }

                prop.animationCurveValue = curve ?? new AnimationCurve();
                message = $"Set AnimationCurve with {keysArray.Count} keyframes.";
                return true;
            }
            catch (Exception ex)
            {
                message = $"Failed to parse AnimationCurve: {ex.Message}";
                return false;
            }
        }

        /// <summary>
        /// Sets a Quaternion property from JSON.
        ///
        /// <para><b>Supported formats:</b></para>
        /// <list type="bullet">
        ///   <item>Euler array: <c>[x, y, z]</c> - Euler angles in degrees</item>
        ///   <item>Raw quaternion array: <c>[x, y, z, w]</c> - Direct quaternion components</item>
        ///   <item>Object format: <c>{ "x": 0, "y": 0, "z": 0, "w": 1 }</c> - Direct components</item>
        ///   <item>Explicit euler: <c>{ "euler": [x, y, z] }</c> - Euler angles in degrees</item>
        ///   <item>Null/empty: Sets Quaternion.identity (no rotation)</item>
        /// </list>
        ///
        /// <para><b>Format detection:</b></para>
        /// <list type="bullet">
        ///   <item>3-element array → Interpreted as Euler angles (degrees)</item>
        ///   <item>4-element array → Interpreted as raw quaternion [x, y, z, w]</item>
        ///   <item>Object with euler → Uses euler array for rotation</item>
        ///   <item>Object with x, y, z, w → Uses raw quaternion components</item>
        /// </list>
        /// </summary>
        /// <param name="prop">The SerializedProperty of type Quaternion to set</param>
        /// <param name="valueToken">JSON token containing the quaternion data</param>
        /// <param name="message">Output message describing the result</param>
        /// <returns>True if successful, false if the format is invalid</returns>
        private static bool TrySetQuaternion(SerializedProperty prop, JToken valueToken, out string message)
        {
            message = null;

            if (valueToken == null || valueToken.Type == JTokenType.Null)
            {
                prop.quaternionValue = Quaternion.identity;
                message = "Set Quaternion to identity.";
                return true;
            }

            try
            {
                if (valueToken is JArray arr)
                {
                    if (arr.Count == 3)
                    {
                        // Euler angles [x, y, z]
                        var euler = new Vector3(arr[0].ReadScalar<float>(), arr[1].ReadScalar<float>(), arr[2].ReadScalar<float>());
                        prop.quaternionValue = Quaternion.Euler(euler);
                        message = $"Set Quaternion from Euler({euler.x}, {euler.y}, {euler.z}).";
                        return true;
                    }
                    else if (arr.Count == 4)
                    {
                        // Raw quaternion [x, y, z, w]
                        prop.quaternionValue = new Quaternion(
                            arr[0].ReadScalar<float>(),
                            arr[1].ReadScalar<float>(),
                            arr[2].ReadScalar<float>(),
                            arr[3].ReadScalar<float>()
                        );
                        message = "Set Quaternion from [x, y, z, w].";
                        return true;
                    }
                    else
                    {
                        message = "Quaternion array must have 3 elements (Euler) or 4 elements (x, y, z, w).";
                        return false;
                    }
                }
                else if (valueToken is JObject obj)
                {
                    // Check for explicit euler property
                    if (obj["euler"] is JArray eulerArr && eulerArr.Count == 3)
                    {
                        var euler = new Vector3(eulerArr[0].ReadScalar<float>(), eulerArr[1].ReadScalar<float>(), eulerArr[2].ReadScalar<float>());
                        prop.quaternionValue = Quaternion.Euler(euler);
                        message = $"Set Quaternion from euler: ({euler.x}, {euler.y}, {euler.z}).";
                        return true;
                    }

                    // Object format { x, y, z, w }
                    if (obj["x"] != null && obj["y"] != null && obj["z"] != null && obj["w"] != null)
                    {
                        prop.quaternionValue = new Quaternion(
                            obj["x"].ReadScalar<float>(),
                            obj["y"].ReadScalar<float>(),
                            obj["z"].ReadScalar<float>(),
                            obj["w"].ReadScalar<float>()
                        );
                        message = "Set Quaternion from { x, y, z, w }.";
                        return true;
                    }

                    message = "Quaternion object must have { x, y, z, w } or { euler: [x, y, z] }.";
                    return false;
                }
                else
                {
                    message = "Quaternion requires array [x,y,z] (Euler), [x,y,z,w] (raw), or object { x, y, z, w }.";
                    return false;
                }
            }
            catch (Exception ex)
            {
                message = $"Failed to parse Quaternion: {ex.Message}";
                return false;
            }
        }

        private static bool TryResolveTarget(
            JToken targetToken,
            bool writable,
            out ScriptableObject target,
            out string targetPath,
            out string targetGuid,
            out object error
        )
        {
            target = null;
            targetPath = null;
            targetGuid = null;
            error = null;

            if (targetToken is not JObject targetObj)
            {
                error = new ErrorResponse(CodeInvalidParams, new { message = "'target' must be an object with {guid|path}." });
                return false;
            }

            static bool InvalidLocator(JToken token) =>
                token != null && token.Type != JTokenType.Null && (token.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)token));
            if (InvalidLocator(targetObj["guid"]) || InvalidLocator(targetObj["path"]))
            {
                error = new ErrorResponse(CodeInvalidParams, new { message = "Target identifiers must be nonempty strings." });
                return false;
            }
            string guid = (string)targetObj["guid"];
            string path = (string)targetObj["path"];

            if (string.IsNullOrWhiteSpace(guid) && string.IsNullOrWhiteSpace(path))
            {
                error = new ErrorResponse(CodeInvalidParams, new { message = "'target' must include 'guid' or 'path'." });
                return false;
            }

            string resolvedPath;
            string suppliedPath;
            try
            {
                suppliedPath = path == null ? null : AssetPathUtility.GetAssetReferencePath(path, allowPackages: !writable);
                resolvedPath = guid == null ? suppliedPath : AssetPathUtility.GetAssetPathFromGuid(guid, allowPackages: !writable);
            }
            catch (Exception ex)
            {
                error = new ErrorResponse(
                    CodeInvalidParams,
                    new
                    {
                        message = ex.Message,
                        guid,
                        path,
                    }
                );
                return false;
            }

            if (string.IsNullOrWhiteSpace(resolvedPath))
            {
                error = new ErrorResponse(
                    CodeTargetNotFound,
                    new
                    {
                        message = "Could not resolve target path.",
                        guid,
                        path,
                    }
                );
                return false;
            }

            if (guid != null && suppliedPath != null)
            {
                string pathGuid = AssetDatabase.AssetPathToGUID(suppliedPath, AssetPathToGUIDOptions.OnlyExistingAssets);
                if (!string.Equals(pathGuid, guid.Replace("-", ""), StringComparison.OrdinalIgnoreCase))
                {
                    error = new ErrorResponse(
                        CodeInvalidParams,
                        new
                        {
                            message = "Target GUID and path must identify the same asset.",
                            guid,
                            path,
                        }
                    );
                    return false;
                }
            }

            var obj = AssetDatabase.LoadMainAssetAtPath(resolvedPath);
            if (obj == null)
            {
                error = new ErrorResponse(
                    CodeTargetNotFound,
                    new
                    {
                        message = "Target asset not found.",
                        targetPath = resolvedPath,
                        targetGuid = guid,
                    }
                );
                return false;
            }

            if (obj is not ScriptableObject scriptableObject)
            {
                error = new ErrorResponse(
                    CodeInvalidParams,
                    new
                    {
                        message = "Target must be a ScriptableObject.",
                        targetPath = resolvedPath,
                        targetType = obj.GetType().FullName,
                    }
                );
                return false;
            }

            target = scriptableObject;
            targetPath = resolvedPath;
            targetGuid = string.IsNullOrWhiteSpace(guid) ? AssetDatabase.AssetPathToGUID(resolvedPath) : guid;
            return true;
        }

        private static void CoerceJsonStringArrayParameter(JObject @params, string paramName)
        {
            var token = @params?[paramName];
            if (token != null && token.Type == JTokenType.String)
            {
                try
                {
                    var parsed = TransportJson.ParseToken(token.ToString());
                    if (parsed is JArray arr)
                    {
                        @params[paramName] = arr;
                    }
                }
                catch (Exception e)
                {
                    McpLog.Warn($"[MCP] Could not parse '{paramName}' JSON string: {e.Message}");
                }
            }
        }

        private static string SanitizeSlashes(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return path;
            }

            var s = AssetPathUtility.NormalizeSeparators(path);
            while (s.IndexOf("//", StringComparison.Ordinal) >= 0)
            {
                s = s.Replace("//", "/", StringComparison.Ordinal);
            }
            return s;
        }

        private static bool TryNormalizeFolderPath(string folderPath, out string normalized, out string error)
        {
            normalized = null;
            error = null;

            if (string.IsNullOrWhiteSpace(folderPath))
            {
                error = "Folder path is empty.";
                return false;
            }

            var s = SanitizeSlashes(folderPath.Trim());

            // Reject obvious non-project/invalid roots. We only support Assets/ (and relative paths that will be rooted under Assets/).
            if (s.StartsWith("/", StringComparison.Ordinal) || s.StartsWith("file:", StringComparison.OrdinalIgnoreCase) || Regex.IsMatch(s, @"^[a-zA-Z]:"))
            {
                error = "Folder path must be a project-relative path under Assets/.";
                return false;
            }

            if (
                s.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("ProjectSettings/", StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("Library/", StringComparison.OrdinalIgnoreCase)
            )
            {
                error = "Folder path must be under Assets/.";
                return false;
            }

            if (string.Equals(s, "Assets", StringComparison.OrdinalIgnoreCase))
            {
                normalized = "Assets";
                return true;
            }

            if (s.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
            {
                normalized = s.TrimEnd('/');
                return true;
            }

            // Allow relative paths like "Temp/MyFolder" and root them under Assets/.
            normalized = ("Assets/" + s.TrimStart('/')).TrimEnd('/');
            return true;
        }

        // NOTE: Local TryGet* helpers have been removed.
        // Using shared helpers instead: ParamCoercion (for int/float/bool) and VectorParsing (for Vector2/3/4, Color)

        private static string NormalizeAction(string raw)
        {
            var s = raw.Trim();
            s = s.Replace("-", "").Replace("_", "");
            return s.ToLowerInvariant();
        }

        private static bool IsCreateAction(string normalized)
        {
            return normalized == "create" || normalized == "createso";
        }

        /// <summary>
        /// Resolves a type by name. Delegates to UnityTypeResolver.ResolveAny().
        /// </summary>
        private static Type ResolveType(string typeName)
        {
            return Helpers.UnityTypeResolver.ResolveAny(typeName);
        }
    }
}

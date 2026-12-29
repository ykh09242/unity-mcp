using System;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditorInternal; // Required for tag management
using UnityEngine;

namespace MCPForUnity.Editor.Tools
{
    /// <summary>
    /// Handles editor control actions including play mode control, tool selection,
    /// and tag/layer management. For reading editor state, use MCP resources instead.
    /// </summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    [McpForUnityTool("manage_editor", AutoRegister = false)]
    public static class ManageEditor
    {
        // Constant for starting user layer index
        private const int FirstUserLayerIndex = 8;

        // Constant for total layer count
        private const int TotalLayerCount = 32;

        internal static Func<bool> _isPlayingOverride;
        internal static Func<bool> _willPlayOverride;
        internal static Func<bool> _isChangingOverride;
        internal static Action<bool> _requestPlayOverride;

        private static bool IsPlaying => _isPlayingOverride?.Invoke() ?? EditorApplication.isPlaying;
        private static bool WillPlay => _willPlayOverride?.Invoke() ?? EditorApplication.isPlayingOrWillChangePlaymode;
        private static bool IsChanging => _isChangingOverride?.Invoke() ?? EditorStateCache.IsPlayModeTransition;

        private static void RequestPlay(bool target)
        {
            if (_requestPlayOverride != null)
                _requestPlayOverride(target);
            else
                EditorApplication.isPlaying = target;
        }

        /// <summary>
        /// Main handler for editor management actions.
        /// </summary>
        public static object HandleCommand(JObject @params)
        {
            // Step 1: Null parameter guard (consistent across all tools)
            if (@params == null)
            {
                return new ErrorResponse("Parameters cannot be null.");
            }

            // Step 2: Wrap parameters
            var p = new ToolParams(@params);

            // Step 3: Extract and validate required parameters
            var actionResult = p.GetRequired("action");
            if (!actionResult.IsSuccess)
            {
                return new ErrorResponse(actionResult.ErrorMessage);
            }
            string action = actionResult.Value.ToLowerInvariant();
            if ((action is "play" or "get_play_mode_job" or "cancel_play_mode_job") && (@params["jobId"] != null || @params["waitUntil"] != null))
                return new ErrorResponse("Use job_id and wait_until for Editor readiness.");

            if (action != "play" && p.RefuseIgnored(action, "wait_until", "timeout_seconds") is ErrorResponse ignored)
                return ignored;
            if (
                action == "play"
                && (@params["wait_until"] == null || @params["wait_until"].Type == JTokenType.Null)
                && p.RefuseIgnored(action, "timeout_seconds") is ErrorResponse timeout
            )
                return timeout;

            string nameKey =
                action == "add_tag" || action == "remove_tag" ? "tagName"
                : action == "add_layer" || action == "remove_layer" ? "layerName"
                : null;
            if (nameKey != null)
            {
                JToken nameToken = p.GetRaw(nameKey);
                if (nameToken != null && nameToken.Type != JTokenType.Null && nameToken.Type != JTokenType.String)
                    return new ErrorResponse($"'{nameKey}' must be a string.");
            }
            // Route action
            switch (action)
            {
                // Play Mode Control
                case "play":
                    if (@params["wait_until"] != null && @params["wait_until"].Type != JTokenType.Null)
                        return PlayModeReadiness.Start(@params);
                    return SetPlayMode(true);
                case "pause":
                    try
                    {
                        if (EditorApplication.isPlaying)
                        {
                            EditorApplication.isPaused = !EditorApplication.isPaused;
                            return new SuccessResponse(EditorApplication.isPaused ? "Game paused." : "Game resumed.");
                        }
                        return new ErrorResponse("Cannot pause/resume: Not in play mode.");
                    }
                    catch (Exception e)
                    {
                        return new ErrorResponse($"Error pausing/resuming game: {e.Message}");
                    }
                case "stop":
                    return SetPlayMode(false);

                case "get_play_mode_job":
                    return PlayModeReadiness.Get(@params, false);
                case "cancel_play_mode_job":
                    return PlayModeReadiness.Get(@params, true);
                case "get_game_view_size":
                case "set_game_view_size":
                case "restore_game_view_size":
                    return GameViewSizeControl.Execute(action, @params);

                // Tool Control
                case "set_active_tool":
                    var toolNameResult = p.GetRequired("toolName", "'toolName' parameter required for set_active_tool.");
                    if (!toolNameResult.IsSuccess)
                        return new ErrorResponse(toolNameResult.ErrorMessage);
                    return SetActiveTool(toolNameResult.Value);

                // Tag Management
                case "add_tag":
                    var addTagResult = p.GetRequired("tagName", "'tagName' parameter required for add_tag.");
                    if (!addTagResult.IsSuccess)
                        return new ErrorResponse(addTagResult.ErrorMessage);
                    return AddTag(addTagResult.Value);
                case "remove_tag":
                    var removeTagResult = p.GetRequired("tagName", "'tagName' parameter required for remove_tag.");
                    if (!removeTagResult.IsSuccess)
                        return new ErrorResponse(removeTagResult.ErrorMessage);
                    return RemoveTag(removeTagResult.Value);
                // Layer Management
                case "add_layer":
                    var addLayerResult = p.GetRequired("layerName", "'layerName' parameter required for add_layer.");
                    if (!addLayerResult.IsSuccess)
                        return new ErrorResponse(addLayerResult.ErrorMessage);
                    return AddLayer(addLayerResult.Value);
                case "remove_layer":
                    var removeLayerResult = p.GetRequired("layerName", "'layerName' parameter required for remove_layer.");
                    if (!removeLayerResult.IsSuccess)
                        return new ErrorResponse(removeLayerResult.ErrorMessage);
                    return RemoveLayer(removeLayerResult.Value);
                // Package Deployment
                case "deploy_package":
                    return DeployPackage();
                case "restore_package":
                    return RestorePackage();

                // Undo/Redo
                case "undo":
                {
                    string groupName = Undo.GetCurrentGroupName();
                    Undo.PerformUndo();
                    string message = string.IsNullOrEmpty(groupName) ? "Undo performed (stack may be empty)." : $"Undid: {groupName}";
                    if (EditorApplication.isPlaying)
                        message += " Warning: undo during play mode may have unexpected effects.";
                    return new SuccessResponse(
                        message,
                        new { undone_group = string.IsNullOrEmpty(groupName) ? (string)null : groupName, next_group = Undo.GetCurrentGroupName() }
                    );
                }
                case "redo":
                {
                    Undo.PerformRedo();
                    string nextGroup = Undo.GetCurrentGroupName();
                    string message = "Redo performed.";
                    if (EditorApplication.isPlaying)
                        message += " Warning: redo during play mode may have unexpected effects.";
                    return new SuccessResponse(message, new { current_group = string.IsNullOrEmpty(nextGroup) ? (string)null : nextGroup });
                }

                default:
                    return new ErrorResponse(
                        $"Unknown action: '{action}'. Supported actions: play, pause, stop, get_play_mode_job, cancel_play_mode_job, get_game_view_size, set_game_view_size, restore_game_view_size, set_active_tool, add_tag, remove_tag, add_layer, remove_layer, deploy_package, restore_package, undo, redo. For prefab editing (open/save/close prefab stage), use manage_prefabs. Use MCP resources for reading editor state, project info, tags, layers, selection, windows, prefab stage, and active tool."
                    );
            }
        }

        private static object SetPlayMode(bool target)
        {
            try
            {
                if (!target)
                    PlayModeReadiness.Cancel("Stop requested before readiness was confirmed.");
                bool playing = IsPlaying;
                bool changing = IsChanging;
                bool willPlay = WillPlay;
                // Only a stable observation made before the setter can confirm completion.
                bool completed = playing == target && willPlay == target && !changing;
                bool submitted = !completed && willPlay != target;
                if (submitted)
                {
                    RequestPlay(target);
                    playing = IsPlaying;
                    changing = IsChanging;
                    willPlay = WillPlay;
                }
                string message = completed
                    ? target
                        ? "Already in play mode."
                        : "Already stopped (not in play mode)."
                    : submitted
                        ? "Play mode transition requested; completion is pending."
                        : "Play mode transition already pending.";
                return new SuccessResponse(
                    message,
                    new
                    {
                        status = completed ? "completed" : "pending",
                        requested_state = target ? "play" : "stop",
                        request_submitted = submitted,
                        is_playing = playing,
                        is_changing = changing,
                        is_playing_or_will_change_playmode = willPlay,
                        follow_up = "mcpforunity://editor/state",
                    }
                );
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Error {(target ? "entering" : "stopping")} play mode: {e.Message}");
            }
        }

        // --- Tool Control Methods ---

        private static object SetActiveTool(string toolName)
        {
            try
            {
                Tool targetTool;
                if (Enum.TryParse<Tool>(toolName, true, out targetTool)) // Case-insensitive parse
                {
                    // Check if it's a valid built-in tool
                    if (Enum.IsDefined(typeof(Tool), targetTool) && targetTool != Tool.None && targetTool <= Tool.Custom) // Tool.Custom is the last standard tool
                    {
                        UnityEditor.Tools.current = targetTool;
                        return new SuccessResponse($"Set active tool to '{targetTool}'.");
                    }
                    else
                    {
                        return new ErrorResponse($"Cannot directly set tool to '{toolName}'. It might be None, Custom, or invalid.");
                    }
                }
                else
                {
                    // Potentially try activating a custom tool by name here if needed
                    // This often requires specific editor scripting knowledge for that tool.
                    return new ErrorResponse($"Could not parse '{toolName}' as a standard Unity Tool (View, Move, Rotate, Scale, Rect, Transform, Custom).");
                }
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Error setting active tool: {e.Message}");
            }
        }

        // --- Tag Management Methods ---

        internal static Func<string, byte[]> ReadTagManagerBytes = System.IO.File.ReadAllBytes;
        internal static Action<UnityEngine.Object[], string, bool> SerializeTagManager = InternalEditorUtility.SaveToSerializedFileAndForget;
        internal static Action<string, string, string> ReplaceTagManagerFile = System.IO.File.Replace;

        private static void MutateTagManager(UnityEngine.Object target, Action mutate)
        {
            // Capture the live object, including user edits that have not reached disk.
            string before = EditorJsonUtility.ToJson(target);
            bool wasDirty = EditorUtility.IsDirty(target);
            try
            {
                mutate();
                SaveTagManager(target);
            }
            catch (Exception failure)
            {
                try
                {
                    EditorJsonUtility.FromJsonOverwrite(before, target);
                    if (wasDirty)
                        EditorUtility.SetDirty(target);
                    else
                        EditorUtility.ClearDirty(target);
                    if (EditorJsonUtility.ToJson(target) != before || EditorUtility.IsDirty(target) != wasDirty)
                        throw new InvalidOperationException("The restored TagManager state did not match its snapshot.");
                }
                catch (Exception recovery)
                {
                    throw new AggregateException("TagManager recovery was incomplete; inspect the live project settings before retrying.", failure, recovery);
                }
                throw;
            }
        }

        private static void SaveTagManager(UnityEngine.Object target = null)
        {
            string root = System.IO.Path.GetDirectoryName(Application.dataPath);
            string physical = MCPForUnity.Runtime.Helpers.SafePathUtility.ResolveWithinRoot(root, "ProjectSettings/TagManager.asset");
            UnityEngine.Object[] settings = target == null ? AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/TagManager.asset") : new[] { target };
            if (settings.Length != 1)
                throw new InvalidOperationException("Exactly one TagManager settings object is required.");
            byte[] before = ReadTagManagerBytes(physical);
            string temporary = MCPForUnity.Runtime.Helpers.SafePathUtility.ResolveWithinRoot(
                root,
                "ProjectSettings/.mcp-tag-manager-" + Guid.NewGuid().ToString("N") + ".tmp"
            );
            if (System.IO.File.Exists(temporary) || System.IO.Directory.Exists(temporary))
                throw new System.IO.IOException("The temporary settings path is occupied.");
            bool committed = false;
            try
            {
                UnityEngine.Object[] copies = null;
                try
                {
                    // Project-setting GUIDs are not persisted by SaveAssetIfDirty. Serialize a
                    // detached copy so saving this file never flushes unrelated dirty assets.
                    copies = InternalEditorUtility.LoadSerializedFileAndForget(physical);
                    if (
                        copies.Length != 1
                        || copies[0] == null
                        || EditorUtility.IsPersistent(copies[0])
                        || copies[0] == settings[0]
                        || copies[0].GetType() != settings[0].GetType()
                    )
                        throw new InvalidOperationException("Could not create an isolated TagManager serialization copy.");
                    EditorUtility.CopySerialized(settings[0], copies[0]);
                    SerializeTagManager(copies, temporary, true);
                }
                finally
                {
                    if (copies != null)
                        foreach (UnityEngine.Object copy in copies)
                            if (copy != null && !EditorUtility.IsPersistent(copy) && copy != settings[0])
                                UnityEngine.Object.DestroyImmediate(copy);
                }
                MCPForUnity.Runtime.Helpers.SafePathUtility.ResolveWithinRoot(root, temporary);
                if (!System.IO.File.Exists(temporary))
                    throw new System.IO.IOException("TagManager serialization did not produce a file.");
                MCPForUnity.Runtime.Helpers.SafePathUtility.ResolveWithinRoot(root, physical);
                if (!System.Linq.Enumerable.SequenceEqual(before, ReadTagManagerBytes(physical)))
                    throw new System.IO.IOException("TagManager changed while preparing its save.");
                // Complete all native cleanup before the irreversible atomic replacement.
                // Failure before that boundary restores the live dirty state in MutateTagManager.
                EditorUtility.ClearDirty(settings[0]);
                ReplaceTagManagerFile(temporary, physical, null);
                committed = true;
            }
            finally
            {
                if (!committed)
                {
                    MCPForUnity.Runtime.Helpers.SafePathUtility.ResolveWithinRoot(root, temporary);
                    if (System.IO.File.Exists(temporary))
                        System.IO.File.Delete(temporary);
                }
            }
        }

        private static object AddTag(string tagName)
        {
            if (string.IsNullOrWhiteSpace(tagName))
                return new ErrorResponse("Tag name cannot be empty or whitespace.");

            // Check if tag already exists
            if (System.Linq.Enumerable.Contains(InternalEditorUtility.tags, tagName))
            {
                return new ErrorResponse($"Tag '{tagName}' already exists.");
            }

            try
            {
                using var tagManager = GetTagManager();
                if (tagManager == null)
                    return new ErrorResponse("Could not access TagManager asset.");
                MutateTagManager(tagManager.targetObject, () => InternalEditorUtility.AddTag(tagName));
                return new SuccessResponse($"Tag '{tagName}' added successfully.");
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Failed to add tag '{tagName}': {e.Message}");
            }
        }

        private static object RemoveTag(string tagName)
        {
            if (string.IsNullOrWhiteSpace(tagName))
                return new ErrorResponse("Tag name cannot be empty or whitespace.");
            if (tagName.Equals("Untagged", StringComparison.OrdinalIgnoreCase))
                return new ErrorResponse("Cannot remove the built-in 'Untagged' tag.");

            // Check if tag exists before attempting removal
            if (!System.Linq.Enumerable.Contains(InternalEditorUtility.tags, tagName))
            {
                return new ErrorResponse($"Tag '{tagName}' does not exist.");
            }

            try
            {
                using var tagManager = GetTagManager();
                if (tagManager == null)
                    return new ErrorResponse("Could not access TagManager asset.");
                MutateTagManager(tagManager.targetObject, () => InternalEditorUtility.RemoveTag(tagName));
                return new SuccessResponse($"Tag '{tagName}' removed successfully.");
            }
            catch (Exception e)
            {
                // Catch potential issues if the tag is somehow in use or removal fails
                return new ErrorResponse($"Failed to remove tag '{tagName}': {e.Message}");
            }
        }

        // --- Layer Management Methods ---

        private static object AddLayer(string layerName)
        {
            if (string.IsNullOrWhiteSpace(layerName))
                return new ErrorResponse("Layer name cannot be empty or whitespace.");

            try
            {
                // Access the TagManager asset
                using var tagManager = GetTagManager();
                if (tagManager == null)
                    return new ErrorResponse("Could not access TagManager asset.");

                using var layersProp = tagManager.FindProperty("layers");
                if (layersProp == null || !layersProp.isArray)
                    return new ErrorResponse("Could not find 'layers' property in TagManager.");

                // Check all names before assigning the first available user slot.
                int firstEmptyUserLayer = -1;
                for (int i = 0; i < TotalLayerCount; i++)
                {
                    using var layerSP = layersProp.GetArrayElementAtIndex(i);
                    if (layerSP == null)
                        continue;
                    string currentName = layerSP.stringValue;
                    if (layerName.Equals(currentName, StringComparison.OrdinalIgnoreCase))
                    {
                        return new ErrorResponse($"Layer '{layerName}' already exists at index {i}.");
                    }
                    if (firstEmptyUserLayer == -1 && i >= FirstUserLayerIndex && string.IsNullOrEmpty(currentName))
                        firstEmptyUserLayer = i;
                }

                if (firstEmptyUserLayer == -1)
                {
                    return new ErrorResponse("No empty User Layer slots available (8-31 are full).");
                }

                MutateTagManager(tagManager.targetObject, () =>
                {
                    using var targetLayerSP = layersProp.GetArrayElementAtIndex(firstEmptyUserLayer);
                    targetLayerSP.stringValue = layerName;
                    tagManager.ApplyModifiedProperties();
                });
                return new SuccessResponse($"Layer '{layerName}' added successfully to slot {firstEmptyUserLayer}.");
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Failed to add layer '{layerName}': {e.Message}");
            }
        }

        private static object RemoveLayer(string layerName)
        {
            if (string.IsNullOrWhiteSpace(layerName))
                return new ErrorResponse("Layer name cannot be empty or whitespace.");

            try
            {
                // Access the TagManager asset
                using var tagManager = GetTagManager();
                if (tagManager == null)
                    return new ErrorResponse("Could not access TagManager asset.");

                using var layersProp = tagManager.FindProperty("layers");
                if (layersProp == null || !layersProp.isArray)
                    return new ErrorResponse("Could not find 'layers' property in TagManager.");

                // Find the layer by name (must be user layer)
                int layerIndexToRemove = -1;
                for (int i = FirstUserLayerIndex; i < TotalLayerCount; i++) // Start from user layers
                {
                    using var layerSP = layersProp.GetArrayElementAtIndex(i);
                    // Case-insensitive comparison is safer
                    if (layerSP != null && layerName.Equals(layerSP.stringValue, StringComparison.OrdinalIgnoreCase))
                    {
                        layerIndexToRemove = i;
                        break;
                    }
                }

                if (layerIndexToRemove == -1)
                {
                    return new ErrorResponse($"User layer '{layerName}' not found.");
                }

                MutateTagManager(tagManager.targetObject, () =>
                {
                    using var targetLayerSP = layersProp.GetArrayElementAtIndex(layerIndexToRemove);
                    targetLayerSP.stringValue = string.Empty;
                    tagManager.ApplyModifiedProperties();
                });
                return new SuccessResponse($"Layer '{layerName}' (slot {layerIndexToRemove}) removed successfully.");
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Failed to remove layer '{layerName}': {e.Message}");
            }
        }

        // --- Package Deployment Methods ---

        private static object DeployPackage()
        {
            try
            {
                if (!HasPackageReplacementConsent())
                    return new ErrorResponse("Package deployment requires an enabled explicit manage_packages consent grant in the Tools panel.");
                var result = MCPServiceLocator.Deployment.DeployFromStoredSource();
                if (!result.Success)
                    return new ErrorResponse(result.Message);

                return new SuccessResponse(
                    result.Message,
                    new
                    {
                        source_path = result.SourcePath,
                        target_path = result.TargetPath,
                        backup_path = result.BackupPath,
                    }
                );
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Deploy failed: {e.Message}");
            }
        }

        private static object RestorePackage()
        {
            try
            {
                if (!HasPackageReplacementConsent())
                    return new ErrorResponse("Package restoration requires an enabled explicit manage_packages consent grant in the Tools panel.");
                var result = MCPServiceLocator.Deployment.RestoreLastBackup();
                if (!result.Success)
                    return new ErrorResponse(result.Message);

                return new SuccessResponse(result.Message, new { target_path = result.TargetPath, backup_path = result.BackupPath });
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Restore failed: {e.Message}");
            }
        }

        private static bool HasPackageReplacementConsent()
        {
            // These actions replace executable package code through an otherwise ordinary
            // editor tool. Reuse the package-management consent without granting it here.
            var status = MCPServiceLocator.ToolConsent.GetStatus("manage_packages");
            return status.HasGrant && status.Enabled && !status.RequiresExplicitGrant && status.ErrorCode == null;
        }

        // --- Helper Methods ---

        /// <summary>
        /// Gets the SerializedObject for the TagManager asset.
        /// </summary>
        private static SerializedObject GetTagManager()
        {
            try
            {
                // Load the TagManager asset from the ProjectSettings folder
                UnityEngine.Object[] tagManagerAssets = AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/TagManager.asset");
                if (tagManagerAssets == null || tagManagerAssets.Length == 0)
                {
                    McpLog.Error("[ManageEditor] TagManager.asset not found in ProjectSettings.");
                    return null;
                }
                // The first object in the asset file should be the TagManager
                return new SerializedObject(tagManagerAssets[0]);
            }
            catch (Exception e)
            {
                McpLog.Error($"[ManageEditor] Error accessing TagManager.asset: {e.Message}");
                return null;
            }
        }

        // --- Example Implementations for Settings ---
        /*
        private static object SetGameViewResolution(int width, int height) { ... }
        private static object SetQualityLevel(JToken qualityLevelToken) { ... }
        */
    }
}

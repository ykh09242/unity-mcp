#nullable disable
using System;
using System.Linq;
using MCPForUnity.Editor.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditorInternal;
using UnityEngine;

namespace MCPForUnity.Editor.Tools.GameObjects
{
    internal static class GameObjectCreate
    {
        internal static Func<GameObject, string, GameObject> SavePrefabForCreation = (gameObject, path) =>
            PrefabUtility.SaveAsPrefabAssetAndConnect(gameObject, path, InteractionMode.UserAction);

        private static ErrorResponse CheckPrefabDestination(string path)
        {
            if (AssetPathUtility.IsAssetDestinationOccupied(path))
                return new ErrorResponse(
                    $"Prefab destination '{path}' already exists. Choose an unused path or use the dedicated prefab tool for replacement."
                );
            return null;
        }

        internal static object Handle(JObject @params)
        {
            GameObject createdObject = null;
            string createdTag = null;
            object result = null;
            var observations = new PostEditVerification.Batch();
            using var bindings = new ComponentOps.BindingTransaction();
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            try
            {
                result = Create(@params, ref createdObject, ref createdTag, observations);
            }
            finally
            {
                Undo.FlushUndoRecordObjects();
                if (result is SuccessResponse)
                {
                    Undo.CollapseUndoOperations(group);
                    bindings.Commit();
                    Undo.IncrementCurrentGroup();
                }
                else
                {
                    try
                    {
                        Undo.RevertAllDownToGroup(group);
                        if (createdObject != null)
                            UnityEngine.Object.DestroyImmediate(createdObject);
                    }
                    finally
                    {
                        // Only the tag allocated by this request is owned by this rollback.
                        if (createdTag != null && InternalEditorUtility.tags.Contains(createdTag))
                            InternalEditorUtility.RemoveTag(createdTag);
                    }
                }
            }
            return PostEditVerification.Attach(result, observations.Observe());
        }

        private static object Create(JObject @params, ref GameObject newGo, ref string createdTag, PostEditVerification.Batch observations)
        {
            string name = @params["name"]?.ToString();
            if (string.IsNullOrWhiteSpace(name))
            {
                return new ErrorResponse("'name' parameter is required for 'create' action.");
            }

            // Get prefab creation parameters
            bool saveAsPrefab = @params["saveAsPrefab"]?.ReadScalar<bool?>() ?? false;
            string prefabPath = @params["prefabPath"]?.ToString();
            if (
                saveAsPrefab
                && (@params["prefabPath"] == null || @params["prefabPath"].Type == JTokenType.Null)
                && @params["prefabFolder"]?.Type == JTokenType.String
            )
            {
                string folder = (string)@params["prefabFolder"];
                if (string.IsNullOrWhiteSpace(folder) || name.IndexOfAny(new[] { '/', '\\' }) >= 0)
                    return new ErrorResponse("Saving to a prefab folder requires a nonblank folder and a single file name.");
                prefabPath = folder.Replace('\\', '/').TrimEnd('/') + "/" + name + ".prefab";
            }
            string tag = @params["tag"]?.ToString();
            string primitiveType = @params["primitiveType"]?.ToString();
            bool? setActive = @params["setActive"]?.ReadScalar<bool?>();
            bool? isStatic = @params["isStatic"]?.ReadScalar<bool?>();
            string layerName = @params["layer"]?.ToString();
            int layerId = string.IsNullOrEmpty(layerName) ? -1 : LayerMask.NameToLayer(layerName);
            if (!string.IsNullOrEmpty(layerName) && layerId == -1)
                return new ErrorResponse($"Invalid layer specified: '{layerName}'. Use a valid layer name.");

            Vector3? position;
            Vector3? rotation;
            Vector3? scale;
            GameObjectTransformOptions transformOptions;
            try
            {
                position = ManageGameObjectCommon.ReadOptionalVector3(@params, "position");
                rotation = ManageGameObjectCommon.ReadOptionalVector3(@params, "rotation");
                scale = ManageGameObjectCommon.ReadOptionalVector3(@params, "scale");
                var transformError = GameObjectTransformOptions.Read(@params, out transformOptions);
                if (transformError != null)
                    return transformError;
                ManageGameObjectCommon.ValidateComponentParameters(@params, validateRemovals: false);
            }
            catch (ArgumentException e)
            {
                return new ErrorResponse(e.Message);
            }

            if (saveAsPrefab && string.IsNullOrEmpty(prefabPath))
            {
                return new ErrorResponse("'prefabPath' is required when 'saveAsPrefab' is true and creating a new object.");
            }

            if (saveAsPrefab)
            {
                try
                {
                    if (!prefabPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                        return new ErrorResponse("A prefab destination must end with .prefab.");
                    prefabPath = AssetPathUtility.GetContainedAssetPath(prefabPath);
                    var collision = CheckPrefabDestination(prefabPath);
                    if (collision != null)
                        return collision;
                }
                catch (Exception e)
                {
                    return new ErrorResponse($"Invalid prefab path: {e.Message}");
                }
            }

            // --- Try Instantiating Prefab First ---
            string originalPrefabPath = prefabPath;
            if (!saveAsPrefab && !string.IsNullOrEmpty(prefabPath))
            {
                string extension = System.IO.Path.GetExtension(prefabPath);

                if (!prefabPath.Contains("/") && (string.IsNullOrEmpty(extension) || extension.Equals(".prefab", StringComparison.OrdinalIgnoreCase)))
                {
                    string prefabNameOnly = prefabPath;
                    McpLog.Info($"[ManageGameObject.Create] Searching for prefab named: '{prefabNameOnly}'");
                    string[] guids = AssetDatabase.FindAssets($"t:Prefab {prefabNameOnly}");
                    if (guids.Length == 0)
                    {
                        return new ErrorResponse($"Prefab named '{prefabNameOnly}' not found anywhere in the project.");
                    }
                    else if (guids.Length > 1)
                    {
                        string foundPaths = string.Join(", ", guids.Select(g => AssetPathUtility.GetAssetPathFromGuid(g, allowPackages: true)));
                        return new ErrorResponse(
                            $"Multiple prefabs found matching name '{prefabNameOnly}': {foundPaths}. Please provide a more specific path."
                        );
                    }
                    else
                    {
                        prefabPath = AssetPathUtility.GetAssetPathFromGuid(guids[0], allowPackages: true);
                        McpLog.Info($"[ManageGameObject.Create] Found unique prefab at path: '{prefabPath}'");
                    }
                }
                else if (prefabPath.Contains("/") && string.IsNullOrEmpty(extension))
                {
                    McpLog.Warn(
                        $"[ManageGameObject.Create] Provided prefabPath '{prefabPath}' has no extension. Assuming it's a prefab and appending .prefab."
                    );
                    prefabPath += ".prefab";
                }
                else if (!prefabPath.Contains("/") && !string.IsNullOrEmpty(extension) && !extension.Equals(".prefab", StringComparison.OrdinalIgnoreCase))
                {
                    string fileName = prefabPath;
                    string fileNameWithoutExtension = System.IO.Path.GetFileNameWithoutExtension(fileName);
                    McpLog.Info($"[ManageGameObject.Create] Searching for asset file named: '{fileName}'");

                    string[] guids = AssetDatabase.FindAssets(fileNameWithoutExtension);
                    var matches = guids
                        .Select(g => AssetPathUtility.GetAssetPathFromGuid(g, allowPackages: true))
                        .Where(p => p.EndsWith("/" + fileName, StringComparison.OrdinalIgnoreCase) || p.Equals(fileName, StringComparison.OrdinalIgnoreCase))
                        .ToArray();

                    if (matches.Length == 0)
                    {
                        return new ErrorResponse($"Asset file '{fileName}' not found anywhere in the project.");
                    }
                    else if (matches.Length > 1)
                    {
                        string foundPaths = string.Join(", ", matches);
                        return new ErrorResponse($"Multiple assets found matching file name '{fileName}': {foundPaths}. Please provide a more specific path.");
                    }
                    else
                    {
                        prefabPath = matches[0];
                        McpLog.Info($"[ManageGameObject.Create] Found unique asset at path: '{prefabPath}'");
                    }
                }

                prefabPath = AssetPathUtility.GetAssetReferencePath(prefabPath, allowPackages: true);
                GameObject prefabAsset = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                if (prefabAsset != null)
                {
                    try
                    {
                        ManageGameObjectCommon.ValidateComponentParameters(@params, validateRemovals: false, componentSource: prefabAsset);
                        newGo = PrefabUtility.InstantiatePrefab(prefabAsset) as GameObject;

                        if (newGo == null)
                        {
                            McpLog.Error(
                                $"[ManageGameObject.Create] Failed to instantiate prefab at '{prefabPath}', asset might be corrupted or not a GameObject."
                            );
                            return new ErrorResponse($"Failed to instantiate prefab at '{prefabPath}'.");
                        }
                        if (!string.IsNullOrEmpty(name))
                        {
                            newGo.name = name;
                        }
                        MCPForUnity.Editor.Helpers.SceneEditing.MoveToStage(newGo, transformOptions.Parent);
                        Undo.RegisterCreatedObjectUndo(newGo, $"Instantiate Prefab '{prefabAsset.name}' as '{newGo.name}'");
                        McpLog.Info($"[ManageGameObject.Create] Instantiated prefab '{prefabAsset.name}' from path '{prefabPath}' as '{newGo.name}'.");
                    }
                    catch (Exception e)
                    {
                        return new ErrorResponse($"Error instantiating prefab '{prefabPath}': {e.Message}");
                    }
                }
                else
                {
                    return new ErrorResponse($"Asset not found or not a GameObject at path: '{prefabPath}'.");
                }
            }

            // --- Fallback: Create Primitive or Empty GameObject ---
            bool createdNewObject = false;
            if (newGo == null)
            {
                if (!string.IsNullOrEmpty(primitiveType))
                {
                    try
                    {
                        PrimitiveType type = (PrimitiveType)Enum.Parse(typeof(PrimitiveType), primitiveType, true);
                        newGo = GameObject.CreatePrimitive(type);
                        if (!string.IsNullOrEmpty(name))
                        {
                            newGo.name = name;
                        }
                        else
                        {
                            UnityEngine.Object.DestroyImmediate(newGo);
                            return new ErrorResponse("'name' parameter is required when creating a primitive.");
                        }
                        createdNewObject = true;
                    }
                    catch (ArgumentException)
                    {
                        return new ErrorResponse(
                            $"Invalid primitive type: '{primitiveType}'. Valid types: {string.Join(", ", Enum.GetNames(typeof(PrimitiveType)))}"
                        );
                    }
                    catch (Exception e)
                    {
                        return new ErrorResponse($"Failed to create primitive '{primitiveType}': {e.Message}");
                    }
                }
                else
                {
                    if (string.IsNullOrEmpty(name))
                    {
                        return new ErrorResponse("'name' parameter is required for 'create' action when not instantiating a prefab or creating a primitive.");
                    }
                    newGo = new GameObject(name);
                    createdNewObject = true;
                }

                if (createdNewObject)
                {
                    MCPForUnity.Editor.Helpers.SceneEditing.MoveToStage(newGo, transformOptions.Parent);
                    Undo.RegisterCreatedObjectUndo(newGo, $"Create GameObject '{newGo.name}'");
                }
            }

            if (newGo == null)
            {
                return new ErrorResponse("Failed to create or instantiate the GameObject.");
            }

            try
            {
                // Validate against the primitive's native components before applying fields or allocating tags.
                var plannedTypes = ManageGameObjectCommon.ValidateComponentParameters(@params, validateRemovals: false, componentSource: newGo);
                var propertyError = GameObjectComponentHelpers.ValidateModifyPropertyTargets(newGo, @params["componentProperties"] as JObject, plannedTypes);
                if (propertyError != null)
                    return propertyError;
            }
            catch (ArgumentException e)
            {
                UnityEngine.Object.DestroyImmediate(newGo);
                return new ErrorResponse(e.Message);
            }

            Undo.RecordObject(newGo.transform, "Set GameObject Transform");
            Undo.RecordObject(newGo, "Set GameObject Properties");

            if (setActive.HasValue && newGo.activeSelf != setActive.Value)
            {
                newGo.SetActive(setActive.Value);
            }

            transformOptions.Apply(newGo.transform, position, rotation, scale);

            if (isStatic.HasValue)
                GameObjectUtility.SetStaticEditorFlags(newGo, isStatic.Value ? (StaticEditorFlags)~0 : 0);

            // Set Tag
            if (!string.IsNullOrEmpty(tag))
            {
                if (tag != "Untagged" && !System.Linq.Enumerable.Contains(InternalEditorUtility.tags, tag))
                {
                    McpLog.Info($"[ManageGameObject.Create] Tag '{tag}' not found. Creating it.");
                    try
                    {
                        createdTag = tag;
                        InternalEditorUtility.AddTag(tag);
                    }
                    catch (Exception ex)
                    {
                        UnityEngine.Object.DestroyImmediate(newGo);
                        return new ErrorResponse($"Failed to create tag '{tag}': {ex.Message}.");
                    }
                }

                try
                {
                    newGo.tag = tag;
                }
                catch (Exception ex)
                {
                    UnityEngine.Object.DestroyImmediate(newGo);
                    return new ErrorResponse($"Failed to set tag to '{tag}' during creation: {ex.Message}.");
                }
            }

            // Set Layer
            if (layerId != -1)
                newGo.layer = layerId;

            // Add Components
            if (@params["componentsToAdd"] is JArray componentsToAddArray)
            {
                foreach (var compToken in componentsToAddArray)
                {
                    string typeName = null;
                    JObject properties = null;

                    if (compToken.Type == JTokenType.String)
                    {
                        typeName = compToken.ToString();
                    }
                    else if (compToken is JObject compObj)
                    {
                        typeName = compObj["typeName"]?.ToString();
                        properties = compObj["properties"] as JObject;
                    }

                    if (!string.IsNullOrEmpty(typeName))
                    {
                        var addResult = GameObjectComponentHelpers.AddComponentInternal(newGo, typeName, properties, observations);
                        if (addResult != null)
                        {
                            UnityEngine.Object.DestroyImmediate(newGo);
                            return addResult;
                        }
                    }
                    else
                    {
                        McpLog.Warn($"[ManageGameObject] Invalid component format in componentsToAdd: {compToken}");
                    }
                }
            }

            // Set Component Properties (same "componentProperties" argument 'modify' consumes,
            // applied here so it also works at creation time)
            var componentPropertiesError = GameObjectComponentHelpers.ApplyComponentProperties(
                newGo,
                @params["componentProperties"] as JObject,
                out _,
                observations
            );
            if (componentPropertiesError != null)
            {
                UnityEngine.Object.DestroyImmediate(newGo);
                return componentPropertiesError;
            }

            if (PrefabUtility.IsPartOfPrefabInstance(newGo))
                PrefabUtility.RecordPrefabInstancePropertyModifications(newGo);

            // Save as Prefab ONLY if we *created* a new object AND saveAsPrefab is true
            using var folders = new AssetFolderScope();
            GameObject finalInstance = newGo;
            if (createdNewObject && saveAsPrefab)
            {
                string finalPrefabPath = prefabPath;
                if (!finalPrefabPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                {
                    McpLog.Info($"[ManageGameObject.Create] Appending .prefab extension to save path: '{finalPrefabPath}' -> '{finalPrefabPath}.prefab'");
                    finalPrefabPath += ".prefab";
                }

                try
                {
                    folders.EnsureParentDirectory(finalPrefabPath);

                    var collision = CheckPrefabDestination(finalPrefabPath);
                    if (collision != null)
                        return collision;
                    GameObject prefabAsset = SavePrefabForCreation(newGo, finalPrefabPath);

                    if (prefabAsset == null)
                    {
                        UnityEngine.Object.DestroyImmediate(newGo);
                        return new ErrorResponse($"Failed to save GameObject '{name}' as prefab at '{finalPrefabPath}'. Check path and permissions.");
                    }
                    McpLog.Info($"[ManageGameObject.Create] GameObject '{name}' saved as prefab to '{finalPrefabPath}' and instance connected.");
                }
                catch (Exception e)
                {
                    UnityEngine.Object.DestroyImmediate(newGo);
                    return new ErrorResponse($"Error saving prefab '{finalPrefabPath}': {e.Message}");
                }
            }

            Selection.activeGameObject = finalInstance;

            string messagePrefabPath = originalPrefabPath;
            if (finalInstance != null)
            {
                GameObject prefabSource = PrefabUtility.GetCorrespondingObjectFromSource(finalInstance);
                messagePrefabPath = AssetDatabase.GetAssetPath(prefabSource != null ? prefabSource : finalInstance);
            }

            string successMessage;
            if (!createdNewObject && !string.IsNullOrEmpty(messagePrefabPath))
            {
                successMessage = $"Prefab '{messagePrefabPath}' instantiated successfully as '{finalInstance.name}'.";
            }
            else if (createdNewObject && saveAsPrefab && !string.IsNullOrEmpty(messagePrefabPath))
            {
                successMessage = $"GameObject '{finalInstance.name}' created and saved as prefab to '{messagePrefabPath}'.";
            }
            else
            {
                successMessage = $"GameObject '{finalInstance.name}' created successfully in scene.";
            }

            var response = new SuccessResponse(successMessage, Helpers.GameObjectSerializer.GetGameObjectData(finalInstance));
            folders.Complete();
            return response;
        }
    }
}

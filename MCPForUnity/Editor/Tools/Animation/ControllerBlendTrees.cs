using System;
using System.Collections.Generic;
using System.Linq;
using MCPForUnity.Editor.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace MCPForUnity.Editor.Tools.Animation
{
    internal static class ControllerBlendTrees
    {
        // Other controllers may point directly to subassets through synchronized
        // layer overrides even when no ordinary state references them.
        internal static void KeepSharedSubAssets(AnimatorController controller, HashSet<UnityEngine.Object> removing)
        {
            bool CandidatesRemain() => removing.Any(item => item is BlendTree || item is StateMachineBehaviour);
            if (!CandidatesRemain())
                return;
            string owner = AssetDatabase.GetAssetPath(controller);
            void Preserve(Motion motion)
            {
                if (motion is BlendTree tree && removing.Remove(tree))
                    foreach (var child in tree.children)
                        Preserve(child.motion);
            }
            void Inspect(UnityEngine.Object item)
            {
                if (removing.Contains(item))
                    return;
                if (item is AnimatorController || item is ScriptableObject)
                {
                    using var serialized = new SerializedObject(item);
                    using var property = serialized.GetIterator();
                    int visits = 0;
                    bool children = true;
                    while (property.Next(children))
                    {
                        // Do not follow object references or cycle indefinitely in
                        // polymorphic data. Keep uncertain candidates on exhaustion.
                        if (++visits > 65536)
                        {
                            removing.RemoveWhere(candidate => candidate is BlendTree || candidate is StateMachineBehaviour);
                            return;
                        }
                        children = property.propertyType == SerializedPropertyType.Generic || property.propertyType == SerializedPropertyType.ManagedReference;
                        if (property.propertyType != SerializedPropertyType.ObjectReference)
                            continue;
                        var target = property.objectReferenceValue;
                        if (target is StateMachineBehaviour)
                            removing.Remove(target);
                        else if (target is BlendTree motion)
                            Preserve(motion);
                    }
                }
                if (item is AnimatorStateMachine machine)
                    foreach (var behaviour in machine.behaviours)
                        removing.Remove(behaviour);
                if (item is AnimatorState state)
                {
                    Preserve(state.motion);
                    foreach (var behaviour in state.behaviours)
                        removing.Remove(behaviour);
                }
                if (item is BlendTree tree)
                    foreach (var child in tree.children)
                        Preserve(child.motion);
            }
            foreach (var state in UnityEngine.Resources.FindObjectsOfTypeAll<AnimatorState>())
                Inspect(state);
            foreach (var tree in UnityEngine.Resources.FindObjectsOfTypeAll<BlendTree>())
                Inspect(tree);
            foreach (var machine in UnityEngine.Resources.FindObjectsOfTypeAll<AnimatorStateMachine>())
                Inspect(machine);
            foreach (var other in UnityEngine.Resources.FindObjectsOfTypeAll<AnimatorController>())
                Inspect(other);
            if (!CandidatesRemain())
                return;
            foreach (var item in AssetDatabase.LoadAllAssetsAtPath(owner).OfType<ScriptableObject>())
                Inspect(item);
            // The dependency database cannot see unsaved reference additions.
            foreach (var item in UnityEngine.Resources.FindObjectsOfTypeAll<ScriptableObject>())
                if (EditorUtility.IsPersistent(item) && EditorUtility.IsDirty(item))
                    Inspect(item);
            if (!CandidatesRemain())
                return;
            // File dependencies narrow the search. Inspect actual object references,
            // since another asset may retain just one nested tree from this controller.
            var paths = AssetDatabase
                .FindAssets("t:AnimatorController t:ScriptableObject")
                .Select(AssetDatabase.GUIDToAssetPath)
                .Where(path => path != owner && !string.IsNullOrEmpty(path))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            const int batchSize = 128;
            for (int offset = 0; offset < paths.Length && CandidatesRemain(); offset += batchSize)
            {
                var batch = new string[Math.Min(batchSize, paths.Length - offset)];
                Array.Copy(paths, offset, batch, 0, batch.Length);
                if (!AssetDatabase.GetDependencies(batch, false).Contains(owner))
                    continue;
                foreach (string path in batch)
                {
                    if (!AssetDatabase.GetDependencies(path, false).Contains(owner))
                        continue;
                    foreach (var item in AssetDatabase.LoadAllAssetsAtPath(path))
                    {
                        if (item == null || EditorUtility.IsDirty(item))
                        {
                            // A missing object or an unsaved edit may hide the saved
                            // reference, including one on a native state or blend tree.
                            removing.RemoveWhere(candidate => candidate is BlendTree || candidate is StateMachineBehaviour);
                            return;
                        }
                        Inspect(item);
                    }
                }
            }
        }

        public static object CreateBlendTree1D(JObject @params)
        {
            string controllerPath = @params["controllerPath"]?.ToString();
            if (string.IsNullOrEmpty(controllerPath))
                return new { success = false, message = "'controllerPath' is required" };

            ValidateStringToken(@params["controllerPath"], "controllerPath");
            controllerPath = AssetPathUtility.GetContainedAssetPath(controllerPath);
            if (controllerPath == null)
                return new { success = false, message = "Invalid asset path" };

            var controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(controllerPath);
            if (controller == null)
                return new { success = false, message = $"AnimatorController not found at '{controllerPath}'" };

            string stateName = @params["stateName"]?.ToString();
            if (string.IsNullOrEmpty(stateName))
                return new { success = false, message = "'stateName' is required" };

            string blendParameter = @params["blendParameter"]?.ToString();
            if (string.IsNullOrEmpty(blendParameter))
                return new { success = false, message = "'blendParameter' is required" };

            int layerIndex = ControllerCreate.TargetLayer(@params, controller);
            ValidateStringToken(@params["stateName"], "stateName");
            ValidateStringToken(@params["blendParameter"], "blendParameter");

            var layers = controller.layers;
            if (layerIndex < 0 || layerIndex >= layers.Length)
                return new { success = false, message = $"Layer index {layerIndex} out of range (0-{layers.Length - 1})" };

            if (ControllerCreate.LayerEditError(layers[layerIndex]) is string layerError)
                return new ErrorResponse(layerError);
            var stateMachine = layers[layerIndex].stateMachine;

            foreach (var existingState in stateMachine.states)
            {
                if (existingState.state.name == stateName)
                    return new { success = false, message = $"State '{stateName}' already exists in layer {layerIndex}" };
            }

            if (AssetPathUtility.PendingAssetEdits(controller) is string pending)
                return new { success = false, message = pending };
            Undo.RecordObject(controller, "Create Blend Tree 1D");
            var state = stateMachine.AddState(stateName);
            var blendTree = new BlendTree
            {
                name = stateName,
                blendType = BlendTreeType.Simple1D,
                blendParameter = blendParameter,
                useAutomaticThresholds = false,
                hideFlags = HideFlags.HideInHierarchy,
            };

            AssetDatabase.AddObjectToAsset(blendTree, controller);
            Undo.RegisterCreatedObjectUndo(blendTree, "Create Blend Tree");
            state.motion = blendTree;

            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssetIfDirty(controller);

            return new
            {
                success = true,
                message = $"Created 1D blend tree state '{stateName}' in '{controllerPath}'",
                data = new
                {
                    controllerPath,
                    stateName,
                    layerIndex,
                    blendParameter,
                    blendType = "Simple1D",
                    verification = AnimationObservation.Object(blendTree, controllerPath, "m_Name", "m_BlendParameter", "m_Childs"),
                },
            };
        }

        public static object CreateBlendTree2D(JObject @params)
        {
            string controllerPath = @params["controllerPath"]?.ToString();
            if (string.IsNullOrEmpty(controllerPath))
                return new { success = false, message = "'controllerPath' is required" };

            ValidateStringToken(@params["controllerPath"], "controllerPath");
            controllerPath = AssetPathUtility.GetContainedAssetPath(controllerPath);
            if (controllerPath == null)
                return new { success = false, message = "Invalid asset path" };

            var controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(controllerPath);
            if (controller == null)
                return new { success = false, message = $"AnimatorController not found at '{controllerPath}'" };

            string stateName = @params["stateName"]?.ToString();
            if (string.IsNullOrEmpty(stateName))
                return new { success = false, message = "'stateName' is required" };

            string blendParameterX = @params["blendParameterX"]?.ToString();
            string blendParameterY = @params["blendParameterY"]?.ToString();
            if (string.IsNullOrEmpty(blendParameterX) || string.IsNullOrEmpty(blendParameterY))
                return new { success = false, message = "'blendParameterX' and 'blendParameterY' are required" };

            int layerIndex = ControllerCreate.TargetLayer(@params, controller);
            var blendTypeToken = @params["blendType"];
            // A null string in a JObject also serializes as JSON null.
            bool useDefault =
                blendTypeToken == null || blendTypeToken.Type == JTokenType.Null || blendTypeToken is JValue { Type: JTokenType.String, Value: null };
            string blendTypeStr = useDefault ? "simpledirectional2d" : blendTypeToken.ToString().ToLowerInvariant();

            BlendTreeType? requestedBlendType = blendTypeStr switch
            {
                "simpledirectional2d" => BlendTreeType.SimpleDirectional2D,
                "freeformdirectional2d" => BlendTreeType.FreeformDirectional2D,
                "freeformcartesian2d" => BlendTreeType.FreeformCartesian2D,
                _ => null,
            };
            if (!requestedBlendType.HasValue)
                return new { success = false, message = "'blendType' must be SimpleDirectional2D, FreeformDirectional2D, or FreeformCartesian2D" };
            BlendTreeType blendType = requestedBlendType.Value;
            ValidateStringToken(@params["stateName"], "stateName");
            ValidateStringToken(@params["blendParameterX"], "blendParameterX");
            ValidateStringToken(@params["blendParameterY"], "blendParameterY");

            var layers = controller.layers;
            if (layerIndex < 0 || layerIndex >= layers.Length)
                return new { success = false, message = $"Layer index {layerIndex} out of range (0-{layers.Length - 1})" };

            if (ControllerCreate.LayerEditError(layers[layerIndex]) is string layerError)
                return new ErrorResponse(layerError);
            var stateMachine = layers[layerIndex].stateMachine;

            foreach (var existingState in stateMachine.states)
            {
                if (existingState.state.name == stateName)
                    return new { success = false, message = $"State '{stateName}' already exists in layer {layerIndex}" };
            }

            if (AssetPathUtility.PendingAssetEdits(controller) is string pending)
                return new { success = false, message = pending };
            Undo.RecordObject(controller, "Create Blend Tree 2D");
            var state = stateMachine.AddState(stateName);
            var blendTree = new BlendTree
            {
                name = stateName,
                blendType = blendType,
                blendParameter = blendParameterX,
                blendParameterY = blendParameterY,
                hideFlags = HideFlags.HideInHierarchy,
            };

            AssetDatabase.AddObjectToAsset(blendTree, controller);
            Undo.RegisterCreatedObjectUndo(blendTree, "Create Blend Tree");
            state.motion = blendTree;

            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssetIfDirty(controller);

            return new
            {
                success = true,
                message = $"Created 2D blend tree state '{stateName}' in '{controllerPath}'",
                data = new
                {
                    controllerPath,
                    stateName,
                    layerIndex,
                    blendParameterX,
                    blendParameterY,
                    blendType = blendType.ToString(),
                    verification = AnimationObservation.Object(blendTree, controllerPath, "m_Name", "m_BlendParameter", "m_BlendParameterY", "m_Childs"),
                },
            };
        }

        public static object AddBlendTreeChild(JObject @params)
        {
            string controllerPath = @params["controllerPath"]?.ToString();
            if (string.IsNullOrEmpty(controllerPath))
                return new { success = false, message = "'controllerPath' is required" };

            ValidateStringToken(@params["controllerPath"], "controllerPath");
            controllerPath = AssetPathUtility.GetContainedAssetPath(controllerPath);
            if (controllerPath == null)
                return new { success = false, message = "Invalid asset path" };

            var controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(controllerPath);
            if (controller == null)
                return new { success = false, message = $"AnimatorController not found at '{controllerPath}'" };

            string stateName = @params["stateName"]?.ToString();
            if (string.IsNullOrEmpty(stateName))
                return new { success = false, message = "'stateName' is required" };

            string clipPath = @params["clipPath"]?.ToString();
            if (string.IsNullOrEmpty(clipPath))
                return new { success = false, message = "'clipPath' is required" };

            ValidateStringToken(@params["stateName"], "stateName");
            ValidateStringToken(@params["clipPath"], "clipPath");
            clipPath = AssetPathUtility.GetAssetReferencePath(clipPath, allowPackages: true);
            var clip = AnimationAssetAccess.LoadClip(@params, clipPath, forWrite: false);
            if (clip == null)
                return new { success = false, message = $"AnimationClip not found at '{clipPath}'" };

            int layerIndex = ControllerCreate.TargetLayer(@params, controller);

            var layers = controller.layers;
            if (layerIndex < 0 || layerIndex >= layers.Length)
                return new { success = false, message = $"Layer index {layerIndex} out of range (0-{layers.Length - 1})" };

            if (ControllerCreate.LayerEditError(layers[layerIndex]) is string layerError)
                return new ErrorResponse(layerError);
            var stateMachine = layers[layerIndex].stateMachine;
            AnimatorState state = null;
            foreach (var s in stateMachine.states)
            {
                if (s.state.name == stateName)
                {
                    state = s.state;
                    break;
                }
            }

            if (state == null)
                return new { success = false, message = $"State '{stateName}' not found in layer {layerIndex}" };

            if (!(state.motion is BlendTree blendTree))
                return new { success = false, message = $"State '{stateName}' does not have a BlendTree motion" };

            string ownerPath = AssetDatabase.GetAssetPath(blendTree);
            if (string.IsNullOrEmpty(ownerPath) || ownerPath != AssetDatabase.GetAssetPath(controller))
                return new { success = false, message = $"The BlendTree in state '{stateName}' is not owned by '{controllerPath}' (owner: '{ownerPath}')." };

            if (blendTree.blendType == BlendTreeType.Simple1D)
            {
                var thresholdToken = @params["threshold"];
                if (thresholdToken == null || thresholdToken.Type == JTokenType.Null)
                    return new { success = false, message = "'threshold' is required for 1D blend trees" };
                if (!TryGetFiniteFloat(thresholdToken, out float threshold))
                    return new { success = false, message = "'threshold' must be a finite number for 1D blend trees" };
                if (blendTree.useAutomaticThresholds)
                    return new { success = false, message = "Disable automatic thresholds on this tree before adding a child at an explicit threshold." };

                if (AssetPathUtility.PendingAssetEdits(blendTree) is string pending)
                    return new { success = false, message = pending };
                var previous = blendTree.children;
                Undo.RecordObject(blendTree, "Add Blend Tree Child");
                blendTree.AddChild(clip, threshold);

                EditorUtility.SetDirty(blendTree);
                AssetDatabase.SaveAssetIfDirty(blendTree);

                var children = blendTree.children;
                if (children.Length != previous.Length + 1)
                    return new
                    {
                        success = false,
                        message = "Saved BlendTree does not contain the expected additional child. Inspect the tree before retrying.",
                    };
                // Unity can insert the child in threshold order rather than appending it.
                int index = 0;
                while (index < previous.Length && previous[index].motion == children[index].motion && previous[index].threshold == children[index].threshold)
                    index++;
                if (children[index].motion != clip)
                    return new { success = false, message = "Could not identify the added motion in the saved BlendTree. Inspect the tree before retrying." };
                float retainedThreshold = children[index].threshold;
                return new
                {
                    success = true,
                    message = $"Added clip '{clip.name}' to blend tree '{stateName}' at threshold {retainedThreshold}",
                    data = new
                    {
                        controllerPath,
                        stateName,
                        clipPath,
                        threshold = retainedThreshold,
                        childCount = children.Length,
                        verification = AnimationObservation.Object(blendTree, ownerPath, "m_Childs"),
                    },
                };
            }
            else
            {
                if (
                    blendTree.blendType != BlendTreeType.SimpleDirectional2D
                    && blendTree.blendType != BlendTreeType.FreeformDirectional2D
                    && blendTree.blendType != BlendTreeType.FreeformCartesian2D
                )
                    return new { success = false, message = $"Adding children is not supported for blend tree type '{blendTree.blendType}'" };

                JToken positionToken = @params["position"];
                if (positionToken == null || !(positionToken is JArray posArray) || posArray.Count < 2)
                    return new { success = false, message = "'position' is required for 2D blend trees as [x, y]" };

                if (!TryGetFiniteFloat(posArray[0], out float posX) || !TryGetFiniteFloat(posArray[1], out float posY))
                    return new { success = false, message = "'position' must contain finite numbers for 2D blend trees" };
                Vector2 position = new Vector2(posX, posY);

                if (AssetPathUtility.PendingAssetEdits(blendTree) is string pending)
                    return new { success = false, message = pending };
                Undo.RecordObject(blendTree, "Add Blend Tree Child");
                blendTree.AddChild(clip, position);

                EditorUtility.SetDirty(blendTree);
                AssetDatabase.SaveAssetIfDirty(blendTree);

                return new
                {
                    success = true,
                    message = $"Added clip '{clip.name}' to blend tree '{stateName}' at position ({posX}, {posY})",
                    data = new
                    {
                        controllerPath,
                        stateName,
                        clipPath,
                        position = new { x = posX, y = posY },
                        childCount = blendTree.children.Length,
                        verification = AnimationObservation.Object(blendTree, ownerPath, "m_Childs"),
                    },
                };
            }
        }

        private static bool TryGetFiniteFloat(JToken token, out float value)
        {
            value = 0;
            if (token == null || (token.Type != JTokenType.Integer && token.Type != JTokenType.Float && token.Type != JTokenType.String))
                return false;
            try
            {
                value = token.ReadScalar<float>();
                return !float.IsNaN(value) && !float.IsInfinity(value);
            }
            catch (Exception ex) when (ex is FormatException || ex is OverflowException || ex is ArgumentException || ex is Newtonsoft.Json.JsonException)
            {
                return false;
            }
        }

        private static void ValidateStringToken(JToken token, string name)
        {
            // The default Command JSON parser turns ISO string values into Date tokens.
            if (token != null && token.Type != JTokenType.Null && token.Type != JTokenType.String && token.Type != JTokenType.Date)
                throw new ArgumentException($"'{name}' must be a string.");
        }
    }
}

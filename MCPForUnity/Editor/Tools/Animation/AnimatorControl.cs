using System;
using MCPForUnity.Editor.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace MCPForUnity.Editor.Tools.Animation
{
    internal static class AnimatorControl
    {
        private static string ReadName(JObject parameters, string key)
        {
            JToken token = parameters[key];
            // Command deserialization can turn a JSON ISO string into a Date token.
            if (token != null && token.Type != JTokenType.String && token.Type != JTokenType.Date && token.Type != JTokenType.Null)
                throw new ArgumentException($"'{key}' must be a string.");
            return token?.ToString();
        }

        private static T ReadOptionalScalar<T>(JObject parameters, string key, T fallback)
        {
            JToken token = parameters[key];
            if (token == null)
                return fallback;
            if (token.Type == JTokenType.Null)
                throw new ArgumentException($"'{key}' cannot be null; omit it to use the default.");
            return token.ReadScalar<T>();
        }

        private static bool IsRuntimeTarget(Animator animator)
        {
            return !EditorUtility.IsPersistent(animator) && !EditorUtility.IsPersistent(animator.gameObject) && Application.IsPlaying(animator.gameObject);
        }

        internal static void RecordEditModeModification(Animator animator)
        {
            if (Application.isPlaying)
                return;

            if (PrefabUtility.IsPartOfPrefabInstance(animator))
                PrefabUtility.RecordPrefabInstancePropertyModifications(animator);
            EditorUtility.SetDirty(animator);
            var scene = animator.gameObject.scene;
            if (scene.IsValid() && scene.isLoaded)
                MCPForUnity.Editor.Helpers.SceneEditing.MarkDirty(scene);
        }

        public static object Play(JObject @params)
        {
            var go = GameObjectLookup.FindMutationTarget(@params["target"], @params["searchMethod"]?.ToString());
            if (go == null)
                return new { success = false, message = "Target GameObject not found" };

            var animator = AnimatorResolver.Find(go, out var animatorCandidates);
            if (animator == null)
                return AnimatorResolver.NotResolvedError(go, animatorCandidates);

            string stateName = ReadName(@params, "stateName");
            if (string.IsNullOrEmpty(stateName))
                return new { success = false, message = "'stateName' is required" };

            int layer = ReadOptionalScalar(@params, "layer", -1);
            if (layer < -1 || (layer >= 0 && layer >= animator.layerCount))
                return new { success = false, message = $"Layer index {layer} is out of range. Use -1 or a valid Animator layer index." };

            Undo.RecordObject(animator, "Play Animation State");
            animator.Play(stateName, layer);

            return new { success = true, message = $"Playing state '{stateName}' on {AnimatorResolver.Describe(go, animator)}" };
        }

        public static object Crossfade(JObject @params)
        {
            var go = GameObjectLookup.FindMutationTarget(@params["target"], @params["searchMethod"]?.ToString());
            if (go == null)
                return new { success = false, message = "Target GameObject not found" };

            var animator = AnimatorResolver.Find(go, out var animatorCandidates);
            if (animator == null)
                return AnimatorResolver.NotResolvedError(go, animatorCandidates);

            string stateName = ReadName(@params, "stateName");
            if (string.IsNullOrEmpty(stateName))
                return new { success = false, message = "'stateName' is required" };

            float duration = ReadOptionalScalar(@params, "duration", 0.25f);
            int layer = ReadOptionalScalar(@params, "layer", -1);
            if (layer < -1 || (layer >= 0 && layer >= animator.layerCount))
                return new { success = false, message = $"Layer index {layer} is out of range. Use -1 or a valid Animator layer index." };

            Undo.RecordObject(animator, "Crossfade Animation State");
            animator.CrossFadeInFixedTime(stateName, duration, layer);

            return new { success = true, message = $"Crossfading to '{stateName}' over {duration}s on {AnimatorResolver.Describe(go, animator)}" };
        }

        public static object SetParameter(JObject @params, bool requireRuntime = false)
        {
            var go = GameObjectLookup.FindMutationTarget(@params["target"], @params["searchMethod"]?.ToString());
            if (go == null)
                return new { success = false, message = "Target GameObject not found" };

            var animator = AnimatorResolver.Find(go, out var animatorCandidates);
            if (animator == null)
                return AnimatorResolver.NotResolvedError(go, animatorCandidates);

            string paramName = ReadName(@params, "parameterName");
            if (string.IsNullOrEmpty(paramName))
                return new { success = false, message = "'parameterName' is required" };

            bool isPlaying = Application.isPlaying;
            JToken runtimeOnlyToken = @params["runtimeOnly"];
            if (runtimeOnlyToken != null && runtimeOnlyToken.Type != JTokenType.Boolean)
                return new { success = false, message = "'runtime_only' must be a Boolean." };
            if ((requireRuntime || runtimeOnlyToken?.Value<bool>() == true) && !IsRuntimeTarget(animator))
                return new { success = false, message = "runtime_only requires Play mode; controller defaults were not changed." };
            AnimatorController controller = null;
            AnimatorControllerParameter[] allParams = null;
            AnimatorControllerParameter found = null;
            int paramIndex = -1;

            if (isPlaying)
            {
                int parameterCount = animator.parameterCount;
                for (int i = 0; i < parameterCount; i++)
                {
                    var parameter = animator.GetParameter(i);
                    if (parameter.name == paramName)
                    {
                        found = parameter;
                        break;
                    }
                }
            }
            else
            {
                // The controller owns Edit-mode definitions/defaults even without an active Animator graph.
                controller = animator.runtimeAnimatorController as AnimatorController;
                if (controller == null)
                    return new
                    {
                        success = false,
                        message = $"No AnimatorController assigned to the Animator on {AnimatorResolver.Describe(go, animator)}. Cannot set parameter defaults in Edit mode.",
                    };

                allParams = controller.parameters;
                for (int i = 0; i < allParams.Length; i++)
                {
                    if (allParams[i].name == paramName)
                    {
                        found = allParams[i];
                        paramIndex = i;
                        break;
                    }
                }
            }

            if (found == null)
                return new
                {
                    success = false,
                    message = $"Parameter '{paramName}' not found on {(isPlaying ? "Animator" : $"controller '{controller.name}'")}.",
                };

            string paramType = @params["parameterType"]?.ToString()?.ToLowerInvariant();
            if (string.IsNullOrEmpty(paramType))
                paramType = found.type.ToString().ToLowerInvariant();
            if (paramType == "integer")
                paramType = "int";
            if (paramType == "boolean")
                paramType = "bool";

            AnimatorControllerParameterType requestedType;
            switch (paramType)
            {
                case "float":
                    requestedType = AnimatorControllerParameterType.Float;
                    break;
                case "int":
                    requestedType = AnimatorControllerParameterType.Int;
                    break;
                case "bool":
                    requestedType = AnimatorControllerParameterType.Bool;
                    break;
                case "trigger":
                    requestedType = AnimatorControllerParameterType.Trigger;
                    break;
                default:
                    return new { success = false, message = $"Unknown parameter type: {paramType}. Valid: float, int, bool, trigger" };
            }
            if (requestedType != found.type)
                return new { success = false, message = $"Parameter '{paramName}' has type '{found.type}', not '{paramType}'." };

            float fVal = 0f;
            int iVal = 0;
            bool bVal = false;
            switch (paramType)
            {
                case "float":
                    fVal = ReadOptionalScalar(@params, "value", 0f);
                    break;
                case "int":
                    iVal = ReadOptionalScalar(@params, "value", 0);
                    break;
                case "bool":
                    bVal = ReadOptionalScalar(@params, "value", false);
                    break;
            }

            if (isPlaying)
            {
                Undo.RecordObject(animator, $"Set Animator Parameter {paramName}");
                switch (paramType)
                {
                    case "float":
                        animator.SetFloat(paramName, fVal);
                        return new { success = true, message = $"Set float '{paramName}' = {fVal}" + AnimatorResolver.ResolvedSuffix(go, animator) };
                    case "int":
                        animator.SetInteger(paramName, iVal);
                        return new { success = true, message = $"Set int '{paramName}' = {iVal}" + AnimatorResolver.ResolvedSuffix(go, animator) };
                    case "bool":
                        animator.SetBool(paramName, bVal);
                        return new { success = true, message = $"Set bool '{paramName}' = {bVal}" + AnimatorResolver.ResolvedSuffix(go, animator) };
                    default:
                        animator.SetTrigger(paramName);
                        return new { success = true, message = $"Set trigger '{paramName}'" + AnimatorResolver.ResolvedSuffix(go, animator) };
                }
            }

            if (paramType == "trigger")
                return new
                {
                    success = true,
                    message = $"Trigger '{paramName}' noted (triggers are runtime-only, no default to set)" + AnimatorResolver.ResolvedSuffix(go, animator),
                };

            string controllerPath = AssetDatabase.GetAssetPath(controller);
            if (string.IsNullOrEmpty(controllerPath))
                return new { success = false, message = "Parameter defaults require a writable AnimatorController asset under Assets/." };
            AssetPathUtility.GetContainedAssetPath(controllerPath);
            if (!AssetDatabase.IsOpenForEdit(controllerPath) || new System.IO.FileInfo(AssetPathUtility.GetFullAssetPath(controllerPath)).IsReadOnly)
                return new { success = false, message = "AnimatorController is not writable." };
            if (AssetPathUtility.PendingAssetEdits(controller) is string pending)
                return new { success = false, message = pending };

            Undo.RecordObject(controller, $"Set Parameter Default {paramName}");
            string valueDescription;
            switch (paramType)
            {
                case "float":
                    allParams[paramIndex].defaultFloat = fVal;
                    valueDescription = $"{fVal}";
                    break;
                case "int":
                    allParams[paramIndex].defaultInt = iVal;
                    valueDescription = $"{iVal}";
                    break;
                default:
                    allParams[paramIndex].defaultBool = bVal;
                    valueDescription = $"{bVal}";
                    break;
            }
            controller.parameters = allParams;
            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssetIfDirty(controller);
            return new
            {
                success = true,
                message = $"Set {paramType} '{paramName}' = {valueDescription} (default value, Edit mode)" + AnimatorResolver.ResolvedSuffix(go, animator),
                data = new { verification = AnimationObservation.Object(controller, AssetDatabase.GetAssetPath(controller), "m_AnimatorParameters") },
            };
        }

        public static object SetSpeed(JObject @params)
        {
            var go = GameObjectLookup.FindMutationTarget(@params["target"], @params["searchMethod"]?.ToString());
            if (go == null)
                return new { success = false, message = "Target GameObject not found" };

            var animator = AnimatorResolver.Find(go, out var animatorCandidates);
            if (animator == null)
                return AnimatorResolver.NotResolvedError(go, animatorCandidates);

            float speed = ReadOptionalScalar(@params, "speed", 1f);

            Undo.RecordObject(animator, "Set Animator Speed");
            animator.speed = speed;

            return new { success = true, message = $"Set animator speed to {speed} on {AnimatorResolver.Describe(go, animator)}" };
        }

        public static object SetEnabled(JObject @params, bool requireRuntime = false)
        {
            var go = GameObjectLookup.FindMutationTarget(@params["target"], @params["searchMethod"]?.ToString());
            if (go == null)
                return new { success = false, message = "Target GameObject not found" };

            var animator = AnimatorResolver.Find(go, out var animatorCandidates);
            if (animator == null)
                return AnimatorResolver.NotResolvedError(go, animatorCandidates);

            JToken runtimeOnlyToken = @params["runtimeOnly"];
            if (runtimeOnlyToken != null && runtimeOnlyToken.Type != JTokenType.Boolean)
                return new { success = false, message = "'runtime_only' must be a Boolean." };
            if ((requireRuntime || runtimeOnlyToken?.Value<bool>() == true) && !IsRuntimeTarget(animator))
                return new { success = false, message = "runtime_only requires Play mode; Animator enabled state was not changed." };

            bool enabled = ReadOptionalScalar(@params, "enabled", true);

            Undo.RecordObject(animator, "Set Animator Enabled");
            animator.enabled = enabled;
            RecordEditModeModification(animator);

            return new { success = true, message = $"Animator {(enabled ? "enabled" : "disabled")} on {AnimatorResolver.Describe(go, animator)}" };
        }
    }
}

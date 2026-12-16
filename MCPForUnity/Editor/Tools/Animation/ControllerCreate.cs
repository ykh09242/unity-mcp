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
    internal static class ControllerCreate
    {
        internal static int TargetLayer(JObject request, AnimatorController controller)
        {
            int? index = request["layerIndex"]?.ReadScalar<int?>();
            if (request["layerName"] == null)
                return index ?? 0;
            if (request["layerName"].Type != JTokenType.String || string.IsNullOrEmpty((string)request["layerName"]))
                throw new ArgumentException("layerName must identify one layer.");
            string name = (string)request["layerName"];
            var layers = controller.layers;
            int found = -1;
            for (int i = 0; i < layers.Length; i++)
            {
                if (layers[i].name != name)
                    continue;
                if (found >= 0)
                    throw new ArgumentException($"Layer name '{name}' is ambiguous.");
                found = i;
            }
            if (found < 0 || index.HasValue && index.Value != found)
                throw new ArgumentException($"Layer '{name}' was not found or conflicts with layerIndex.");
            return found;
        }

        internal static string LayerEditError(AnimatorControllerLayer layer)
        {
            if (layer.syncedLayerIndex >= 0)
                return $"Layer '{layer.name}' is synced to layer {layer.syncedLayerIndex}. Edit the source layer instead.";
            return layer.stateMachine == null ? $"Layer '{layer.name}' has no state machine." : null;
        }

        public static object Create(JObject @params)
        {
            ValidateText(@params["controllerPath"], "controllerPath");
            string controllerPath = @params["controllerPath"]?.ToString();
            if (string.IsNullOrEmpty(controllerPath))
                return new { success = false, message = "'controllerPath' is required (e.g. 'Assets/Animations/Player.controller')" };

            controllerPath = AssetPathUtility.GetContainedAssetPath(controllerPath);
            if (controllerPath == null)
                return new { success = false, message = "Invalid asset path" };

            if (!controllerPath.EndsWith(".controller", StringComparison.OrdinalIgnoreCase))
                controllerPath += ".controller";

            controllerPath = AssetPathUtility.GetContainedAssetPath(controllerPath);

            if (
                AssetPathUtility.IsAssetDestinationOccupied(controllerPath)
                || !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(controllerPath, AssetPathToGUIDOptions.OnlyExistingAssets))
            )
                return new { success = false, message = $"An asset already exists at '{controllerPath}'. Delete it first or use a different path." };

            using var folders = new AssetFolderScope();
            folders.EnsureParentDirectory(controllerPath);

            if (AssetPathUtility.IsAssetDestinationOccupied(controllerPath))
                return new { success = false, message = $"Destination '{controllerPath}' became occupied." };
            var controller = AnimatorController.CreateAnimatorControllerAtPath(controllerPath);
            if (controller == null)
                return new { success = false, message = $"Failed to create AnimatorController at '{controllerPath}'." };
            if (!AssetDatabase.Contains(controller))
            {
                // The factory creates fresh layer state machines before returning.
                foreach (var layer in controller.layers)
                {
                    if (layer.stateMachine != null && !AssetDatabase.Contains(layer.stateMachine))
                        UnityEngine.Object.DestroyImmediate(layer.stateMachine);
                }
                UnityEngine.Object.DestroyImmediate(controller);
                return new { success = false, message = $"AnimatorController was not persisted at '{controllerPath}'." };
            }
            if (!string.Equals(AssetDatabase.GetAssetPath(controller), controllerPath, StringComparison.OrdinalIgnoreCase))
                return new { success = false, message = $"AnimatorController was not persisted at the requested path '{controllerPath}'." };
            AssetDatabase.SaveAssetIfDirty(controller);
            folders.Complete();

            return new
            {
                success = true,
                message = $"Created AnimatorController at '{controllerPath}'",
                data = new
                {
                    path = controllerPath,
                    name = controller.name,
                    layerCount = controller.layers.Length,
                    parameterCount = controller.parameters.Length,
                },
            };
        }

        public static object AddState(JObject @params)
        {
            var controller = LoadController(@params);
            if (controller == null)
                return ControllerNotFoundError(@params);

            ValidateText(@params["stateName"], "stateName");
            string stateName = @params["stateName"]?.ToString();
            if (string.IsNullOrEmpty(stateName))
                return new { success = false, message = "'stateName' is required" };

            int layerIndex = TargetLayer(@params, controller);
            var controllerLayers = controller.layers;
            if (layerIndex < 0 || layerIndex >= controllerLayers.Length)
                return new { success = false, message = $"Layer index {layerIndex} out of range (controller has {controllerLayers.Length} layers)" };

            if (LayerEditError(controllerLayers[layerIndex]) is string error)
                return new ErrorResponse(error);
            var rootStateMachine = controllerLayers[layerIndex].stateMachine;

            // Check for duplicate state name
            foreach (var existingState in rootStateMachine.states)
            {
                if (existingState.state.name == stateName)
                    return new { success = false, message = $"State '{stateName}' already exists in layer {layerIndex}" };
            }

            // Optionally assign a clip
            AnimationClip clip = null;
            ValidateText(@params["clipPath"], "clipPath");
            string clipPath = @params["clipPath"]?.ToString();
            if (!string.IsNullOrEmpty(clipPath))
            {
                clipPath = AssetPathUtility.GetAssetReferencePath(clipPath, allowPackages: true);
                if (clipPath == null)
                    return new { success = false, message = "Invalid clip asset path" };
                clip = AnimationAssetAccess.LoadClip(@params, clipPath, forWrite: false);
                if (clip == null)
                    return new { success = false, message = $"AnimationClip not found at '{clipPath}'." };
            }
            else if (@params["clipFileId"] != null)
                return new { success = false, message = "'clipPath' is required with clip_file_id." };

            float speed = @params["speed"]?.ReadScalar<float?>() ?? 1f;
            bool isDefault = @params["isDefault"]?.ReadScalar<bool?>() ?? false;

            if (AssetPathUtility.PendingAssetEdits(controller) is string pending)
                return new ErrorResponse(pending);
            var state = rootStateMachine.AddState(stateName);
            if (clip != null)
                state.motion = clip;
            state.speed = speed;
            if (isDefault)
                rootStateMachine.defaultState = state;

            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssetIfDirty(controller);

            return new
            {
                success = true,
                message = $"Added state '{stateName}' to layer {layerIndex}",
                data = new
                {
                    stateName,
                    layerIndex,
                    hasMotion = state.motion != null,
                    speed = state.speed,
                    isDefault,
                    verification = AnimationObservation.Object(state, AssetDatabase.GetAssetPath(controller), "m_Name", "m_Speed", "m_Motion"),
                },
            };
        }

        public static object AddTransition(JObject @params)
        {
            var controller = LoadController(@params);
            if (controller == null)
                return ControllerNotFoundError(@params);

            string fromStateName = @params["fromState"]?.ToString();
            string toStateName = @params["toState"]?.ToString();
            if (string.IsNullOrEmpty(fromStateName) || string.IsNullOrEmpty(toStateName))
                return new { success = false, message = "'fromState' and 'toState' are required" };

            ValidateText(@params["fromState"], "fromState");
            ValidateText(@params["toState"], "toState");

            int layerIndex = TargetLayer(@params, controller);
            var controllerLayers = layerIndex < 0 ? null : controller.layers;
            if (layerIndex < 0 || layerIndex >= controllerLayers.Length)
                return new { success = false, message = $"Layer index {layerIndex} out of range" };

            if (LayerEditError(controllerLayers[layerIndex]) is string error)
                return new ErrorResponse(error);
            var rootStateMachine = controllerLayers[layerIndex].stateMachine;

            // Check for AnyState as source
            bool isAnyState =
                string.Equals(fromStateName, "AnyState", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fromStateName, "Any", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fromStateName, "Any State", StringComparison.OrdinalIgnoreCase);

            AnimatorState toState = null;
            var states = rootStateMachine.states;
            foreach (var cs in states)
            {
                if (cs.state.name == toStateName)
                    toState = cs.state;
            }

            if (toState == null)
                return new { success = false, message = $"State '{toStateName}' not found in layer {layerIndex}" };

            AnimatorState fromState = null;
            if (!isAnyState)
            {
                foreach (var cs in states)
                {
                    if (cs.state.name == fromStateName)
                        fromState = cs.state;
                }

                if (fromState == null)
                    return new { success = false, message = $"State '{fromStateName}' not found in layer {layerIndex}" };
            }

            bool hasExitTime = @params["hasExitTime"]?.ReadScalar<bool?>() ?? true;
            float duration = @params["duration"]?.ReadScalar<float?>() ?? 0.25f;
            float exitTime = @params["exitTime"]?.ReadScalar<float?>() ?? 0.75f;

            // Prepare all conditions before creating a transition subasset.
            JToken conditionsToken = @params["conditions"];
            if (conditionsToken != null && conditionsToken.Type != JTokenType.Null && conditionsToken is not JArray)
                return new { success = false, message = "'conditions' must be an array." };
            var conditions = new List<AnimatorCondition>();
            if (conditionsToken is JArray conditionsArray)
            {
                foreach (var condItem in conditionsArray)
                {
                    if (condItem is not JObject condObj)
                        continue;

                    string paramName = condObj["parameter"]?.ToString();
                    if (string.IsNullOrEmpty(paramName))
                        continue;

                    ValidateText(condObj["parameter"], "parameter");
                    var modeToken = condObj["mode"];
                    ValidateText(modeToken, "mode");
                    string modeName = (modeToken as JValue)?.Value == null ? "greater" : modeToken.ToString();
                    var mode = modeName.ToLowerInvariant() switch
                    {
                        "greater" => AnimatorConditionMode.Greater,
                        "less" => AnimatorConditionMode.Less,
                        "equals" => AnimatorConditionMode.Equals,
                        "notequal" or "not_equal" => AnimatorConditionMode.NotEqual,
                        "if" or "true" => AnimatorConditionMode.If,
                        "ifnot" or "if_not" or "false" => AnimatorConditionMode.IfNot,
                        _ => throw new ArgumentException(
                            $"'{modeToken.Path}' contains an unsupported condition mode '{modeName}'. Use greater, less, equals, notequal, if or ifnot."
                        ),
                    };
                    float threshold = condObj["threshold"]?.ReadScalar<float?>() ?? 0f;

                    conditions.Add(
                        new AnimatorCondition
                        {
                            mode = mode,
                            threshold = threshold,
                            parameter = paramName,
                        }
                    );
                }
            }

            AnimatorStateTransition transition;
            if (AssetPathUtility.PendingAssetEdits(controller) is string pending)
                return new ErrorResponse(pending);
            if (isAnyState)
            {
                transition = rootStateMachine.AddAnyStateTransition(toState);
                fromStateName = "AnyState";
            }
            else
            {
                transition = fromState.AddTransition(toState);
            }
            transition.hasExitTime = hasExitTime;
            transition.duration = duration;
            transition.exitTime = exitTime;
            foreach (var condition in conditions)
                transition.AddCondition(condition.mode, condition.threshold, condition.parameter);
            int conditionCount = conditions.Count;

            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssetIfDirty(controller);

            return new
            {
                success = true,
                message = $"Added transition from '{fromStateName}' to '{toStateName}' with {conditionCount} conditions",
                data = new
                {
                    fromState = fromStateName,
                    toState = toStateName,
                    hasExitTime,
                    duration,
                    conditionCount,
                    verification = AnimationObservation.Object(
                        transition,
                        AssetDatabase.GetAssetPath(controller),
                        "m_Conditions",
                        "m_DstState",
                        "m_TransitionDuration",
                        "m_HasExitTime"
                    ),
                },
            };
        }

        public static object AddParameter(JObject @params)
        {
            var controller = LoadController(@params);
            if (controller == null)
                return ControllerNotFoundError(@params);

            ValidateText(@params["parameterName"], "parameterName");
            string paramName = @params["parameterName"]?.ToString();
            if (string.IsNullOrEmpty(paramName))
                return new { success = false, message = "'parameterName' is required" };

            string typeStr = @params["parameterType"]?.ToString()?.ToLowerInvariant() ?? "float";

            AnimatorControllerParameterType paramType;
            switch (typeStr)
            {
                case "float":
                    paramType = AnimatorControllerParameterType.Float;
                    break;
                case "int":
                case "integer":
                    paramType = AnimatorControllerParameterType.Int;
                    break;
                case "bool":
                case "boolean":
                    paramType = AnimatorControllerParameterType.Bool;
                    break;
                case "trigger":
                    paramType = AnimatorControllerParameterType.Trigger;
                    break;
                default:
                    return new { success = false, message = $"Unknown parameter type '{typeStr}'. Valid: float, int, bool, trigger" };
            }

            // Check for duplicate
            foreach (var existing in controller.parameters)
            {
                if (existing.name == paramName)
                    return new { success = false, message = $"Parameter '{paramName}' already exists" };
            }

            // Convert the default before adding the parameter to the controller.
            JToken defaultValue = @params["defaultValue"];
            if (defaultValue?.Type == JTokenType.Null && paramType != AnimatorControllerParameterType.Trigger)
                throw new ArgumentException($"'defaultValue' cannot be null for {typeStr} parameters. Omit it to use the controller default.");
            float defaultFloat = 0f;
            int defaultInt = 0;
            bool defaultBool = false;
            if (defaultValue != null)
            {
                switch (paramType)
                {
                    case AnimatorControllerParameterType.Float:
                        defaultFloat = defaultValue.ReadScalar<float>();
                        break;
                    case AnimatorControllerParameterType.Int:
                        defaultInt = defaultValue.ReadScalar<int>();
                        break;
                    case AnimatorControllerParameterType.Bool:
                        defaultBool = defaultValue.ReadScalar<bool>();
                        break;
                }
            }
            if (AssetPathUtility.PendingAssetEdits(controller) is string pending)
                return new ErrorResponse(pending);
            controller.AddParameter(paramName, paramType);
            if (defaultValue != null)
            {
                var allParams = controller.parameters;
                var addedParam = allParams[allParams.Length - 1];
                switch (paramType)
                {
                    case AnimatorControllerParameterType.Float:
                        addedParam.defaultFloat = defaultFloat;
                        break;
                    case AnimatorControllerParameterType.Int:
                        addedParam.defaultInt = defaultInt;
                        break;
                    case AnimatorControllerParameterType.Bool:
                        addedParam.defaultBool = defaultBool;
                        break;
                }
                controller.parameters = allParams;
            }

            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssetIfDirty(controller);

            return new
            {
                success = true,
                message = $"Added {typeStr} parameter '{paramName}'",
                data = new
                {
                    parameterName = paramName,
                    parameterType = typeStr,
                    totalParameters = controller.parameters.Length,
                    verification = AnimationObservation.Object(controller, AssetDatabase.GetAssetPath(controller), "m_AnimatorParameters"),
                },
            };
        }

        public static object GetInfo(JObject @params)
        {
            var controller = LoadController(@params, writable: false);
            if (controller == null)
                return ControllerNotFoundError(@params);

            var controllerLayers = controller.layers;
            var controllerParameters = controller.parameters;
            var layers = new List<object>();
            for (int i = 0; i < controllerLayers.Length; i++)
            {
                var layer = controllerLayers[i];
                var layerStates = layer.syncedLayerIndex >= 0 || layer.stateMachine == null ? Array.Empty<ChildAnimatorState>() : layer.stateMachine.states;
                var states = new List<object>();
                AnimatorState defaultState = null;
                bool defaultStateRead = false;
                foreach (var cs in layerStates)
                {
                    var stateTransitions = cs.state.transitions;
                    var transitions = new List<object>();
                    foreach (var t in stateTransitions)
                    {
                        var transitionConditions = t.conditions;
                        var conditions = new List<object>();
                        foreach (var c in transitionConditions)
                        {
                            conditions.Add(
                                new
                                {
                                    parameter = c.parameter,
                                    mode = c.mode.ToString(),
                                    threshold = c.threshold,
                                }
                            );
                        }

                        var destination = t.destinationState;
                        transitions.Add(
                            new
                            {
                                destinationState = destination != null ? destination.name : null,
                                hasExitTime = t.hasExitTime,
                                exitTime = t.exitTime,
                                duration = t.duration,
                                conditionCount = transitionConditions.Length,
                                conditions,
                            }
                        );
                    }

                    string stateName = cs.state.name;
                    float stateSpeed = cs.state.speed;
                    var motion = cs.state.motion;
                    bool hasMotion = motion != null;
                    string motionName = hasMotion ? motion.name : null;
                    if (!defaultStateRead)
                    {
                        defaultState = layer.stateMachine.defaultState;
                        defaultStateRead = true;
                    }
                    states.Add(
                        new
                        {
                            name = stateName,
                            speed = stateSpeed,
                            hasMotion,
                            motionName,
                            isDefault = defaultState == cs.state,
                            transitionCount = stateTransitions.Length,
                            transitions,
                        }
                    );
                }

                layers.Add(
                    new
                    {
                        index = i,
                        name = layer.name,
                        syncedLayerIndex = layer.syncedLayerIndex,
                        stateCount = layerStates.Length,
                        states,
                    }
                );
            }

            var parameters = new List<object>();
            foreach (var p in controllerParameters)
            {
                parameters.Add(
                    new
                    {
                        name = p.name,
                        type = p.type.ToString(),
                        defaultFloat = p.defaultFloat,
                        defaultInt = p.defaultInt,
                        defaultBool = p.defaultBool,
                    }
                );
            }

            return new
            {
                success = true,
                data = new
                {
                    path = AssetDatabase.GetAssetPath(controller),
                    name = controller.name,
                    layerCount = controllerLayers.Length,
                    parameterCount = controllerParameters.Length,
                    layers,
                    parameters,
                },
            };
        }

        public static object AssignToGameObject(JObject @params)
        {
            var controller = LoadController(@params, writable: false);
            if (controller == null)
                return ControllerNotFoundError(@params);

            var go = GameObjectLookup.FindMutationTarget(@params["target"], @params["searchMethod"]?.ToString());
            if (go == null)
                return new { success = false, message = "Target GameObject not found" };

            if (!go.TryGetComponent(out Animator animator))
            {
                Undo.RecordObject(go, "Add Animator Component");
                animator = Undo.AddComponent<Animator>(go);
            }

            Undo.RecordObject(animator, "Assign AnimatorController");
            animator.runtimeAnimatorController = controller;
            AnimatorControl.RecordEditModeModification(animator);
            EditorUtility.SetDirty(go);
            AssetDatabase.SaveAssetIfDirty(go);

            return new
            {
                success = true,
                message = $"Assigned controller '{controller.name}' to '{go.name}'",
                data = new
                {
                    gameObject = go.name,
                    controllerName = controller.name,
                    controllerPath = AssetDatabase.GetAssetPath(controller),
                    verification = AnimationObservation.Object(animator, AssetDatabase.GetAssetPath(controller), "m_Controller"),
                },
            };
        }

        private static AnimatorController LoadController(JObject @params, bool writable = true)
        {
            ValidateText(@params["controllerPath"], "controllerPath");
            string controllerPath = @params["controllerPath"]?.ToString();
            if (string.IsNullOrEmpty(controllerPath))
                return null;

            controllerPath = writable
                ? AssetPathUtility.GetContainedAssetPath(controllerPath)
                : AssetPathUtility.GetAssetReferencePath(controllerPath, allowPackages: true);
            if (controllerPath == null)
                return null;

            return AssetDatabase.LoadAssetAtPath<AnimatorController>(controllerPath);
        }

        private static void ValidateText(JToken token, string name)
        {
            // Command deserialization can represent an ISO JSON string as a Date token.
            if (token != null && token.Type != JTokenType.Null && token.Type != JTokenType.String && token.Type != JTokenType.Date)
                throw new ArgumentException($"'{name}' must be a string.");
        }

        private static object ControllerNotFoundError(JObject @params)
        {
            string path = @params["controllerPath"]?.ToString() ?? "(not specified)";
            return new { success = false, message = $"AnimatorController not found at '{path}'. Provide a valid 'controllerPath'." };
        }
    }
}

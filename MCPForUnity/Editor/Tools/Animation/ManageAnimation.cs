using System;
using System.Collections.Generic;
using System.Linq;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services.Transport;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace MCPForUnity.Editor.Tools.Animation
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    [McpForUnityTool("manage_animation", AutoRegister = false, Group = "animation")]
    public static class ManageAnimation
    {
        private static readonly Dictionary<string, string> ParamAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "clip_path", "clipPath" },
            { "controller_path", "controllerPath" },
            { "state_name", "stateName" },
            { "from_state", "fromState" },
            { "to_state", "toState" },
            { "parameter_name", "parameterName" },
            { "parameter_type", "parameterType" },
            { "property_path", "propertyPath" },
            { "default_value", "defaultValue" },
            { "has_exit_time", "hasExitTime" },
            { "exit_time", "exitTime" },
            { "layer_index", "layerIndex" },
            { "is_default", "isDefault" },
            { "relative_path", "relativePath" },
            { "function_name", "functionName" },
            { "string_parameter", "stringParameter" },
            { "float_parameter", "floatParameter" },
            { "int_parameter", "intParameter" },
            { "event_index", "eventIndex" },
            { "layer_name", "layerName" },
            { "blending_mode", "blendingMode" },
            { "blend_parameter", "blendParameter" },
            { "blend_parameter_x", "blendParameterX" },
            { "blend_parameter_y", "blendParameterY" },
            { "blend_type", "blendType" },
        };

        private static JObject NormalizeParams(JObject source)
        {
            if (source == null)
            {
                return new JObject();
            }

            var normalized = new JObject();
            var properties = ExtractProperties(source);
            if (properties != null)
            {
                foreach (var prop in properties.Properties())
                {
                    AddNormalized(normalized, prop, true);
                }
            }

            var top = new JObject();
            foreach (var prop in source.Properties())
            {
                if (string.Equals(prop.Name, "properties", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                AddNormalized(top, prop, true);
            }
            foreach (var prop in top.Properties())
            {
                if (normalized.TryGetValue(prop.Name, out var previous))
                    CheckGuardOverlap(prop.Name, previous, prop.Value);
                normalized[prop.Name] = prop.Value;
            }
            return normalized;
        }

        private static JObject ExtractProperties(JObject source)
        {
            if (source == null)
            {
                return null;
            }

            if (source.Properties().Count(p => string.Equals(p.Name, "properties", StringComparison.OrdinalIgnoreCase)) > 1)
                throw new JsonException("Conflicting animation properties containers.");
            if (!source.TryGetValue("properties", StringComparison.OrdinalIgnoreCase, out var token))
            {
                return null;
            }

            if (token == null || token.Type == JTokenType.Null)
            {
                return null;
            }

            if (token is JObject obj)
            {
                return obj;
            }

            if (token.Type == JTokenType.String)
            {
                try
                {
                    return TransportJson.ParseObject(
                        token.ToString(),
                        new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error }
                    );
                }
                catch (JsonException ex)
                {
                    throw new JsonException("'properties' must be a JSON object or a JSON string containing an object.", ex);
                }
            }

            throw new JsonException("'properties' must be a JSON object or a JSON string containing an object.");
        }

        private static string NormalizeKey(string key, bool allowAliases)
        {
            if (string.IsNullOrEmpty(key))
            {
                return key;
            }
            if (string.Equals(key, "action", StringComparison.OrdinalIgnoreCase))
            {
                return "action";
            }
            if (allowAliases && ParamAliases.TryGetValue(key, out var alias))
            {
                return alias;
            }
            if (key.IndexOf('_') >= 0)
            {
                return StringCaseUtility.ToCamelCase(key);
            }
            return key;
        }

        private static void CheckGuardOverlap(string key, JToken previous, JToken value)
        {
            if (
                key.EndsWith("Id", StringComparison.Ordinal)
                || key.EndsWith("Revision", StringComparison.Ordinal)
                || key == "guid"
                || key == "clipPath"
                || key == "controllerPath"
                || key == "action"
                || key == "target"
                || key == "searchMethod"
                || key == "layerIndex"
                || key == "layerName"
                || key == "eventIndex"
                || key == "functionName"
                || key == "time"
            )
            {
                RequireEqual(key, previous, value);
                return;
            }
            if (previous is JObject earlier && value is JObject later)
            {
                foreach (var item in later.Properties())
                    if (earlier.TryGetValue(item.Name, out var prior))
                        CheckGuardOverlap(item.Name, prior, item.Value);
                return;
            }
            if (previous is JArray left && value is JArray right)
            {
                for (int i = 0; i < Math.Min(left.Count, right.Count); i++)
                    CheckGuardOverlap(key, left[i], right[i]);
                return;
            }
        }

        private static void AddNormalized(JObject normalized, JProperty property, bool allowAliases)
        {
            string key = NormalizeKey(property.Name, allowAliases);
            JToken value = NormalizeToken(property.Value);
            if (normalized.TryGetValue(key, out JToken previous))
                RequireEqual(key, previous, value);
            normalized[key] = value;
        }

        private static void RequireEqual(string key, JToken previous, JToken value)
        {
            if (!JToken.DeepEquals(previous, value))
            {
                if (
                    key == "action"
                    && previous.Type == JTokenType.String
                    && value.Type == JTokenType.String
                    && string.Equals((string)previous, (string)value, StringComparison.OrdinalIgnoreCase)
                )
                    return;
                bool fileId = key == "clipFileId" || key == "fileId" || key == "layerIndex";
                bool equivalentId =
                    fileId
                    && (previous.Type == JTokenType.String || previous.Type == JTokenType.Integer)
                    && (value.Type == JTokenType.String || value.Type == JTokenType.Integer)
                    && previous.ToString() == value.ToString();
                if (!equivalentId)
                    throw new ArgumentException("Conflicting aliases for " + (key == "clipFileId" ? "clip_file_id" : key) + ".");
            }
        }

        private static JToken NormalizeToken(JToken token)
        {
            if (token == null)
            {
                return null;
            }

            if (token is JObject obj)
            {
                var normalized = new JObject();
                foreach (var prop in obj.Properties())
                {
                    AddNormalized(normalized, prop, false);
                }
                return normalized;
            }

            if (token is JArray array)
            {
                var normalized = new JArray();
                foreach (var item in array)
                {
                    normalized.Add(NormalizeToken(item));
                }
                return normalized;
            }

            return token;
        }

        private static void CheckActionProperties(string action, JObject values)
        {
            string[] allowed = action switch
            {
                "clip_create" => new[] { "clipPath", "name", "frameRate", "loop", "length" },
                "clip_create_preset" => new[] { "clipPath", "preset", "duration", "amplitude", "loop", "target", "searchMethod", "offset" },
                "clip_set_curve" or "clip_add_curve" => new[] { "clipPath", "clipFileId", "propertyPath", "type", "relativePath", "keys" },
                "clip_set_vector_curve" => new[] { "clipPath", "clipFileId", "property", "propertyPath", "type", "relativePath", "keys" },
                "clip_add_event" => new[] { "clipPath", "clipFileId", "time", "functionName", "stringParameter", "floatParameter", "intParameter" },
                "clip_remove_event" => new[] { "clipPath", "clipFileId", "eventIndex", "functionName", "time" },
                "controller_add_layer" => new[] { "controllerPath", "layerName", "weight", "blendingMode" },
                "controller_set_layer_weight" => new[] { "controllerPath", "layerName", "layerIndex", "weight" },
                "controller_add_state" => new[] { "controllerPath", "stateName", "layerName", "layerIndex", "clipPath", "clipFileId", "speed", "isDefault" },
                "controller_add_transition" => new[]
                {
                    "controllerPath",
                    "layerName",
                    "layerIndex",
                    "fromState",
                    "toState",
                    "hasExitTime",
                    "duration",
                    "exitTime",
                    "conditions",
                },
                "controller_add_parameter" => new[] { "controllerPath", "parameterName", "parameterType", "defaultValue" },
                _ => null,
            };
            if (allowed == null)
                return;
            ToolParams.CheckKeys(values, action, allowed.Concat(new[] { "action" }).ToArray());
        }

        public static object HandleCommand(JObject @params)
        {
            string action = null;
            try
            {
                JObject normalizedParams = NormalizeParams(@params);
                action = normalizedParams["action"]?.ToString();
                if (string.IsNullOrEmpty(action))
                    return new { success = false, message = "Action is required" };
                string actionLower = action.ToLowerInvariant();
                CheckActionProperties(actionLower, normalizedParams);

                if (actionLower.StartsWith("animator_"))
                {
                    return HandleAnimatorAction(normalizedParams, actionLower.Substring(9));
                }

                if (actionLower.StartsWith("controller_"))
                {
                    return HandleControllerAction(normalizedParams, actionLower.Substring(11));
                }

                if (actionLower.StartsWith("clip_"))
                {
                    return HandleClipAction(normalizedParams, actionLower.Substring(5));
                }

                return new { success = false, message = $"Unknown action: {action}. Actions must be prefixed with: animator_, controller_, or clip_" };
            }
            catch (JsonException e)
            {
                return new ErrorResponse(e.Message);
            }
            catch (ArgumentException e)
            {
                return new ErrorResponse(e.Message);
            }
            catch (Exception e)
            {
                McpLog.Error($"[ManageAnimation] Action '{action}' failed: {e}");
                return new ErrorResponse($"Internal error processing action '{action}': {e.Message}");
            }
        }

        private static object HandleAnimatorAction(JObject @params, string action)
        {
            switch (action)
            {
                case "get_info":
                    return AnimatorRead.GetInfo(@params);
                case "get_parameter":
                    return AnimatorRead.GetParameter(@params);
                case "play":
                    return AnimatorControl.Play(@params);
                case "crossfade":
                    return AnimatorControl.Crossfade(@params);
                case "set_parameter":
                    return AnimatorControl.SetParameter(@params);
                case "set_parameter_runtime":
                    return AnimatorControl.SetParameter(@params, requireRuntime: true);
                case "set_speed":
                    return AnimatorControl.SetSpeed(@params);
                case "set_enabled":
                    return AnimatorControl.SetEnabled(@params);
                case "set_enabled_runtime":
                    return AnimatorControl.SetEnabled(@params, requireRuntime: true);
                default:
                    return new
                    {
                        success = false,
                        message = $"Unknown animator action: {action}. Valid: get_info, get_parameter, play, crossfade, set_parameter, set_speed, set_enabled",
                    };
            }
        }

        private static object HandleControllerAction(JObject @params, string action)
        {
            switch (action)
            {
                case "get_graph":
                    return ControllerGraph.Page(@params);
                case "modify_state":
                case "delete_state":
                case "modify_transition":
                case "delete_transition":
                    return ControllerRoundTrip.Handle(@params, action);
                case "create":
                    return ControllerCreate.Create(@params);
                case "add_state":
                    return ControllerCreate.AddState(@params);
                case "add_transition":
                    return ControllerCreate.AddTransition(@params);
                case "add_parameter":
                    return ControllerCreate.AddParameter(@params);
                case "get_info":
                    return ControllerCreate.GetInfo(@params);
                case "assign":
                    return ControllerCreate.AssignToGameObject(@params);
                case "add_layer":
                    return ControllerLayers.AddLayer(@params);
                case "remove_layer":
                    return ControllerLayers.RemoveLayer(@params);
                case "set_layer_weight":
                    return ControllerLayers.SetLayerWeight(@params);
                case "create_blend_tree_1d":
                    return ControllerBlendTrees.CreateBlendTree1D(@params);
                case "create_blend_tree_2d":
                    return ControllerBlendTrees.CreateBlendTree2D(@params);
                case "add_blend_tree_child":
                    return ControllerBlendTrees.AddBlendTreeChild(@params);
                default:
                    return new
                    {
                        success = false,
                        message = $"Unknown controller action: {action}. Valid: create, add_state, add_transition, add_parameter, get_info, assign, add_layer, remove_layer, set_layer_weight, create_blend_tree_1d, create_blend_tree_2d, add_blend_tree_child",
                    };
            }
        }

        private static object HandleClipAction(JObject @params, string action)
        {
            switch (action)
            {
                case "get_curves":
                case "get_curve":
                case "replace_curve":
                case "delete_curve":
                    return ClipRoundTrip.Handle(@params, action);
                case "create":
                    return ClipCreate.Create(@params);
                case "get_info":
                    return ClipCreate.GetInfo(@params);
                case "add_curve":
                    return ClipCreate.AddCurve(@params);
                case "set_curve":
                    return ClipCreate.SetCurve(@params);
                case "set_vector_curve":
                    return ClipCreate.SetVectorCurve(@params);
                case "create_preset":
                    return ClipPresets.CreatePreset(@params);
                case "assign":
                    return ClipCreate.Assign(@params);
                case "add_event":
                    return ClipCreate.AddEvent(@params);
                case "remove_event":
                    return ClipCreate.RemoveEvent(@params);
                default:
                    return new
                    {
                        success = false,
                        message = $"Unknown clip action: {action}. Valid: create, get_info, add_curve, set_curve, set_vector_curve, create_preset, assign, add_event, remove_event",
                    };
            }
        }
    }
}

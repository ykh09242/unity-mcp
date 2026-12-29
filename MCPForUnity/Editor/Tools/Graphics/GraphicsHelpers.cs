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
    internal static class GraphicsHelpers
    {
        private static bool? _hasVolumeSystem;
        private static Type _volumeType;
        private static Type _volumeProfileType;
        private static Type _volumeComponentType;
        private static Type _volumeParameterType;

        internal static bool HasVolumeSystem
        {
            get
            {
                if (_hasVolumeSystem == null)
                    DetectPackages();
                return _hasVolumeSystem.Value;
            }
        }

        internal static bool HasURP => RenderPipelineUtility.GetActivePipeline() == RenderPipelineUtility.PipelineKind.Universal;

        internal static bool HasHDRP => RenderPipelineUtility.GetActivePipeline() == RenderPipelineUtility.PipelineKind.HighDefinition;

        internal static Type VolumeType
        {
            get
            {
                if (_hasVolumeSystem == null)
                    DetectPackages();
                return _volumeType;
            }
        }

        internal static Type VolumeProfileType
        {
            get
            {
                if (_hasVolumeSystem == null)
                    DetectPackages();
                return _volumeProfileType;
            }
        }

        internal static Type VolumeComponentType
        {
            get
            {
                if (_hasVolumeSystem == null)
                    DetectPackages();
                return _volumeComponentType;
            }
        }

        internal static Type VolumeParameterType
        {
            get
            {
                if (_hasVolumeSystem == null)
                    DetectPackages();
                return _volumeParameterType;
            }
        }

        private static void DetectPackages()
        {
            _volumeType = Type.GetType("UnityEngine.Rendering.Volume, Unity.RenderPipelines.Core.Runtime");
            _volumeProfileType = Type.GetType("UnityEngine.Rendering.VolumeProfile, Unity.RenderPipelines.Core.Runtime");
            _volumeComponentType = Type.GetType("UnityEngine.Rendering.VolumeComponent, Unity.RenderPipelines.Core.Runtime");
            _volumeParameterType = Type.GetType("UnityEngine.Rendering.VolumeParameter, Unity.RenderPipelines.Core.Runtime");
            _hasVolumeSystem = _volumeType != null && _volumeProfileType != null;
        }

        internal static Type ResolveVolumeComponentType(string effectName)
        {
            if (string.IsNullOrEmpty(effectName) || VolumeComponentType == null)
                return null;

            var derivedTypes = TypeCache.GetTypesDerivedFrom(VolumeComponentType);
            foreach (var t in derivedTypes)
            {
                if (t.IsAbstract)
                    continue;
                if (string.Equals(t.Name, effectName, StringComparison.OrdinalIgnoreCase))
                    return t;
            }
            return null;
        }

        internal static List<Type> GetAvailableEffectTypes()
        {
            if (VolumeComponentType == null)
                return new List<Type>();
            var derivedTypes = TypeCache.GetTypesDerivedFrom(VolumeComponentType);
            return derivedTypes.Where(t => !t.IsAbstract && !t.IsGenericType).OrderBy(t => t.Name).ToList();
        }

        internal static ErrorResponse ResolveSceneTarget(JToken selector, out GameObject target) =>
            selector?.Type == JTokenType.Integer || int.TryParse(selector?.ToString(), out _)
                ? GameObjectLookup.ResolveMutationTarget(selector, "by_id", includeInactive: true, out target)
                : GameObjectLookup.ResolveMutationTarget(selector, "by_path", includeInactive: false, out target);

        internal static Component FindVolume(JObject parameters, out ErrorResponse error, bool requireUnique = true)
        {
            error = null;
            JToken selector = new ToolParams(parameters).GetRaw("target");
            string target = selector?.Type == JTokenType.Null ? null : selector?.ToString();
            if (
                selector != null
                && selector.Type != JTokenType.Null
                && selector.Type != JTokenType.String
                && (selector.Type != JTokenType.Integer || !int.TryParse(target, out _))
            )
            {
                error = new ErrorResponse("'target' must be a volume path or a valid instance ID.");
                return null;
            }
            Component[] matches;
            if (int.TryParse(target, out int id))
            {
                var exact = GameObjectLookup.ResolveInstanceID(id);
                if (exact is Component component && VolumeType.IsInstanceOfType(component))
                    return component;
                matches = exact is GameObject host ? host.GetComponents(VolumeType) : Array.Empty<Component>();
            }
            else
            {
                matches = UnityFindObjectsCompat
                    .FindAll(VolumeType, includeInactive: requireUnique)
                    .OfType<Component>()
                    .Where(volume => string.IsNullOrEmpty(target) || GameObjectLookup.MatchesPath(volume.gameObject, target))
                    .ToArray();
            }
            if (matches.Length == 0)
            {
                error = new ErrorResponse("Volume not found. Specify 'target' (name or instance ID).");
                return null;
            }
            if (matches.Length == 1 || !requireUnique)
                return matches[0];
            var candidates = matches
                .Select(volume => new
                {
                    name = volume.gameObject.name,
                    instanceID = volume.GetInstanceIDCompat(),
                    gameObjectInstanceID = volume.gameObject.GetInstanceIDCompat(),
                    path = GameObjectLookup.GetGameObjectPath(volume.gameObject),
                    scene = volume.gameObject.scene.path,
                })
                .OrderBy(candidate => candidate.instanceID)
                .ToArray();
            error = new ErrorResponse("Multiple Volumes match. Specify a candidate's Volume component instanceID as 'target'.", new { candidates });
            return null;
        }

        internal static string GetPipelineName()
        {
            return RenderPipelineUtility.GetActivePipeline() switch
            {
                RenderPipelineUtility.PipelineKind.Universal => "Universal (URP)",
                RenderPipelineUtility.PipelineKind.HighDefinition => "High Definition (HDRP)",
                RenderPipelineUtility.PipelineKind.BuiltIn => "Built-in",
                RenderPipelineUtility.PipelineKind.Custom => "Custom",
                _ => "Unknown",
            };
        }

        internal static object ReadSerializedValue(SerializedProperty prop)
        {
            return prop.propertyType switch
            {
                SerializedPropertyType.Boolean => prop.boolValue,
                SerializedPropertyType.Integer => prop.type == "long" ? prop.longValue : (object)prop.intValue,
                SerializedPropertyType.Float => prop.floatValue,
                SerializedPropertyType.String => prop.stringValue,
                SerializedPropertyType.Enum => ReadSerializedEnumValue(prop),
                SerializedPropertyType.ObjectReference => prop.objectReferenceValue != null
                    ? (object)new { name = prop.objectReferenceValue.name, path = AssetDatabase.GetAssetPath(prop.objectReferenceValue) }
                    : null,
                SerializedPropertyType.Color => new[] { prop.colorValue.r, prop.colorValue.g, prop.colorValue.b, prop.colorValue.a },
                SerializedPropertyType.Vector2 => new[] { prop.vector2Value.x, prop.vector2Value.y },
                SerializedPropertyType.Vector3 => new[] { prop.vector3Value.x, prop.vector3Value.y, prop.vector3Value.z },
                SerializedPropertyType.LayerMask => prop.intValue,
                _ => prop.propertyType.ToString(),
            };
        }

        private static object ReadSerializedEnumValue(SerializedProperty prop)
        {
            int index = prop.enumValueIndex;
            var names = prop.enumNames;
            return index < names.Length ? names[prop.enumValueIndex] : (object)prop.enumValueIndex;
        }

        internal static bool ContainsNull(JToken value) =>
            value == null || value.Type == JTokenType.Null || value is JArray array && array.Any(item => item.Type == JTokenType.Null);

        internal static bool SetSerializedValue(SerializedProperty prop, JToken value)
        {
            if (ContainsNull(value) && prop.propertyType != SerializedPropertyType.ObjectReference)
                return false;
            try
            {
                switch (prop.propertyType)
                {
                    case SerializedPropertyType.Boolean:
                        prop.boolValue = ParamCoercion.CoerceBool(value, false);
                        return true;
                    case SerializedPropertyType.Integer:
                        if (prop.type == "long")
                            prop.longValue = ParamCoercion.CoerceLong(value, 0);
                        else
                            prop.intValue = ParamCoercion.CoerceInt(value, 0);
                        return true;
                    case SerializedPropertyType.Float:
                        prop.floatValue = ParamCoercion.CoerceFloat(value, 0f);
                        return true;
                    case SerializedPropertyType.String:
                        prop.stringValue = Runtime.Serialization.JsonScalarConversion.InvariantText(value);
                        return true;
                    case SerializedPropertyType.Enum:
                        if (value.Type == JTokenType.String)
                        {
                            var names = prop.enumNames;
                            for (int i = 0; i < names.Length; i++)
                            {
                                if (string.Equals(names[i], value.ToString(), StringComparison.OrdinalIgnoreCase))
                                {
                                    prop.enumValueIndex = i;
                                    return true;
                                }
                            }
                        }
                        prop.enumValueIndex = ParamCoercion.CoerceInt(value, 0);
                        return true;
                    case SerializedPropertyType.ObjectReference:
                        if (value.Type == JTokenType.String)
                        {
                            string path = value.ToString();
                            var asset = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(
                                AssetPathUtility.GetAssetReferencePath(path, allowPackages: true, allowBuiltIn: true)
                            );
                            if (asset != null)
                            {
                                prop.objectReferenceValue = asset;
                                return true;
                            }
                        }
                        else if (value.Type == JTokenType.Object)
                        {
                            string path = value["path"]?.ToString();
                            if (!string.IsNullOrEmpty(path))
                            {
                                var asset = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(
                                    AssetPathUtility.GetAssetReferencePath(path, allowPackages: true, allowBuiltIn: true)
                                );
                                if (asset != null)
                                {
                                    prop.objectReferenceValue = asset;
                                    return true;
                                }
                            }
                        }
                        else if (value.Type == JTokenType.Null)
                        {
                            prop.objectReferenceValue = null;
                            return true;
                        }
                        return false;
                    case SerializedPropertyType.Color:
                        if (value is JArray colorArr && colorArr.Count >= 3)
                        {
                            prop.colorValue = new Color(
                                colorArr[0].ReadScalar<float>(),
                                colorArr[1].ReadScalar<float>(),
                                colorArr[2].ReadScalar<float>(),
                                colorArr.Count >= 4 ? colorArr[3].ReadScalar<float>() : 1f
                            );
                            return true;
                        }
                        return false;
                    case SerializedPropertyType.Vector2:
                        if (value is JArray v2Arr && v2Arr.Count >= 2)
                        {
                            prop.vector2Value = new Vector2(v2Arr[0].ReadScalar<float>(), v2Arr[1].ReadScalar<float>());
                            return true;
                        }
                        return false;
                    case SerializedPropertyType.Vector3:
                        if (value is JArray v3Arr && v3Arr.Count >= 3)
                        {
                            prop.vector3Value = new Vector3(v3Arr[0].ReadScalar<float>(), v3Arr[1].ReadScalar<float>(), v3Arr[2].ReadScalar<float>());
                            return true;
                        }
                        return false;
                    case SerializedPropertyType.LayerMask:
                        prop.intValue = ParamCoercion.CoerceInt(value, 0);
                        return true;
                    default:
                        return false;
                }
            }
            catch
            {
                return false;
            }
        }

        internal static void MarkDirty(UnityEngine.Object obj)
        {
            if (obj == null)
                return;
            EditorUtility.SetDirty(obj);
            if (obj is Component comp)
            {
                if (comp.gameObject.scene.IsValid() && comp.gameObject.scene.isLoaded)
                    MCPForUnity.Editor.Helpers.SceneEditing.MarkDirty(comp.gameObject.scene);
            }
        }
    }
}

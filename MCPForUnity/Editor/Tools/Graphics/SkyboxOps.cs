using System;
using System.Collections.Generic;
using System.Reflection;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace MCPForUnity.Editor.Tools.Graphics
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal static class SkyboxOps
    {
        private static readonly PropertyInfo ReflectionTextureProperty = FindReflectionTextureProperty("customReflectionTexture")
            ?? FindReflectionTextureProperty("customReflection");

        private static Texture CustomReflectionTexture => ReflectionTextureProperty?.GetValue(null) as Texture;

        private static PropertyInfo FindReflectionTextureProperty(string name)
        {
            var property = typeof(RenderSettings).GetProperty(name, BindingFlags.Public | BindingFlags.Static);
            return property?.GetGetMethod() != null && typeof(Texture).IsAssignableFrom(property.PropertyType) ? property : null;
        }

        // ---------------------------------------------------------------
        // skybox_get — read all environment settings
        // ---------------------------------------------------------------
        public static object GetEnvironment(JObject @params)
        {
            var skyMat = RenderSettings.skybox;
            var sun = RenderSettings.sun;

            object matInfo = null;
            if (skyMat != null)
            {
                var props = new List<object>();
                var shader = skyMat.shader;
                int count = shader.GetPropertyCount();
                for (int i = 0; i < count; i++)
                {
                    string propName = shader.GetPropertyName(i);
                    var propType = shader.GetPropertyType(i);
                    object val = ReadMaterialProperty(skyMat, propName, propType);
                    props.Add(
                        new
                        {
                            name = propName,
                            type = propType.ToString(),
                            value = val,
                        }
                    );
                }
                matInfo = new
                {
                    name = skyMat.name,
                    shader = shader.name,
                    path = AssetDatabase.GetAssetPath(skyMat),
                    properties = props,
                };
            }

            var customReflection = CustomReflectionTexture;
            return new
            {
                success = true,
                message = "Environment settings retrieved.",
                data = new
                {
                    skybox = matInfo,
                    ambient = new
                    {
                        mode = RenderSettings.ambientMode.ToString(),
                        skyColor = ColorToArray(RenderSettings.ambientSkyColor),
                        equatorColor = ColorToArray(RenderSettings.ambientEquatorColor),
                        groundColor = ColorToArray(RenderSettings.ambientGroundColor),
                        ambientLight = ColorToArray(RenderSettings.ambientLight),
                        intensity = RenderSettings.ambientIntensity,
                    },
                    fog = new
                    {
                        enabled = RenderSettings.fog,
                        mode = RenderSettings.fogMode.ToString(),
                        color = ColorToArray(RenderSettings.fogColor),
                        density = RenderSettings.fogDensity,
                        startDistance = RenderSettings.fogStartDistance,
                        endDistance = RenderSettings.fogEndDistance,
                    },
                    reflection = new
                    {
                        intensity = RenderSettings.reflectionIntensity,
                        bounces = RenderSettings.reflectionBounces,
                        mode = RenderSettings.defaultReflectionMode.ToString(),
                        resolution = RenderSettings.defaultReflectionResolution,
                        customCubemap = customReflection != null ? AssetDatabase.GetAssetPath(customReflection) : null,
                    },
                    sun = sun != null ? (object)new { name = sun.gameObject.name, instanceID = sun.gameObject.GetInstanceIDCompat() } : null,
                    subtractiveShadowColor = ColorToArray(RenderSettings.subtractiveShadowColor),
                },
            };
        }

        // ---------------------------------------------------------------
        // skybox_set_material — assign a skybox material
        // ---------------------------------------------------------------
        private static void RecordLighting(string name)
        {
            if (Application.isPlaying)
                return;
            var method = typeof(RenderSettings).GetMethod("GetRenderSettings", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (!(method?.Invoke(null, null) is UnityEngine.Object settings) || settings == null)
                throw new InvalidOperationException("This Unity version cannot record RenderSettings for Undo.");
            Undo.IncrementCurrentGroup();
            Undo.SetCurrentGroupName(name);
            Undo.RegisterCompleteObjectUndo(settings, name);
            Undo.IncrementCurrentGroup();
        }

        public static object SetMaterial(JObject @params)
        {
            var p = new ToolParams(@params);
            string materialPath = p.Get("material") ?? p.Get("path") ?? p.Get("material_path");
            if (string.IsNullOrEmpty(materialPath))
                return new ErrorResponse("'material' (asset path) is required.");

            var mat = AssetDatabase.LoadAssetAtPath<Material>(AssetPathUtility.GetAssetReferencePath(materialPath, allowPackages: true, allowBuiltIn: true));
            if (mat == null)
                return new ErrorResponse($"Material not found at '{materialPath}'.");

            RecordLighting("Set skybox");
            RenderSettings.skybox = mat;
            MarkSceneDirty();

            return new
            {
                success = true,
                message = $"Skybox set to '{mat.name}' (shader: {mat.shader.name}).",
                data = new
                {
                    material = mat.name,
                    shader = mat.shader.name,
                    path = materialPath,
                    verification = RenderingObservation.Environment(),
                },
            };
        }

        // ---------------------------------------------------------------
        // skybox_set_properties — modify properties on the current skybox material
        // ---------------------------------------------------------------
        public static object SetMaterialProperties(JObject @params)
        {
            var p = new ToolParams(@params);
            var skyMat = RenderSettings.skybox;
            if (skyMat == null)
                return new ErrorResponse("No skybox material is set.");

            var propsRaw = p.GetRaw("properties") ?? p.GetRaw("parameters");
            if (propsRaw == null || propsRaw.Type != JTokenType.Object)
                return new ErrorResponse("'properties' dict is required.");

            var ownershipError = GraphicsMutationGuard.Validate(skyMat);
            if (ownershipError != null)
                return ownershipError;

            string ResolveProperty(string name) =>
                skyMat.HasProperty(name) ? name
                : skyMat.HasProperty("_" + name) ? "_" + name
                : null;
            if (ToolParams.RejectDuplicateWrites(((JObject)propsRaw).Properties(), ResolveProperty) is ErrorResponse duplicate)
                return duplicate;

            var set = new List<string>();
            var failed = new List<string>();
            var observedProperties = new List<string>();
            var requested = new Dictionary<string, JToken>();
            var preview = new Material(skyMat);
            try
            {
                foreach (var kvp in (JObject)propsRaw)
                {
                    string propName = ResolveProperty(kvp.Key);
                    if (propName == null)
                    {
                        failed.Add(kvp.Key);
                        continue;
                    }

                    if (GraphicsHelpers.ContainsNull(kvp.Value))
                    {
                        int index = skyMat.shader.FindPropertyIndex(propName);
                        if (index < 0 || skyMat.shader.GetPropertyType(index) != ShaderPropertyType.Texture || kvp.Value.Type != JTokenType.Null)
                            return new ErrorResponse($"'{kvp.Key}' cannot contain null.");
                    }

                    if (SetMaterialProperty(preview, propName, kvp.Value))
                    {
                        requested[propName] = kvp.Value;
                        set.Add(kvp.Key);
                        if (observedProperties.Count < 65)
                            observedProperties.Add(propName);
                    }
                    else
                        failed.Add(kvp.Key);
                }

                var changed = new List<string>();
                foreach (string property in requested.Keys)
                    if (!SameMaterialProperty(skyMat, preview, property))
                        changed.Add(property);
                if (changed.Count != 0)
                {
                    if (AssetDatabase.Contains(skyMat) && AssetPathUtility.PendingAssetEdits(skyMat) is string pending)
                        return new ErrorResponse(pending);
                    foreach (string property in changed)
                        SetMaterialProperty(skyMat, property, requested[property]);
                    EditorUtility.SetDirty(skyMat);
                    if (AssetDatabase.Contains(skyMat))
                        AssetDatabase.SaveAssetIfDirty(skyMat);
                    MarkSceneDirty();
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(preview);
            }

            var verification = RenderingObservation.Material(skyMat, observedProperties, failed: failed);
            if (set.Count == 0)
                return new ErrorResponse(
                    "No skybox properties could be applied.",
                    new
                    {
                        set,
                        failed,
                        verification,
                    }
                );
            return new
            {
                success = true,
                message = $"Set {set.Count} property(ies) on skybox material '{skyMat.name}'.",
                data = new
                {
                    material = skyMat.name,
                    set,
                    failed,
                    verification,
                },
            };
        }

        // ---------------------------------------------------------------
        // skybox_set_ambient — set ambient lighting mode and colors
        // ---------------------------------------------------------------
        public static object SetAmbient(JObject @params)
        {
            var p = new ToolParams(@params);

            string modeStr = p.Get("ambient_mode") ?? p.Get("mode");
            var mode = RenderSettings.ambientMode;
            if (!string.IsNullOrEmpty(modeStr))
            {
                if (!Enum.TryParse(modeStr, true, out mode) || !Enum.IsDefined(typeof(AmbientMode), mode))
                    return new ErrorResponse($"Invalid ambient mode '{modeStr}'. Valid: Skybox, Trilight, Flat, Custom.");
            }

            var skyColor = ParseColorToken(p.GetRaw("color") ?? p.GetRaw("sky_color"));
            var equatorColor = ParseColorToken(p.GetRaw("equator_color"));
            var groundColor = ParseColorToken(p.GetRaw("ground_color"));
            var intensity = p.GetFloat("intensity");

            RecordLighting("Set ambient lighting");
            if (!string.IsNullOrEmpty(modeStr))
                RenderSettings.ambientMode = mode;
            if (skyColor.HasValue)
                RenderSettings.ambientSkyColor = skyColor.Value;

            if (equatorColor.HasValue)
                RenderSettings.ambientEquatorColor = equatorColor.Value;

            if (groundColor.HasValue)
                RenderSettings.ambientGroundColor = groundColor.Value;

            if (intensity.HasValue)
                RenderSettings.ambientIntensity = intensity.Value;

            MarkSceneDirty();

            return new
            {
                success = true,
                message = $"Ambient lighting updated (mode: {RenderSettings.ambientMode}).",
                data = new
                {
                    mode = RenderSettings.ambientMode.ToString(),
                    skyColor = ColorToArray(RenderSettings.ambientSkyColor),
                    equatorColor = ColorToArray(RenderSettings.ambientEquatorColor),
                    groundColor = ColorToArray(RenderSettings.ambientGroundColor),
                    intensity = RenderSettings.ambientIntensity,
                    verification = RenderingObservation.Environment(),
                },
            };
        }

        // ---------------------------------------------------------------
        // skybox_set_fog — enable/configure fog
        // ---------------------------------------------------------------
        public static object SetFog(JObject @params)
        {
            var p = new ToolParams(@params);

            string modeStr = p.Get("fog_mode") ?? p.Get("mode");
            var fogMode = RenderSettings.fogMode;
            if (!string.IsNullOrEmpty(modeStr))
            {
                if (!Enum.TryParse(modeStr, true, out fogMode) || !Enum.IsDefined(typeof(FogMode), fogMode))
                    return new ErrorResponse($"Invalid fog mode '{modeStr}'. Valid: Linear, Exponential, ExponentialSquared.");
            }

            var enabledToken = p.GetRaw("fog_enabled") ?? p.GetRaw("enabled");
            bool enabled = ParamCoercion.CoerceBool(enabledToken, RenderSettings.fog);
            var fogColor = ParseColorToken(p.GetRaw("fog_color") ?? p.GetRaw("color"));
            var density = p.GetFloat("fog_density") ?? p.GetFloat("density");
            var start = p.GetFloat("fog_start") ?? p.GetFloat("start");
            var end = p.GetFloat("fog_end") ?? p.GetFloat("end");

            RecordLighting("Set fog");
            if (enabledToken != null && enabledToken.Type != JTokenType.Null)
                RenderSettings.fog = enabled;
            if (!string.IsNullOrEmpty(modeStr))
                RenderSettings.fogMode = fogMode;

            if (fogColor.HasValue)
                RenderSettings.fogColor = fogColor.Value;

            if (density.HasValue)
                RenderSettings.fogDensity = density.Value;

            if (start.HasValue)
                RenderSettings.fogStartDistance = start.Value;

            if (end.HasValue)
                RenderSettings.fogEndDistance = end.Value;

            MarkSceneDirty();

            return new
            {
                success = true,
                message = $"Fog settings updated (enabled: {RenderSettings.fog}, mode: {RenderSettings.fogMode}).",
                data = new
                {
                    enabled = RenderSettings.fog,
                    mode = RenderSettings.fogMode.ToString(),
                    color = ColorToArray(RenderSettings.fogColor),
                    density = RenderSettings.fogDensity,
                    startDistance = RenderSettings.fogStartDistance,
                    endDistance = RenderSettings.fogEndDistance,
                    verification = RenderingObservation.Environment(),
                },
            };
        }

        // ---------------------------------------------------------------
        // skybox_set_reflection — configure environment reflections
        // ---------------------------------------------------------------
        public static object SetReflection(JObject @params)
        {
            var p = new ToolParams(@params);

            string modeStr = p.Get("reflection_mode") ?? p.Get("mode");
            var mode = RenderSettings.defaultReflectionMode;
            if (!string.IsNullOrEmpty(modeStr) && (!Enum.TryParse(modeStr, true, out mode) || !Enum.IsDefined(typeof(DefaultReflectionMode), mode)))
                return new ErrorResponse($"Invalid reflection mode '{modeStr}'. Valid: Skybox, Custom.");

            var intensity = p.GetFloat("intensity");
            var bounces = p.GetInt("bounces");
            var resolution = p.GetInt("resolution");
            string cubemapPath = p.Get("path") ?? p.Get("cubemap_path");
            Texture cubemap = null;
            if (!string.IsNullOrEmpty(cubemapPath))
            {
                cubemap = AssetDatabase.LoadAssetAtPath<Texture>(AssetPathUtility.GetAssetReferencePath(cubemapPath, allowPackages: true, allowBuiltIn: true));
                if (cubemap == null)
                    return new ErrorResponse($"Cubemap not found at '{cubemapPath}'.");
                if (cubemap.dimension != TextureDimension.Cube)
                    return new ErrorResponse($"Reflection texture at '{cubemapPath}' must have Cube dimension.");
                if (ReflectionTextureProperty?.GetSetMethod() == null || !ReflectionTextureProperty.PropertyType.IsInstanceOfType(cubemap))
                    return new ErrorResponse($"The installed Unity reflection API cannot assign a {cubemap.GetType().Name} as the custom reflection texture.");
            }

            RecordLighting("Set environment reflections");
            if (cubemap != null)
                ReflectionTextureProperty.SetValue(null, cubemap);

            if (intensity.HasValue)
                RenderSettings.reflectionIntensity = intensity.Value;

            if (bounces.HasValue)
                RenderSettings.reflectionBounces = bounces.Value;

            if (!string.IsNullOrEmpty(modeStr))
            {
                RenderSettings.defaultReflectionMode = mode;
            }

            if (resolution.HasValue)
                RenderSettings.defaultReflectionResolution = resolution.Value;

            MarkSceneDirty();

            var customReflection = CustomReflectionTexture;
            return new
            {
                success = true,
                message = $"Reflection settings updated (intensity: {RenderSettings.reflectionIntensity}, bounces: {RenderSettings.reflectionBounces}).",
                data = new
                {
                    intensity = RenderSettings.reflectionIntensity,
                    bounces = RenderSettings.reflectionBounces,
                    mode = RenderSettings.defaultReflectionMode.ToString(),
                    resolution = RenderSettings.defaultReflectionResolution,
                    customCubemap = customReflection != null ? AssetDatabase.GetAssetPath(customReflection) : null,
                    verification = RenderingObservation.Environment(),
                },
            };
        }

        // ---------------------------------------------------------------
        // skybox_set_sun — set the sun source light
        // ---------------------------------------------------------------
        public static object SetSun(JObject @params)
        {
            var p = new ToolParams(@params);
            var targetToken = p.GetRaw("target") ?? p.GetRaw("name");
            if (targetToken != null && targetToken.Type != JTokenType.Null && targetToken.Type != JTokenType.String && targetToken.Type != JTokenType.Integer)
                return new ErrorResponse("'target' must be a GameObject name or integer instance ID.");
            string target = p.Get("target") ?? p.Get("name");
            if (string.IsNullOrEmpty(target))
                return new ErrorResponse("'target' (light GameObject name or instance ID) is required.");

            var selectionError = GraphicsHelpers.ResolveSceneTarget(targetToken, out var go);
            if (selectionError != null)
                return selectionError;

            if (!go.TryGetComponent(out Light light))
                return new ErrorResponse($"'{go.name}' does not have a Light component.");

            RecordLighting("Set sun");
            RenderSettings.sun = light;
            MarkSceneDirty();

            return new
            {
                success = true,
                message = $"Sun source set to '{go.name}'.",
                data = new
                {
                    name = go.name,
                    instanceID = go.GetInstanceIDCompat(),
                    lightType = light.type.ToString(),
                    verification = RenderingObservation.Environment(),
                },
            };
        }

        // ---------------------------------------------------------------
        // Helpers
        // ---------------------------------------------------------------

        private static float[] ColorToArray(Color c)
        {
            return new[] { c.r, c.g, c.b, c.a };
        }

        private static Color ArrayToColor(float[] arr)
        {
            return new Color(arr[0], arr[1], arr[2], arr.Length >= 4 ? arr[3] : 1f);
        }

        private static Color? ParseColorToken(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null)
                return null;
            if (token is JArray arr && arr.Count >= 3)
            {
                return new Color(
                    arr[0].ReadScalar<float>(),
                    arr[1].ReadScalar<float>(),
                    arr[2].ReadScalar<float>(),
                    arr.Count >= 4 ? arr[3].ReadScalar<float>() : 1f
                );
            }
            return null;
        }

        private static object ReadMaterialProperty(Material mat, string propName, ShaderPropertyType propType)
        {
            switch (propType)
            {
                case ShaderPropertyType.Color:
                    return ColorToArray(mat.GetColor(propName));
                case ShaderPropertyType.Float:
                case ShaderPropertyType.Range:
                    return mat.GetFloat(propName);
                case ShaderPropertyType.Int:
                    return mat.GetInteger(propName);
                case ShaderPropertyType.Vector:
                    var v = mat.GetVector(propName);
                    return new[] { v.x, v.y, v.z, v.w };
                case ShaderPropertyType.Texture:
                    var tex = mat.GetTexture(propName);
                    return tex != null ? AssetDatabase.GetAssetPath(tex) : null;
                default:
                    return null;
            }
        }

        private static bool SameMaterialProperty(Material original, Material preview, string name)
        {
            var type = original.shader.GetPropertyType(original.shader.FindPropertyIndex(name));
            return type switch
            {
                ShaderPropertyType.Texture => original.GetTexture(name) == preview.GetTexture(name),
                ShaderPropertyType.Color => original.GetColor(name).Equals(preview.GetColor(name)),
                ShaderPropertyType.Vector => original.GetVector(name).Equals(preview.GetVector(name)),
                ShaderPropertyType.Int => original.GetInteger(name) == preview.GetInteger(name),
                _ => original.GetFloat(name).Equals(preview.GetFloat(name)),
            };
        }

        private static bool SetMaterialProperty(Material mat, string propName, JToken value)
        {
            int propIdx = mat.shader.FindPropertyIndex(propName);
            if (propIdx < 0)
                return false;

            var propType = mat.shader.GetPropertyType(propIdx);
            try
            {
                switch (propType)
                {
                    case ShaderPropertyType.Color:
                        if (value is JArray colorArr && colorArr.Count >= 3)
                        {
                            mat.SetColor(
                                propName,
                                new Color(
                                    colorArr[0].ReadScalar<float>(),
                                    colorArr[1].ReadScalar<float>(),
                                    colorArr[2].ReadScalar<float>(),
                                    colorArr.Count >= 4 ? colorArr[3].ReadScalar<float>() : 1f
                                )
                            );
                            return true;
                        }
                        return false;
                    case ShaderPropertyType.Float:
                    case ShaderPropertyType.Range:
                        mat.SetFloat(propName, value.ReadScalar<float>());
                        return true;
                    case ShaderPropertyType.Int:
                        mat.SetInteger(propName, value.ReadScalar<int>());
                        return true;
                    case ShaderPropertyType.Vector:
                        if (value is JArray vecArr && vecArr.Count >= 2)
                        {
                            mat.SetVector(
                                propName,
                                new Vector4(
                                    vecArr[0].ReadScalar<float>(),
                                    vecArr[1].ReadScalar<float>(),
                                    vecArr.Count >= 3 ? vecArr[2].ReadScalar<float>() : 0f,
                                    vecArr.Count >= 4 ? vecArr[3].ReadScalar<float>() : 0f
                                )
                            );
                            return true;
                        }
                        return false;
                    case ShaderPropertyType.Texture:
                        if (value.Type == JTokenType.String)
                        {
                            var tex = AssetDatabase.LoadAssetAtPath<Texture>(
                                AssetPathUtility.GetAssetReferencePath(value.ToString(), allowPackages: true, allowBuiltIn: true)
                            );
                            if (tex != null)
                            {
                                mat.SetTexture(propName, tex);
                                return true;
                            }
                        }
                        else if (value.Type == JTokenType.Null)
                        {
                            mat.SetTexture(propName, null);
                            return true;
                        }
                        return false;
                    default:
                        return false;
                }
            }
            catch
            {
                return false;
            }
        }

        private static void MarkSceneDirty()
        {
            MCPForUnity.Editor.Helpers.SceneEditing.MarkDirty(UnityEditor.SceneManagement.EditorSceneManager.GetActiveScene());
        }
    }
}

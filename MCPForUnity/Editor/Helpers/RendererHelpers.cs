using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Helpers
{
    /// <summary>
    /// Utility class for common Renderer property operations.
    /// Used by ManageVFX for ParticleSystem, LineRenderer, and TrailRenderer components.
    /// </summary>
    public static class RendererHelpers
    {
        internal static T DefinedOption<T>(JToken token, string key)
            where T : struct, Enum
        {
            string value = token.ToString();
            if (!value.Contains(",") && Enum.TryParse<T>(value, true, out var parsed) && Enum.IsDefined(typeof(T), parsed))
                return parsed;
            throw new ArgumentException($"Invalid {key} '{value}'. Expected one of: {string.Join(", ", Enum.GetNames(typeof(T)))}.");
        }

        public readonly struct EnsureMaterialResult
        {
            public EnsureMaterialResult(bool materialReplaced, string replacementReason)
            {
                MaterialReplaced = materialReplaced;
                ReplacementReason = replacementReason ?? string.Empty;
            }

            public bool MaterialReplaced { get; }
            public string ReplacementReason { get; }
        }

        internal static bool RequiresSavedMaterial(Renderer renderer) =>
            renderer != null
            && (EditorUtility.IsPersistent(renderer) || UnityEditor.SceneManagement.PrefabStageUtility.GetPrefabStage(renderer.gameObject) != null);

        internal static void RequireInstanceTarget(Renderer renderer)
        {
            if (RequiresSavedMaterial(renderer))
                throw new ArgumentException(
                    "Instance materials cannot be saved on a prefab asset or in Prefab Stage. Assign a shared material asset or use create_unique for color."
                );
        }

        /// <summary>
        /// Ensures a renderer has a material assigned. If not, auto-assigns a default material
        /// based on the render pipeline and component type.
        /// </summary>
        /// <param name="renderer">The renderer to check</param>
        public static EnsureMaterialResult EnsureMaterial(Renderer renderer) => EnsureMaterial(renderer, null);

        internal static EnsureMaterialResult EnsureMaterial(Renderer renderer, Action<Material> validateReplacement)
        {
            if (renderer == null)
            {
                return new EnsureMaterialResult(false, "renderer_missing");
            }

            var existingMaterial = renderer.sharedMaterial;
            string replacementReason = string.Empty;
            bool pipelineInvalid = RenderPipelineUtility.IsMaterialInvalidForActivePipeline(existingMaterial, out string pipelineReason);
            if (!pipelineInvalid)
            {
                return new EnsureMaterialResult(false, string.Empty);
            }

            if (existingMaterial != null)
            {
                var shaderName = existingMaterial.shader != null ? existingMaterial.shader.name : "(null)";
                McpLog.Warn($"[RendererHelpers] Replacing invalid VFX material '{existingMaterial.name}' (shader: {shaderName}).");
                replacementReason = !string.IsNullOrWhiteSpace(pipelineReason) ? pipelineReason : "invalid_material";
            }
            else
            {
                replacementReason = "missing_material";
            }

            Material replacement = ResolveReplacementMaterial(renderer);
            if (replacement != null)
            {
                if (RequiresSavedMaterial(renderer) && !EditorUtility.IsPersistent(replacement))
                    return new EnsureMaterialResult(false, "prefab_requires_saved_material");
                validateReplacement?.Invoke(replacement);
                Undo.RecordObject(renderer, "Assign default renderer material");
                renderer.sharedMaterial = replacement;
                PrefabUtility.RecordPrefabInstancePropertyModifications(renderer);
                EditorUtility.SetDirty(renderer);
                return new EnsureMaterialResult(true, replacementReason);
            }

            return new EnsureMaterialResult(false, replacementReason);
        }

        private static Material ResolveReplacementMaterial(Renderer renderer)
        {
            if (renderer is ParticleSystemRenderer)
            {
                return RenderPipelineUtility.GetOrCreateDefaultVFXMaterial(RenderPipelineUtility.VFXComponentType.ParticleSystem);
            }
            if (renderer is LineRenderer)
            {
                return RenderPipelineUtility.GetOrCreateDefaultVFXMaterial(RenderPipelineUtility.VFXComponentType.LineRenderer);
            }
            if (renderer is TrailRenderer)
            {
                return RenderPipelineUtility.GetOrCreateDefaultVFXMaterial(RenderPipelineUtility.VFXComponentType.TrailRenderer);
            }
            return RenderPipelineUtility.GetOrCreateDefaultSceneMaterial();
        }

        /// <summary>
        /// Applies common Renderer properties (shadows, lighting, probes, sorting, rendering layer).
        /// Used by ParticleSetRenderer, LineSetProperties, TrailSetProperties.
        /// </summary>
        public static void ApplyCommonRendererProperties(Renderer renderer, JObject @params, List<string> changes)
        {
            PrepareCommonRendererProperties(renderer, @params, changes)();
        }

        /// <summary>
        /// Parses common renderer properties without changing the renderer.
        /// The returned action applies the values in their original order.
        /// </summary>
        public static Action PrepareCommonRendererProperties(Renderer renderer, JObject @params, List<string> changes)
        {
            Action apply = () => { };
            // Shadows
            if (@params["shadowCastingMode"] != null)
            {
                var shadowMode = DefinedOption<UnityEngine.Rendering.ShadowCastingMode>(@params["shadowCastingMode"], "shadowCastingMode");
                apply += () => renderer.shadowCastingMode = shadowMode;
                changes.Add("shadowCastingMode");
            }
            if (@params["receiveShadows"] != null)
            {
                bool value = @params["receiveShadows"].ReadScalar<bool>();
                apply += () => renderer.receiveShadows = value;
                changes.Add("receiveShadows");
            }
            // Note: shadowBias is only available on specific renderer types (e.g., ParticleSystemRenderer), not base Renderer

            // Lighting and probes
            if (@params["lightProbeUsage"] != null)
            {
                var probeUsage = DefinedOption<UnityEngine.Rendering.LightProbeUsage>(@params["lightProbeUsage"], "lightProbeUsage");
                apply += () => renderer.lightProbeUsage = probeUsage;
                changes.Add("lightProbeUsage");
            }
            if (@params["reflectionProbeUsage"] != null)
            {
                var reflectionUsage = DefinedOption<UnityEngine.Rendering.ReflectionProbeUsage>(@params["reflectionProbeUsage"], "reflectionProbeUsage");
                apply += () => renderer.reflectionProbeUsage = reflectionUsage;
                changes.Add("reflectionProbeUsage");
            }

            // Motion vectors
            if (@params["motionVectorGenerationMode"] != null)
            {
                var motionMode = DefinedOption<MotionVectorGenerationMode>(@params["motionVectorGenerationMode"], "motionVectorGenerationMode");
                apply += () => renderer.motionVectorGenerationMode = motionMode;
                changes.Add("motionVectorGenerationMode");
            }

            // Sorting
            if (@params["sortingOrder"] != null)
            {
                int value = @params["sortingOrder"].ReadScalar<int>();
                apply += () => renderer.sortingOrder = value;
                changes.Add("sortingOrder");
            }
            if (@params["sortingLayerName"] != null)
            {
                string value = @params["sortingLayerName"].ToString();
                apply += () => renderer.sortingLayerName = value;
                changes.Add("sortingLayerName");
            }
            if (@params["sortingLayerID"] != null)
            {
                int value = @params["sortingLayerID"].ReadScalar<int>();
                apply += () => renderer.sortingLayerID = value;
                changes.Add("sortingLayerID");
            }

            // Rendering layer mask (for SRP)
            if (@params["renderingLayerMask"] != null)
            {
                uint value = @params["renderingLayerMask"].ReadScalar<uint>();
                apply += () => renderer.renderingLayerMask = value;
                changes.Add("renderingLayerMask");
            }
            return apply;
        }

        /// <summary>
        /// Gets common Renderer properties for GetInfo methods.
        /// </summary>
        public static object GetCommonRendererInfo(Renderer renderer)
        {
            return new
            {
                shadowCastingMode = renderer.shadowCastingMode.ToString(),
                receiveShadows = renderer.receiveShadows,
                lightProbeUsage = renderer.lightProbeUsage.ToString(),
                reflectionProbeUsage = renderer.reflectionProbeUsage.ToString(),
                sortingOrder = renderer.sortingOrder,
                sortingLayerName = renderer.sortingLayerName,
                renderingLayerMask = renderer.renderingLayerMask,
            };
        }

        /// <summary>
        /// Sets width properties for LineRenderer or TrailRenderer.
        /// </summary>
        /// <param name="params">JSON parameters containing width, startWidth, endWidth, widthCurve, widthMultiplier</param>
        /// <param name="changes">List to track changed properties</param>
        /// <param name="setStartWidth">Action to set start width</param>
        /// <param name="setEndWidth">Action to set end width</param>
        /// <param name="setWidthCurve">Action to set width curve</param>
        /// <param name="setWidthMultiplier">Action to set width multiplier</param>
        /// <param name="parseAnimationCurve">Function to parse animation curve from JToken</param>
        public static void ApplyWidthProperties(
            JObject @params,
            List<string> changes,
            Action<float> setStartWidth,
            Action<float> setEndWidth,
            Action<AnimationCurve> setWidthCurve,
            Action<float> setWidthMultiplier,
            Func<JToken, float, AnimationCurve> parseAnimationCurve
        )
        {
            if (@params["width"] != null)
            {
                float w = @params["width"].ReadScalar<float>();
                setStartWidth(w);
                setEndWidth(w);
                changes.Add("width");
            }
            if (@params["startWidth"] != null)
            {
                setStartWidth(@params["startWidth"].ReadScalar<float>());
                changes.Add("startWidth");
            }
            if (@params["endWidth"] != null)
            {
                setEndWidth(@params["endWidth"].ReadScalar<float>());
                changes.Add("endWidth");
            }
            if (@params["widthCurve"] != null)
            {
                setWidthCurve(parseAnimationCurve(@params["widthCurve"], 1f));
                changes.Add("widthCurve");
            }
            if (@params["widthMultiplier"] != null)
            {
                setWidthMultiplier(@params["widthMultiplier"].ReadScalar<float>());
                changes.Add("widthMultiplier");
            }
        }

        /// <summary>
        /// Sets color properties for LineRenderer or TrailRenderer.
        /// </summary>
        /// <param name="params">JSON parameters containing color, startColor, endColor, gradient</param>
        /// <param name="changes">List to track changed properties</param>
        /// <param name="setStartColor">Action to set start color</param>
        /// <param name="setEndColor">Action to set end color</param>
        /// <param name="setGradient">Action to set gradient</param>
        /// <param name="parseColor">Function to parse color from JToken</param>
        /// <param name="parseGradient">Function to parse gradient from JToken</param>
        /// <param name="fadeEndAlpha">If true, sets end color alpha to 0 when using single color</param>
        public static void ApplyColorProperties(
            JObject @params,
            List<string> changes,
            Action<Color> setStartColor,
            Action<Color> setEndColor,
            Action<Gradient> setGradient,
            Func<JToken, Color> parseColor,
            Func<JToken, Gradient> parseGradient,
            bool fadeEndAlpha = false
        )
        {
            PrepareColorProperties(@params, changes, setStartColor, setEndColor, setGradient, parseColor, parseGradient, fadeEndAlpha)();
        }

        /// <summary>
        /// Parses all color properties before returning their setters, preserving override order.
        /// </summary>
        public static Action PrepareColorProperties(
            JObject @params,
            List<string> changes,
            Action<Color> setStartColor,
            Action<Color> setEndColor,
            Action<Gradient> setGradient,
            Func<JToken, Color> parseColor,
            Func<JToken, Gradient> parseGradient,
            bool fadeEndAlpha = false
        )
        {
            var updates = new List<Action>();
            if (@params["color"] != null)
            {
                Color c = parseColor(@params["color"]);
                updates.Add(() => setStartColor(c));
                updates.Add(() => setEndColor(fadeEndAlpha ? new Color(c.r, c.g, c.b, 0f) : c));
                changes.Add("color");
            }
            if (@params["startColor"] != null)
            {
                Color c = parseColor(@params["startColor"]);
                updates.Add(() => setStartColor(c));
                changes.Add("startColor");
            }
            if (@params["endColor"] != null)
            {
                Color c = parseColor(@params["endColor"]);
                updates.Add(() => setEndColor(c));
                changes.Add("endColor");
            }
            if (@params["gradient"] != null)
            {
                Gradient gradient = parseGradient(@params["gradient"]);
                updates.Add(() => setGradient(gradient));
                changes.Add("gradient");
            }
            return () =>
            {
                foreach (var update in updates)
                    update();
            };
        }

        internal static Material ResolveRendererMaterial(JToken token, out string error, Func<string, Material> findMaterial = null)
        {
            if (token?.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)token))
            {
                error = "materialPath must be a nonempty string.";
                return null;
            }
            string path = (string)token;
            if (findMaterial == null)
                return ObjectResolver.LoadAssetReference(path, typeof(Material), out error) as Material;
            error = $"Material not found: {path}";
            return findMaterial(path);
        }

        /// <summary>
        /// Sets material for a Renderer.
        /// </summary>
        /// <param name="renderer">The renderer to set material on</param>
        /// <param name="params">JSON parameters containing materialPath</param>
        /// <param name="undoName">Name for the undo operation</param>
        /// <param name="findMaterial">Function to find material by path</param>
        /// <param name="autoAssignDefault">If true, auto-assigns default material when materialPath is not provided</param>
        public static object SetRendererMaterial(
            Renderer renderer,
            JObject @params,
            string undoName,
            Func<string, Material> findMaterial = null,
            bool autoAssignDefault = true
        )
        {
            if (renderer == null)
                return new { success = false, message = "Renderer not found" };

            JToken supplied = @params["materialPath"];
            if (supplied == null)
            {
                if (!autoAssignDefault)
                {
                    return new { success = false, message = "materialPath required" };
                }

                RenderPipelineUtility.VFXComponentType? componentType = null;
                if (renderer is ParticleSystemRenderer)
                {
                    componentType = RenderPipelineUtility.VFXComponentType.ParticleSystem;
                }
                else if (renderer is LineRenderer)
                {
                    componentType = RenderPipelineUtility.VFXComponentType.LineRenderer;
                }
                else if (renderer is TrailRenderer)
                {
                    componentType = RenderPipelineUtility.VFXComponentType.TrailRenderer;
                }

                if (componentType.HasValue)
                {
                    Material defaultMat = RenderPipelineUtility.GetOrCreateDefaultVFXMaterial(componentType.Value);
                    if (defaultMat != null)
                    {
                        if (RequiresSavedMaterial(renderer) && !EditorUtility.IsPersistent(defaultMat))
                            return new { success = false, message = "Assign a saved material asset in Prefab Stage." };
                        Undo.RecordObject(renderer, undoName);
                        renderer.sharedMaterial = defaultMat;
                        PrefabUtility.RecordPrefabInstancePropertyModifications(renderer);
                        EditorUtility.SetDirty(renderer);
                        return new { success = true, message = $"Auto-assigned default material: {defaultMat.name}" };
                    }
                }

                return new { success = false, message = "materialPath required" };
            }

            Material mat = ResolveRendererMaterial(supplied, out string error, findMaterial);
            if (mat == null)
                return new { success = false, message = error };

            Undo.RecordObject(renderer, undoName);
            renderer.sharedMaterial = mat;
            PrefabUtility.RecordPrefabInstancePropertyModifications(renderer);
            EditorUtility.SetDirty(renderer);

            return new { success = true, message = $"Set material to {mat.name}" };
        }

        /// <summary>
        /// Applies Line/Trail specific properties (loop, alignment, textureMode, etc.).
        /// </summary>
        public static void ApplyLineTrailProperties(
            JObject @params,
            List<string> changes,
            Action<bool> setLoop,
            Action<bool> setUseWorldSpace,
            Action<int> setNumCornerVertices,
            Action<int> setNumCapVertices,
            Action<LineAlignment> setAlignment,
            Action<LineTextureMode> setTextureMode,
            Action<bool> setGenerateLightingData
        )
        {
            if (@params["loop"] != null && setLoop != null)
            {
                setLoop(@params["loop"].ReadScalar<bool>());
                changes.Add("loop");
            }
            if (@params["useWorldSpace"] != null && setUseWorldSpace != null)
            {
                setUseWorldSpace(@params["useWorldSpace"].ReadScalar<bool>());
                changes.Add("useWorldSpace");
            }
            if (@params["numCornerVertices"] != null && setNumCornerVertices != null)
            {
                setNumCornerVertices(@params["numCornerVertices"].ReadScalar<int>());
                changes.Add("numCornerVertices");
            }
            if (@params["numCapVertices"] != null && setNumCapVertices != null)
            {
                setNumCapVertices(@params["numCapVertices"].ReadScalar<int>());
                changes.Add("numCapVertices");
            }
            if (@params["alignment"] != null && setAlignment != null)
            {
                setAlignment(DefinedOption<LineAlignment>(@params["alignment"], "alignment"));
                changes.Add("alignment");
            }
            if (@params["textureMode"] != null && setTextureMode != null)
            {
                setTextureMode(DefinedOption<LineTextureMode>(@params["textureMode"], "textureMode"));
                changes.Add("textureMode");
            }
            if (@params["generateLightingData"] != null && setGenerateLightingData != null)
            {
                setGenerateLightingData(@params["generateLightingData"].ReadScalar<bool>());
                changes.Add("generateLightingData");
            }
        }

        /// <summary>
        /// Applies sensible default values to a newly-created ParticleSystem.
        /// Unity's raw defaults (startSize=1, startSpeed=5, startLifetime=5, maxParticles=1000)
        /// produce oversized particle clouds in most scenes. These gentler defaults are a better
        /// starting point that callers can override with particle_set_main or set_property.
        /// </summary>
        public static void SetSensibleParticleDefaults(ParticleSystem ps)
        {
            if (ps == null)
                return;

            var main = ps.main;
            main.startSize = new ParticleSystem.MinMaxCurve(0.1f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(1f);
            main.startLifetime = new ParticleSystem.MinMaxCurve(2f);
            main.maxParticles = 100;
            main.playOnAwake = false;
            main.simulationSpace = ParticleSystemSimulationSpace.World;

            var emission = ps.emission;
            emission.rateOverTime = new ParticleSystem.MinMaxCurve(20f);

            var shape = ps.shape;
            shape.radius = 0.25f;
        }
    }
}

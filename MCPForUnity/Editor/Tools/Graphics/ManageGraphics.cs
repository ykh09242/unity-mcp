using System;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Tools.Graphics
{
    [McpForUnityTool("manage_graphics", AutoRegister = false, Group = "legacy")]
    public static class ManageGraphics
    {
        // These names change meaning beyond snake/camel conversion. Resolve only
        // top-level reader keys, leaving signed commands and user properties intact.
        internal static JObject NormalizeParameterAliases(JObject source)
        {
            string action = source["action"]?.ToString().ToLowerInvariant();
            if (action is not ("bake_start" or "feature_add"))
                return source;
            var (native, snake, camel) = action == "bake_start" ? ("async", "async_bake", "asyncBake") : ("type", "feature_type", "featureType");
            if (source[snake] == null && source[camel] == null)
                return source;
            var result = (JObject)source.DeepClone();
            GameObjects.ManageGameObject.ResolveParameterAlias(result, native, snake);
            GameObjects.ManageGameObject.ResolveParameterAlias(result, native, camel);
            return result;
        }

        // The registry selects this cooperative overload. Direct callers of synchronous
        // graphics actions retain the original one-argument response API.
        public static Task<object> HandleCommand(JObject @params, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.Equals(@params?.Value<string>("action"), "stats_get", StringComparison.OrdinalIgnoreCase))
                return RenderingStatsOps.GetStatsAsync(@params, cancellationToken);
            return Task.FromResult(HandleCommand(@params));
        }

        public static object HandleCommand(JObject @params)
        {
            if (@params == null)
                return new ErrorResponse("Parameters cannot be null.");

            try
            {
                @params = NormalizeParameterAliases(@params);
            }
            catch (ArgumentException error)
            {
                return new ErrorResponse(error.Message);
            }

            var p = new ToolParams(@params);
            string action = p.Get("action")?.ToLowerInvariant();

            if (string.IsNullOrEmpty(action))
                return new ErrorResponse("'action' parameter is required.");

            var conflict = action switch
            {
                "volume_create" => p.RejectConflictingAliases("is_global", "profile_path"),
                "volume_set_properties" => p.RejectConflictingAliases("is_global", "blend_distance"),
                "bake_create_light_probe_group" => p.RejectConflictingAliases("grid_size"),
                "bake_create_reflection_probe" => p.RejectConflictingAliases("box_projection"),
                "feature_configure" => p.RejectConflictingValues("properties", "settings"),
                "skybox_set_material" => p.RejectConflictingAliases("material_path") ?? p.RejectConflictingValues("material", "path", "material_path"),
                "skybox_set_properties" => p.RejectConflictingValues("properties", "parameters"),
                "skybox_set_ambient" => p.RejectConflictingAliases("ambient_mode", "sky_color", "equator_color", "ground_color")
                    ?? p.RejectConflictingValues("ambient_mode", "mode")
                    ?? p.RejectConflictingValues("color", "sky_color"),
                "skybox_set_fog" => p.RejectConflictingAliases("fog_mode", "fog_enabled", "fog_color", "fog_density", "fog_start", "fog_end")
                    ?? p.RejectConflictingValues("fog_mode", "mode")
                    ?? p.RejectConflictingValues("fog_enabled", "enabled")
                    ?? p.RejectConflictingValues("fog_color", "color")
                    ?? p.RejectConflictingValues("fog_density", "density")
                    ?? p.RejectConflictingValues("fog_start", "start")
                    ?? p.RejectConflictingValues("fog_end", "end"),
                "skybox_set_reflection" => p.RejectConflictingAliases("reflection_mode", "cubemap_path")
                    ?? p.RejectConflictingValues("reflection_mode", "mode")
                    ?? p.RejectConflictingValues("path", "cubemap_path"),
                "skybox_set_sun" => p.RejectConflictingValues("target", "name"),
                _ => null,
            };
            if (conflict != null)
                return conflict;

            try
            {
                switch (action)
                {
                    // --- Health check ---
                    case "ping":
                        var pipeName = GraphicsHelpers.GetPipelineName();
                        return new
                        {
                            success = true,
                            message = $"Graphics tool ready. Pipeline: {pipeName}",
                            data = new
                            {
                                pipeline = RenderPipelineUtility.GetActivePipeline().ToString(),
                                pipelineName = pipeName,
                                hasVolumeSystem = GraphicsHelpers.HasVolumeSystem,
                                hasURP = GraphicsHelpers.HasURP,
                                hasHDRP = GraphicsHelpers.HasHDRP,
                                availableEffects = GraphicsHelpers.HasVolumeSystem ? GraphicsHelpers.GetAvailableEffectTypes().Count : 0,
                            },
                        };

                    // --- Volume actions (require Volume system = URP or HDRP) ---
                    case "volume_create":
                    case "volume_add_effect":
                    case "volume_set_effect":
                    case "volume_remove_effect":
                    case "volume_get_info":
                    case "volume_set_properties":
                    case "volume_list_effects":
                    case "volume_create_profile":
                    {
                        if (!GraphicsHelpers.HasVolumeSystem)
                            return new ErrorResponse("Volume system not available. Requires URP or HDRP (com.unity.render-pipelines.core).");

                        return action switch
                        {
                            "volume_create" => VolumeOps.CreateVolume(@params),
                            "volume_add_effect" => VolumeOps.AddEffect(@params),
                            "volume_set_effect" => VolumeOps.SetEffect(@params),
                            "volume_remove_effect" => VolumeOps.RemoveEffect(@params),
                            "volume_get_info" => VolumeOps.GetInfo(@params),
                            "volume_set_properties" => VolumeOps.SetProperties(@params),
                            "volume_list_effects" => VolumeOps.ListEffects(@params),
                            "volume_create_profile" => VolumeOps.CreateProfile(@params),
                            _ => new ErrorResponse($"Unknown volume action: '{action}'"),
                        };
                    }

                    // --- Bake actions (always available, Edit mode only) ---
                    case "bake_start":
                        return LightBakingOps.StartBake(@params);
                    case "bake_cancel":
                        return LightBakingOps.CancelBake(@params);
                    case "bake_status":
                        return LightBakingOps.GetStatus(@params);
                    case "bake_clear":
                        return LightBakingOps.ClearBake(@params);
                    case "bake_reflection_probe":
                        return LightBakingOps.BakeReflectionProbe(@params);
                    case "bake_get_settings":
                        return LightBakingOps.GetSettings(@params);
                    case "bake_set_settings":
                        return LightBakingOps.SetSettings(@params);
                    case "bake_create_light_probe_group":
                        return LightBakingOps.CreateLightProbeGroup(@params);
                    case "bake_create_reflection_probe":
                        return LightBakingOps.CreateReflectionProbe(@params);
                    case "bake_set_probe_positions":
                        return LightBakingOps.SetProbePositions(@params);

                    // --- Stats actions (always available) ---
                    case "stats_get":
                        return RenderingStatsOps.GetStatsAsync(@params, CancellationToken.None);
                    case "stats_list_counters":
                        return RenderingStatsOps.ListCounters(@params);
                    case "stats_set_scene_debug":
                        return RenderingStatsOps.SetSceneDebugMode(@params);
                    case "stats_get_memory":
                        return RenderingStatsOps.GetMemory(@params);

                    // --- Pipeline actions (always available) ---
                    case "pipeline_get_diagnostics":
                        return RenderGraphDiagnostics.GetDiagnostics(@params);
                    case "pipeline_get_info":
                        return RenderPipelineOps.GetInfo(@params);
                    case "pipeline_set_quality":
                        return RenderPipelineOps.SetQuality(@params);
                    case "pipeline_get_settings":
                        return RenderPipelineOps.GetSettings(@params);
                    case "pipeline_set_settings":
                        return RenderPipelineOps.SetSettings(@params);

                    // --- Renderer feature actions (URP only) ---
                    case "feature_list":
                    case "feature_add":
                    case "feature_remove":
                    case "feature_configure":
                    case "feature_toggle":
                    case "feature_reorder":
                    {
                        if (!GraphicsHelpers.HasURP && p.GetRaw("target")?.Type is null or JTokenType.Null)
                            return new ErrorResponse("Renderer features require URP (Universal Render Pipeline).");

                        return action switch
                        {
                            "feature_list" => RendererFeatureOps.ListFeatures(@params),
                            "feature_add" => RendererFeatureOps.AddFeature(@params),
                            "feature_remove" => RendererFeatureOps.RemoveFeature(@params),
                            "feature_configure" => RendererFeatureOps.ConfigureFeature(@params),
                            "feature_toggle" => RendererFeatureOps.ToggleFeature(@params),
                            "feature_reorder" => RendererFeatureOps.ReorderFeatures(@params),
                            _ => new ErrorResponse($"Unknown feature action: '{action}'"),
                        };
                    }

                    // --- Skybox / Environment actions (always available) ---
                    case "skybox_get":
                        return SkyboxOps.GetEnvironment(@params);
                    case "skybox_set_material":
                        return SkyboxOps.SetMaterial(@params);
                    case "skybox_set_properties":
                        return SkyboxOps.SetMaterialProperties(@params);
                    case "skybox_set_ambient":
                        return SkyboxOps.SetAmbient(@params);
                    case "skybox_set_fog":
                        return SkyboxOps.SetFog(@params);
                    case "skybox_set_reflection":
                        return SkyboxOps.SetReflection(@params);
                    case "skybox_set_sun":
                        return SkyboxOps.SetSun(@params);

                    default:
                        return new ErrorResponse(
                            $"Unknown action: '{action}'. Valid actions: ping, "
                                + "volume_create, volume_add_effect, volume_set_effect, volume_remove_effect, "
                                + "volume_get_info, volume_set_properties, volume_list_effects, volume_create_profile, "
                                + "bake_start, bake_cancel, bake_status, bake_clear, bake_reflection_probe, "
                                + "bake_get_settings, bake_set_settings, bake_create_light_probe_group, "
                                + "bake_create_reflection_probe, bake_set_probe_positions, "
                                + "stats_get, stats_list_counters, stats_set_scene_debug, stats_get_memory, "
                                + "pipeline_get_info, pipeline_get_diagnostics, pipeline_set_quality, pipeline_get_settings, pipeline_set_settings, "
                                + "feature_list, feature_add, feature_remove, feature_configure, feature_toggle, feature_reorder, "
                                + "skybox_get, skybox_set_material, skybox_set_properties, skybox_set_ambient, "
                                + "skybox_set_fog, skybox_set_reflection, skybox_set_sun."
                        );
                }
            }
            catch (ArgumentException ex)
                when (ex.InnerException is Newtonsoft.Json.JsonSerializationException && ex.TargetSite?.DeclaringType == typeof(ParamCoercion))
            {
                return new ErrorResponse($"Error in action '{action}': {ex.Message}");
            }
            catch (Exception ex)
            {
                McpLog.Error($"[ManageGraphics] Action '{action}' failed: {ex}");
                return new ErrorResponse($"Error in action '{action}': {ex.Message}");
            }
        }
    }
}

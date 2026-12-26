using MCPForUnity.Editor.Helpers;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Tools.Sprite2D
{
    [McpForUnityTool("manage_sprite", AutoRegister = false, Group = "animation")]
    public static class ManageSprite
    {
        private static readonly string[] ValidActions =
        {
            "resolve_reference",
            "get_info",
            "slice_sheet",
            "setup_clips",
            "setup_controller",
            "full_setup",
            "get_geometry",
            "set_geometry",
        };

        public static object HandleCommand(JObject @params)
        {
            var diagnostics = new SpriteDiagnosticBuilder();

            string action = @params["action"]?.ToString()?.ToLowerInvariant();
            if (string.IsNullOrEmpty(action))
                return diagnostics.Fail("BAD_PARAM", "'action' is required. Valid: " + string.Join(", ", ValidActions));

            try
            {
                if (action is "setup_clips" or "full_setup" or "setup_controller" && @params["clips"] is JArray clips)
                {
                    string[] allowed = action == "setup_controller" ? new[] { "name", "path" } : new[] { "name", "start_frame", "end_frame", "fps", "loop" };
                    for (int index = 0; index < clips.Count; index++)
                        if (clips[index] is JObject definition)
                            ToolParams.CheckKeys(definition, $"clips[{index}]", allowed);
                }
                switch (action)
                {
                    case "resolve_reference":
                        return SpriteReferenceObservation.Read(@params, diagnostics);
                    case "get_geometry":
                        return SpriteGeometry.Handle(@params, false, diagnostics);
                    case "set_geometry":
                        return SpriteGeometry.Handle(@params, true, diagnostics);
                    case "get_info":
                        return SpriteImportSetup.GetInfo(@params, diagnostics);

                    case "slice_sheet":
                        if (new ToolParams(@params).RefuseIgnored(action, "expected_revision") != null)
                            return diagnostics.Fail("BAD_PARAM", "slice_sheet does not support expected_revision.");
                        return SpriteImportSetup.SliceSheet(@params, diagnostics);

                    case "setup_clips":
                        return SpriteClipBuilder.SetupClips(@params, diagnostics);

                    case "setup_controller":
                        return SpriteControllerBuilder.Build(@params, diagnostics);

                    case "full_setup":
                        return SpriteFullSetup.Run(@params, diagnostics);

                    default:
                        return diagnostics.Fail("BAD_PARAM", $"Unknown action '{action}'. Valid: " + string.Join(", ", ValidActions));
                }
            }
            catch (System.ArgumentException e)
            {
                return diagnostics.Fail("BAD_PARAM", e.Message);
            }
            catch (System.Exception e)
            {
                McpLog.Error($"[ManageSprite] Action '{action}' failed: {e}");
                return diagnostics.Fail("INTERNAL", $"Internal error processing action '{action}': {e.Message}");
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Tools.Cameras
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    [McpForUnityTool("manage_camera", AutoRegister = false, Group = "legacy")]
    public static class ManageCamera
    {
        public static object HandleCommand(JObject parameters) => HandleCommandCore(parameters, CancellationToken.None);

        public static Task<object> HandleCommand(JObject parameters, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            object result = HandleCommandCore(parameters, cancellationToken);
            return result as Task<object> ?? Task.FromResult(result);
        }

        private static readonly (string alias, string key)[] CaptureAliases =
        {
            ("screenshot_file_name", "fileName"),
            ("screenshotFileName", "fileName"),
            ("filename", "fileName"),
            ("file_name", "fileName"),
            ("screenshot_super_size", "superSize"),
            ("screenshotSuperSize", "superSize"),
            ("supersize", "superSize"),
            ("super_size", "superSize"),
        };

        private static readonly HashSet<string> CaptureFields = new HashSet<string>(
            CaptureAliases
                .SelectMany(pair => new[] { StringCaseUtility.ToCamelCase(pair.alias), pair.key })
                .Concat(
                    new[]
                    {
                        "camera",
                        "includeImage",
                        "maxResolution",
                        "captureSource",
                        "batch",
                        "viewTarget",
                        "viewPosition",
                        "viewRotation",
                        "orbitAngles",
                        "orbitElevations",
                        "orbitDistance",
                        "orbitFov",
                        "outputFolder",
                        "timeoutSeconds",
                    }
                ),
            StringComparer.Ordinal
        );

        internal static bool IsCaptureAction(string action) =>
            string.Equals(action, "screenshot", StringComparison.OrdinalIgnoreCase)
            || string.Equals(action, "screenshot_multiview", StringComparison.OrdinalIgnoreCase);

        internal static bool IsCaptureField(string name) => CaptureFields.Contains(StringCaseUtility.ToCamelCase(name));

        private static object HandleCommandCore(JObject @params, CancellationToken cancellationToken)
        {
            if (@params == null)
                return new ErrorResponse("Parameters cannot be null.");

            var p = new ToolParams(@params);
            string action = p.Get("action")?.ToLowerInvariant();
            if (string.IsNullOrEmpty(action))
                return new ErrorResponse("'action' parameter is required.");

            try
            {
                if (!IsCaptureAction(action))
                {
                    string[] supplied = @params.Properties().Select(property => property.Name).Where(IsCaptureField).ToArray();
                    if (p.RefuseIgnored(action, supplied) is ErrorResponse ignoredCapture)
                        return ignoredCapture;
                }
                // Tier 1: Always-available actions (basic Camera fallback)
                switch (action)
                {
                    case "ping":
                        return new
                        {
                            success = true,
                            message = CameraHelpers.HasCinemachine
                                ? "Cinemachine is available."
                                : "Cinemachine not installed. Basic Camera operations available.",
                            data = new { cinemachine = CameraHelpers.HasCinemachine, version = CameraHelpers.GetCinemachineVersion() },
                        };

                    case "create_camera":
                        return CameraHelpers.HasCinemachine ? CameraCreate.CreateCinemachineCamera(@params) : CameraCreate.CreateBasicCamera(@params);

                    case "set_target":
                        return CameraHelpers.FindCinemachineCamera(@params) != null
                            ? CameraConfigure.SetCinemachineTarget(@params)
                            : CameraConfigure.SetBasicCameraTarget(@params);

                    case "set_lens":
                        return CameraHelpers.FindCinemachineCamera(@params) != null
                            ? CameraConfigure.SetCinemachineLens(@params)
                            : CameraConfigure.SetBasicCameraLens(@params);

                    case "set_priority":
                        return CameraHelpers.FindCinemachineCamera(@params) != null
                            ? CameraConfigure.SetCinemachinePriority(@params)
                            : CameraConfigure.SetBasicCameraPriority(@params);

                    case "list_cameras":
                        return CameraControl.ListCameras(@params);

                    case "screenshot":
                    case "screenshot_multiview":
                    {
                        // Preserve the caller's spelling in refusals above. Only capture dispatch needs normalized aliases.
                        JObject normalized = null;
                        foreach (var (alias, key) in CaptureAliases)
                        {
                            if (!@params.TryGetValue(alias, out _))
                                continue;
                            normalized ??= (JObject)@params.DeepClone();
                            try
                            {
                                GameObjects.ManageGameObject.ResolveParameterAlias(normalized, key, alias);
                            }
                            catch (ArgumentException conflict)
                            {
                                return new ErrorResponse(conflict.Message);
                            }
                        }
                        @params = normalized ?? @params;
                        var inputs = new ToolParams(@params);
                        var ignored = inputs.RefuseIgnored(action, "target", "searchMethod", "properties")
                            ?? ManageScene.RefuseIgnoredCaptureInputs(inputs, action);
                        if (ignored != null)
                            return ignored;

                        // Delegate to ManageScene's screenshot infrastructure
                        var shotParams = new JObject(@params);
                        shotParams["action"] = "screenshot";
                        if (action == "screenshot_multiview")
                        {
                            shotParams["batch"] = "surround";
                            shotParams["includeImage"] = true;
                        }
                        return cancellationToken.CanBeCanceled
                            ? ManageScene.HandleCommand(shotParams, cancellationToken)
                            : ManageScene.HandleCommand(shotParams);
                    }
                }

                // Tier 2: Cinemachine-only actions
                if (!CameraHelpers.HasCinemachine)
                {
                    return new ErrorResponse(
                        $"Action '{action}' requires the Cinemachine package (com.unity.cinemachine). " + CameraHelpers.GetFallbackSuggestion(action)
                    );
                }

                switch (action)
                {
                    case "ensure_brain":
                        return CameraCreate.EnsureBrain(@params);

                    case "get_brain_status":
                        return CameraControl.GetBrainStatus(@params);

                    case "set_body":
                        return CameraConfigure.SetBody(@params);

                    case "set_aim":
                        return CameraConfigure.SetAim(@params);

                    case "set_noise":
                        return CameraConfigure.SetNoise(@params);

                    case "add_extension":
                        return CameraConfigure.AddExtension(@params);

                    case "remove_extension":
                        return CameraConfigure.RemoveExtension(@params);

                    case "set_blend":
                        return CameraControl.SetBlend(@params);

                    case "force_camera":
                        return CameraControl.ForceCamera(@params);

                    case "release_override":
                        return CameraControl.ReleaseOverride(@params);

                    default:
                        return new ErrorResponse(
                            $"Unknown action: '{action}'. Valid actions: ping, create_camera, set_target, "
                                + "set_lens, set_priority, list_cameras, screenshot, screenshot_multiview, "
                                + "ensure_brain, get_brain_status, "
                                + "set_body, set_aim, set_noise, add_extension, remove_extension, "
                                + "set_blend, force_camera, release_override."
                        );
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (CameraHelpers.TargetException ex)
            {
                return new ErrorResponse(ex.Message);
            }
            catch (ArgumentException ex)
            {
                return new ErrorResponse(ex.Message);
            }
            catch (Exception ex)
            {
                McpLog.Error($"[ManageCamera] Action '{action}' failed: {ex}");
                return new ErrorResponse($"Error in action '{action}': {ex.Message}");
            }
        }
    }
}

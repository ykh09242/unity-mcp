using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers; // For Response class
using MCPForUnity.Editor.Services.Transport;
using MCPForUnity.Runtime.Helpers; // For ScreenshotUtility
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MCPForUnity.Editor.Tools
{
    /// <summary>
    /// Handles scene management operations like loading, saving, creating, and querying hierarchy.
    /// </summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    [McpForUnityTool("manage_scene", AutoRegister = false, Group = "legacy")]
    public static class ManageScene
    {
        // Framing a shared viewport is a mutation; queued captures must not overwrite one another's view target.
        private static readonly SemaphoreSlim SceneCaptureGate = new(1, 1);
        private static Func<Scene, string, bool> SaveCreatedScene = (scene, path) => EditorSceneManager.SaveScene(scene, path);

        // One native action catalogue is shared by preview and actual dispatch.
        private enum ActionKind
        {
            Unknown,
            Create,
            Load,
            Save,
            GetHierarchy,
            GetActive,
            GetBuildSettings,
            Screenshot,
            SceneViewFrame,
            CloseScene,
            SetActiveScene,
            GetLoadedScenes,
            MoveToScene,
            ModifyBuildSettings,
            Validate,
            ValidateReferences,
        }

        private static string NormalizeAction(JToken token) => (token?.ToString() ?? string.Empty).Trim().ToLowerInvariant();

        private static ActionKind ResolveAction(string action) =>
            action switch
            {
                "create" => ActionKind.Create,
                "load" => ActionKind.Load,
                "save" => ActionKind.Save,
                "get_hierarchy" => ActionKind.GetHierarchy,
                "get_active" => ActionKind.GetActive,
                "get_build_settings" => ActionKind.GetBuildSettings,
                "screenshot" => ActionKind.Screenshot,
                "scene_view_frame" => ActionKind.SceneViewFrame,
                "close_scene" => ActionKind.CloseScene,
                "set_active_scene" => ActionKind.SetActiveScene,
                "get_loaded_scenes" => ActionKind.GetLoadedScenes,
                "move_to_scene" => ActionKind.MoveToScene,
                "modify_build_settings" => ActionKind.ModifyBuildSettings,
                "validate" => ActionKind.Validate,
                "validate_references" => ActionKind.ValidateReferences,
                _ => ActionKind.Unknown,
            };

        internal static BatchActionValidation ValidateBatchAction(JObject parameters)
        {
            string action = NormalizeAction(parameters?["action"]);
            if (string.IsNullOrEmpty(action))
                return BatchActionValidation.Rejected("missing_action");
            ActionKind resolved = ResolveAction(action);
            if (resolved == ActionKind.Unknown)
                return BatchActionValidation.Rejected("unsupported_action");
            if (resolved == ActionKind.ModifyBuildSettings)
                return BatchActionValidation.Rejected("action_moved");
            return BatchActionValidation.Valid;
        }

        private sealed class SceneCommand
        {
            public string action { get; set; } = string.Empty;
            public string name { get; set; } = string.Empty;
            public string path { get; set; } = string.Empty;
            public int? buildIndex { get; set; }
            public bool? allowOverwrite { get; set; }
            public string fileName { get; set; } = string.Empty;
            public int? superSize { get; set; }

            // screenshot: camera selection, inline image, batch, view positioning
            public string camera { get; set; }
            public string captureSource { get; set; } // "game_view" (default) or "scene_view"
            public JToken frameWaitTimeout { get; set; }
            public bool? includeImage { get; set; }
            public int? maxResolution { get; set; }
            public string outputFolder { get; set; } // optional override; null falls back to user pref / Assets/Screenshots
            public string batch { get; set; } // "surround" or "orbit" for multi-angle batch capture
            public JToken viewTarget { get; set; } // GO reference or [x,y,z] to focus on before capture
            public Vector3? viewPosition { get; set; } // camera position for view-based capture
            public Vector3? viewRotation { get; set; } // euler rotation for view-based capture

            // orbit batch params
            public int? orbitAngles { get; set; } // number of azimuth samples (default 8)
            public float[] orbitElevations { get; set; } // elevation angles in degrees (default [0, 30, -15])
            public float? orbitDistance { get; set; } // camera distance from target (default auto from bounds)
            public float? orbitFov { get; set; } // camera FOV in degrees (default 60)

            // scene_view_frame
            public JToken sceneViewTarget { get; set; }

            // get_hierarchy paging + safety (summary-first)
            public JToken parent { get; set; }
            public int? pageSize { get; set; }
            public int? cursor { get; set; }
            public int? maxNodes { get; set; }
            public int? maxDepth { get; set; }
            public int? maxChildrenPerNode { get; set; }
            public bool? includeTransform { get; set; }

            // Multi-scene editing
            public JToken target { get; set; } // GO reference for move_to_scene
            public bool? removeScene { get; set; } // for close_scene
            public bool? additive { get; set; } // for load additive mode
            public string template { get; set; } // for create with template
            public bool? autoRepair { get; set; } // for validate with auto-repair
        }

        private static float[] ParseFloatArray(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null)
                return null;
            if (token.Type == JTokenType.Array)
            {
                var arr = (JArray)token;
                if (arr.Count < 1 || arr.Count > ScreenshotUtility.MaxOrbitElevations)
                    throw new ArgumentException($"Orbit elevations must contain between 1 and {ScreenshotUtility.MaxOrbitElevations} values.");
                var result = new float[arr.Count];
                for (int i = 0; i < arr.Count; i++)
                {
                    try
                    {
                        result[i] = arr[i].ReadScalar<float>();
                        if (float.IsNaN(result[i]) || float.IsInfinity(result[i]))
                            throw new ArgumentException("Orbit elevations must be finite.");
                    }
                    catch (Exception ex)
                    {
                        throw new Newtonsoft.Json.JsonException($"Failed to parse float at index {i}: '{arr[i]}'", ex);
                    }
                }
                return result;
            }
            // Single value → array of one
            var single = ParamCoercion.CoerceFloatNullable(token);
            return single.HasValue ? new[] { single.Value } : null;
        }

        private static SceneCommand ToSceneCommand(JObject p)
        {
            if (p == null)
                return new SceneCommand();
            var toolParams = new ToolParams(p);
            if (
                p.TryGetValue("timeout_seconds", out JToken timeout)
                && p.TryGetValue("timeoutSeconds", out JToken camelTimeout)
                && !JToken.DeepEquals(timeout, camelTimeout)
            )
                throw new ArgumentException("Conflicting timeout_seconds and timeoutSeconds.");
            return new SceneCommand
            {
                action = NormalizeAction(p["action"]),
                name = p["name"]?.ToString() ?? string.Empty,
                path = p["path"]?.ToString() ?? string.Empty,
                buildIndex = ParamCoercion.CoerceIntNullable(p["buildIndex"] ?? p["build_index"]),
                allowOverwrite = ParamCoercion.CoerceBoolNullable(p["allowOverwrite"] ?? p["allow_overwrite"]),
                fileName = (p["fileName"] ?? p["filename"])?.ToString() ?? string.Empty,
                superSize = ParamCoercion.CoerceIntNullable(p["superSize"] ?? p["super_size"] ?? p["supersize"]),

                // screenshot: camera selection, inline image, batch, view positioning
                camera = (p["camera"])?.ToString(),
                captureSource = toolParams.Get("capture_source"),
                frameWaitTimeout = toolParams.GetRaw("timeout_seconds"),
                includeImage = ParamCoercion.CoerceBoolNullable(p["includeImage"] ?? p["include_image"]),
                maxResolution = ParamCoercion.CoerceIntNullable(p["maxResolution"] ?? p["max_resolution"]),
                outputFolder = (p["outputFolder"] ?? p["output_folder"])?.ToString(),
                batch = (p["batch"])?.ToString(),
                viewTarget = p["viewTarget"] ?? p["view_target"],
                viewPosition = VectorParsing.ParseVector3(p["viewPosition"] ?? p["view_position"]),
                viewRotation = VectorParsing.ParseVector3(p["viewRotation"] ?? p["view_rotation"]),

                // orbit batch params
                orbitAngles = ParamCoercion.CoerceIntNullable(p["orbitAngles"] ?? p["orbit_angles"]),
                orbitElevations = ParseFloatArray(p["orbitElevations"] ?? p["orbit_elevations"]),
                orbitDistance = ParamCoercion.CoerceFloatNullable(p["orbitDistance"] ?? p["orbit_distance"]),
                orbitFov = ParamCoercion.CoerceFloatNullable(p["orbitFov"] ?? p["orbit_fov"]),

                // scene_view_frame
                sceneViewTarget = toolParams.GetRaw("scene_view_target"),

                // get_hierarchy paging + safety
                parent = p["parent"],
                pageSize = ParamCoercion.CoerceIntNullable(p["pageSize"] ?? p["page_size"]),
                cursor = ParamCoercion.CoerceIntNullable(p["cursor"]),
                maxNodes = ParamCoercion.CoerceIntNullable(p["maxNodes"] ?? p["max_nodes"]),
                maxDepth = ParamCoercion.CoerceIntNullable(p["maxDepth"] ?? p["max_depth"]),
                maxChildrenPerNode = ParamCoercion.CoerceIntNullable(p["maxChildrenPerNode"] ?? p["max_children_per_node"]),
                includeTransform = ParamCoercion.CoerceBoolNullable(p["includeTransform"] ?? p["include_transform"]),

                // Multi-scene editing
                target = p["target"],
                removeScene = ParamCoercion.CoerceBoolNullable(p["removeScene"] ?? p["remove_scene"]),
                additive = ParamCoercion.CoerceBoolNullable(p["additive"]),
                template = (p["template"])?.ToString()?.ToLowerInvariant(),
                autoRepair = ParamCoercion.CoerceBoolNullable(p["autoRepair"] ?? p["auto_repair"]),
            };
        }

        /// <summary>
        /// Main handler for scene management actions.
        /// </summary>
        public static object HandleCommand(JObject @params) => HandleCommandCore(@params, CancellationToken.None);

        public static Task<object> HandleCommand(JObject parameters, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            object result = HandleCommandCore(parameters, cancellationToken);
            return result as Task<object> ?? Task.FromResult(result);
        }

        internal static ErrorResponse RefuseIgnoredCaptureInputs(ToolParams inputs, string action)
        {
            string batch = inputs.Get("batch");
            if (
                !string.Equals(inputs.Get("captureSource")?.Trim(), "scene_view", StringComparison.OrdinalIgnoreCase)
                && inputs.RefuseIgnored(action, "timeoutSeconds") is ErrorResponse ignoredTimeout
            )
                return ignoredTimeout;
            if (action == "screenshot_multiview" || string.Equals(batch, "surround", StringComparison.OrdinalIgnoreCase))
            {
                var legacy = inputs.RefuseIgnored(action, "filename", "supersize");
                if (legacy != null)
                    return legacy;
                var ignored = inputs.RefuseIgnored(
                    action,
                    "camera",
                    "fileName",
                    "superSize",
                    "viewPosition",
                    "viewRotation",
                    "orbitAngles",
                    "orbitElevations",
                    "orbitDistance",
                    "orbitFov"
                );
                if (ignored != null)
                    return ignored;
                if (batch != null && !string.Equals(batch, "surround", StringComparison.OrdinalIgnoreCase))
                    return new ErrorResponse($"{action} does not apply batch.", new { ignored = new[] { "batch" } });
                var include = inputs.GetRaw("includeImage");
                if (include != null && include.Type != JTokenType.Null && ParamCoercion.CoerceBoolNullable(include) == false)
                    return new ErrorResponse($"{action} does not apply includeImage.", new { ignored = new[] { "includeImage" } });
                if (string.Equals(inputs.Get("captureSource")?.Trim(), "scene_view", StringComparison.OrdinalIgnoreCase))
                    return new ErrorResponse($"{action} does not apply captureSource.", new { ignored = new[] { "captureSource" } });
            }
            else
            {
                bool orbit = string.Equals(batch, "orbit", StringComparison.OrdinalIgnoreCase);
                bool positioned =
                    !string.Equals(inputs.Get("captureSource")?.Trim(), "scene_view", StringComparison.OrdinalIgnoreCase)
                    && (
                        inputs.GetRaw("viewTarget") is JToken aim && aim.Type != JTokenType.Null
                        || inputs.GetRaw("viewPosition") is JToken pos && pos.Type != JTokenType.Null
                    );
                var unused = orbit
                    ? inputs.RefuseIgnored(action, "camera", "fileName", "filename", "superSize", "supersize", "viewPosition", "viewRotation")
                    : inputs.RefuseIgnored(action, "orbitAngles", "orbitElevations", "orbitDistance", "orbitFov");
                if (unused != null)
                    return unused;
                if (positioned && !orbit && inputs.RefuseIgnored(action, "camera", "superSize", "supersize") is ErrorResponse ignoredPosition)
                    return ignoredPosition;
                if (!orbit && !positioned && inputs.RefuseIgnored(action, "viewRotation") is ErrorResponse ignoredRotation)
                    return ignoredRotation;
                if (
                    (orbit || positioned)
                    && inputs.GetRaw("includeImage") is JToken include
                    && include.Type != JTokenType.Null
                    && ParamCoercion.CoerceBoolNullable(include) == false
                )
                    return new ErrorResponse($"{action} does not apply includeImage.", new { ignored = new[] { "includeImage" } });
            }
            return null;
        }

        private static object HandleCommandCore(JObject @params, CancellationToken cancellationToken)
        {
            if (
                @params?["verify"] != null
                && (@params["verify"].Type != JTokenType.Boolean || !new[] { "load", "save" }.Contains(NormalizeAction(@params["action"])))
            )
                return new ErrorResponse("verify must be a boolean for load/save only.");
            try
            {
                McpLog.Info("[ManageScene] HandleCommand: start", always: false);
            }
            catch { }
            if (NormalizeAction(@params?["action"]) == "validate_references")
                return SerializedReferenceDiagnostics.Handle(@params);
            if (
                NormalizeAction(@params?["action"]) != "validate"
                && new[] { "maxMilliseconds", "max_milliseconds", "continuation", "max_objects" }.Any(option => @params?[option] != null)
            )
                return new ErrorResponse("invalid_scene_validation", new { reason = "Scene validation options require validate." });
            if (
                new[] { "referenceScope", "maxObjects", "maxWork", "pageNumber", "referenceRevision", "referenceSnapshot", "referenceCursor" }.Any(option =>
                    @params?[option] != null && !(option == "maxObjects" && NormalizeAction(@params?["action"]) == "validate")
                )
            )
                return new ErrorResponse("invalid_reference_diagnostics", new { reason = "Reference options require validate_references." });
            if (
                NormalizeAction(@params?["action"]) == "get_hierarchy"
                && new ToolParams(@params).RefuseIgnored("get_hierarchy", "name", "path", "sceneName", "scenePath") is ErrorResponse ignored
            )
                return ignored;
            SceneCommand cmd;
            try
            {
                if (
                    NormalizeAction(@params?["action"]) == "screenshot"
                    && RefuseIgnoredCaptureInputs(new ToolParams(@params), "screenshot") is ErrorResponse ignoredCapture
                )
                    return ignoredCapture;
                cmd = ToSceneCommand(@params);
            }
            catch (Exception ex)
            {
                return new ErrorResponse($"Invalid scene command: {ex.Message}");
            }
            string action = cmd.action;
            string name = string.IsNullOrEmpty(cmd.name) ? null : cmd.name;
            string path = string.IsNullOrEmpty(cmd.path) ? null : cmd.path; // Relative to Assets/
            int? buildIndex = cmd.buildIndex;
            Scene selectedScene = default;
            // bool loadAdditive = @params["loadAdditive"]?.ToObject<bool>() ?? false; // Example for future extension

            if (action == "save" || action == "close_scene" || action == "set_active_scene" || action == "move_to_scene")
            {
                if (
                    action == "save"
                    && @params["path"] is JToken destination
                    && destination.Type != JTokenType.Null
                    && (destination.Type != JTokenType.String || string.IsNullOrWhiteSpace(path))
                )
                    return new ErrorResponse("A supplied save path must be a nonempty string.");
                try
                {
                    selectedScene = SceneValidation.ResolveScene(
                        @params,
                        action == "save" ? SceneValidation.SelectionPurpose.Save : SceneValidation.SelectionPurpose.Lifecycle
                    );
                }
                catch (ArgumentException e)
                {
                    return new ErrorResponse($"Invalid scene selector: {e.Message}");
                }
            }

            if (action == "create" || action == "save" || action == "load")
            {
                try
                {
                    if (path != null)
                        path = GetContainedScenePath(path, action != "load");
                    if (
                        name != null
                        && (name.IndexOfAny(new[] { '/', '\\', '\0', ':', '*', '?', '"', '<', '>', '|', '\r', '\n' }) >= 0 || name == "." || name == "..")
                    )
                        throw new ArgumentException("Scene name must be a single file name.");
                }
                catch (Exception e)
                {
                    return new ErrorResponse($"Invalid scene path: {e.Message}");
                }
            }

            // Paths are relative to a project root folder — "Assets" by default, or "Packages"
            // when the caller addresses a scene shipped inside a package (see issue #1197).
            string rootFolder = "Assets";
            string relativeDir = path ?? string.Empty;
            if (!string.IsNullOrEmpty(relativeDir))
            {
                relativeDir = AssetPathUtility.NormalizeSeparators(relativeDir).TrimEnd('/');
                if (relativeDir.Equals("Assets", StringComparison.OrdinalIgnoreCase))
                    relativeDir = string.Empty;
                if (relativeDir.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                {
                    relativeDir = relativeDir.Substring("Assets/".Length).TrimStart('/');
                }
                else if (relativeDir.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase))
                {
                    rootFolder = "Packages";
                    relativeDir = relativeDir.Substring("Packages/".Length).TrimStart('/');
                }
                // If path ends with .unity, it's a full scene path — extract just the directory
                if (relativeDir.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                {
                    string dirPart = Path.GetDirectoryName(relativeDir);
                    relativeDir = string.IsNullOrEmpty(dirPart) ? string.Empty : AssetPathUtility.NormalizeSeparators(dirPart);
                }
            }

            // Apply default *after* sanitizing, using the original path variable for the check
            if (string.IsNullOrEmpty(path) && action == "create") // Check original path for emptiness
            {
                relativeDir = "Scenes"; // Default relative directory
            }

            if (string.IsNullOrEmpty(action))
            {
                return new ErrorResponse("Action parameter is required.");
            }

            string sceneFileName = string.IsNullOrEmpty(name) ? null : $"{name}.unity";
            if (action == "save" && path != null)
            {
                if (name == null && cmd.path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                    sceneFileName = Path.GetFileName(path);
                if (string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(sceneFileName)))
                    return new ErrorResponse("A save destination requires a .unity filename or a folder path with a scene name.");
            }
            // Construct full system path correctly: ProjectRoot/<rootFolder>/relativeDir/sceneFileName
            string fullPathDir =
                rootFolder == "Assets"
                    ? Path.Combine(Application.dataPath, relativeDir) // Application.dataPath ends in Assets
                    : Path.Combine(GetProjectRoot(), rootFolder, relativeDir);
            string fullPath = string.IsNullOrEmpty(sceneFileName) ? null : Path.Combine(fullPathDir, sceneFileName);
            // Ensure relativePath is project-rooted ("Assets/..." or "Packages/...") with forward slashes
            string relativePath = string.IsNullOrEmpty(sceneFileName)
                ? null
                : AssetPathUtility.NormalizeSeparators(Path.Combine(rootFolder, relativeDir, sceneFileName));

            if ((action == "create" || action == "save" || action == "load") && relativePath != null)
            {
                try
                {
                    relativePath = GetContainedScenePath(relativePath, action != "load");
                    if (rootFolder == "Assets")
                    {
                        fullPath = AssetPathUtility.GetFullAssetPath(relativePath);
                        fullPathDir = Path.GetDirectoryName(fullPath);
                    }
                }
                catch (Exception e)
                {
                    return new ErrorResponse($"Invalid scene path: {e.Message}");
                }
            }

            // Route action
            try
            {
                McpLog.Info(
                    $"[ManageScene] Route action='{action}' name='{name}' path='{path}' buildIndex={(buildIndex.HasValue ? buildIndex.Value.ToString() : "null")}",
                    always: false
                );
            }
            catch { }
            switch (ResolveAction(action))
            {
                case ActionKind.Create:
                    if (cmd.additive.HasValue)
                        return new ErrorResponse("additive requires load.");
                    if (string.IsNullOrEmpty(name))
                        return new ErrorResponse("'name' parameter is required for 'create' action. 'path' is optional (defaults to 'Assets/Scenes/').");
                    if (
                        !string.IsNullOrEmpty(cmd.template)
                        && cmd.template != "empty"
                        && cmd.template != "default"
                        && cmd.template != "3d_basic"
                        && cmd.template != "2d_basic"
                    )
                        return new ErrorResponse($"Unknown template: '{cmd.template}'. Valid: empty, default, 3d_basic, 2d_basic.");
                    if (Directory.Exists(fullPath))
                        return new ErrorResponse($"Cannot create scene at '{relativePath}': a directory occupies the destination.");
                    if (File.Exists(fullPath))
                        return new ErrorResponse(
                            string.IsNullOrEmpty(cmd.template)
                                ? $"Scene already exists at '{relativePath}'."
                                : $"Scene already exists at '{relativePath}'. Delete it first or use a different name."
                        );
                    var createDirtyError = RequireSavedScenesBeforeReplacement();
                    if (createDirtyError != null)
                        return createDirtyError;
                    if (!string.IsNullOrEmpty(cmd.template))
                        return CreateSceneFromTemplate(fullPath, relativePath, cmd.template);
                    return CreateScene(fullPath, relativePath);
                case ActionKind.Load:
                    if (buildIndex.HasValue && (!string.IsNullOrEmpty(name) || !string.IsNullOrEmpty(path)))
                        return new ErrorResponse("Specify either buildIndex or a scene name/path, not both.");
                    // Loading can be done by path/name or build index
                    // When path ends with .unity and no name is given, use path directly as the scene path
                    string loadPath = relativePath;
                    if (string.IsNullOrEmpty(loadPath) && !string.IsNullOrEmpty(path))
                        loadPath = AssetPathUtility.NormalizeSeparators(IsProjectRooted(path) ? path : "Assets/" + path);
                    if (!string.IsNullOrEmpty(loadPath))
                    {
                        if (cmd.additive == true)
                            return LoadSceneAdditive(loadPath, @params);
                        return LoadScene(loadPath, @params);
                    }
                    else if (buildIndex.HasValue)
                        return LoadScene(buildIndex.Value, cmd.additive == true, @params);
                    else
                        return new ErrorResponse("Either 'name'/'path' or 'buildIndex' must be provided for 'load' action.");
                case ActionKind.Save:
                    return SaveScene(selectedScene, fullPath, relativePath, cmd.allowOverwrite ?? false, @params);
                case ActionKind.GetHierarchy:
                    try
                    {
                        McpLog.Info("[ManageScene] get_hierarchy: entering", always: false);
                    }
                    catch { }
                    var gh = GetSceneHierarchyPaged(cmd);
                    try
                    {
                        McpLog.Info("[ManageScene] get_hierarchy: exiting", always: false);
                    }
                    catch { }
                    return gh;
                case ActionKind.GetActive:
                    try
                    {
                        McpLog.Info("[ManageScene] get_active: entering", always: false);
                    }
                    catch { }
                    var ga = GetActiveSceneInfo();
                    try
                    {
                        McpLog.Info("[ManageScene] get_active: exiting", always: false);
                    }
                    catch { }
                    return ga;
                case ActionKind.GetBuildSettings:
                    return GetBuildSettingsScenes();
                case ActionKind.Screenshot:
                    return CaptureScreenshot(cmd, cancellationToken);
                case ActionKind.SceneViewFrame:
                    return FrameSceneView(cmd);

                // Multi-scene editing
                case ActionKind.CloseScene:
                    return CloseScene(cmd, selectedScene);
                case ActionKind.SetActiveScene:
                    return SetActiveScene(selectedScene);
                case ActionKind.GetLoadedScenes:
                    return GetLoadedScenes();
                case ActionKind.MoveToScene:
                    return MoveToScene(cmd, selectedScene);
                case ActionKind.ModifyBuildSettings:
                    return new ErrorResponse(
                        "Build settings management has moved to manage_build (action='scenes'). "
                            + "Use manage_build to add, remove, or configure scenes in build settings."
                    );

                // Scene validation
                case ActionKind.Validate:
                    return SceneValidation.Handle(@params, cancellationToken);

                default:
                    return new ErrorResponse(
                        $"Unknown action: '{action}'. Valid actions: create, load, save, get_hierarchy, get_active, get_build_settings, screenshot, scene_view_frame, close_scene, set_active_scene, get_loaded_scenes, move_to_scene, validate. For build settings, use manage_build."
                    );
            }
        }

        /// <summary>
        /// Captures a screenshot to Assets/Screenshots and returns a response payload.
        /// Public so the tools UI can reuse the same logic without duplicating parameters.
        /// Available in both Edit Mode and Play Mode.
        /// </summary>
        public static object ExecuteScreenshot(string fileName = null, int? superSize = null)
        {
            var cmd = new SceneCommand { fileName = fileName ?? string.Empty, superSize = superSize };
            return CaptureScreenshot(cmd);
        }

        /// <summary>
        /// Captures a 6-angle contact-sheet around the scene bounds centre.
        /// Public so the tools UI can reuse the same logic.
        /// </summary>
        /// <summary>
        /// Captures the active Scene View viewport to a PNG asset.
        /// Public so the tools UI can reuse the same logic.
        /// </summary>
        public static object ExecuteSceneViewScreenshot(string fileName = null)
        {
            var cmd = new SceneCommand { fileName = fileName ?? string.Empty };
            return CaptureSceneViewScreenshot(cmd, cmd.fileName, 1, false, 0);
        }

        public static Task<object> ExecuteSceneViewScreenshotAsync(string fileName = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cmd = new SceneCommand { fileName = fileName ?? string.Empty };
            object result = CaptureSceneViewScreenshot(cmd, cmd.fileName, 1, false, 0, cancellationToken);
            return result as Task<object> ?? Task.FromResult(result);
        }

        public static object ExecuteMultiviewScreenshot(int maxResolution = 480, CancellationToken cancellationToken = default)
        {
            var cmd = new SceneCommand { maxResolution = maxResolution };
            return CaptureSurroundBatch(cmd, cancellationToken);
        }

        private static object CreateScene(string fullPath, string relativePath)
        {
            if (File.Exists(fullPath))
            {
                return new ErrorResponse($"Scene already exists at '{relativePath}'.");
            }

            try
            {
                using var folders = new AssetFolderScope();
                folders.EnsureParentDirectory(relativePath);
                var result = CreateAndReplaceScene(NewSceneSetup.EmptyScene, relativePath, null);
                if (result is ErrorResponse)
                    return result;
                folders.Complete();
                return result;
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Error creating scene '{relativePath}': {e.Message}");
            }
        }

        private static object CreateAndReplaceScene(NewSceneSetup setup, string relativePath, string template)
        {
            Scene previousActive = SceneManager.GetActiveScene();
            var previousScenes = Enumerable.Range(0, SceneManager.sceneCount).Select(SceneManager.GetSceneAt).ToArray();
            Scene scene = default;
            bool saved = false;
            try
            {
                scene = EditorSceneManager.NewScene(setup, NewSceneMode.Additive);
                if (!EnsureActiveScene(scene))
                    throw new InvalidOperationException("Could not activate the new scene.");
                if (template == "3d_basic")
                {
                    var plane = GameObject.CreatePrimitive(PrimitiveType.Plane);
                    plane.name = "Ground";
                    plane.transform.position = Vector3.zero;
                }
                else if (template == "2d_basic")
                {
                    var camera = scene.GetRootGameObjects().Select(root => root.GetComponentInChildren<Camera>()).FirstOrDefault(item => item != null);
                    if (camera != null)
                        camera.orthographic = true;
                }

                if (!string.IsNullOrEmpty(relativePath))
                {
                    AssetPathUtility.GetFullAssetPath(relativePath);
                    if (!SaveCreatedScene(scene, relativePath))
                        throw new InvalidOperationException($"Failed to save new scene to '{relativePath}'.");
                }
                saved = true;
                var preservedScenes = new List<object>();
                foreach (var previous in previousScenes)
                {
                    if (!previous.IsValid() || !previous.isLoaded)
                        continue;
                    // Creation, save, and earlier close callbacks can edit another loaded scene.
                    // Check at each close boundary instead of trusting the admission-time snapshot.
                    string reason = null;
                    if (previous.isDirty)
                        reason = "unsaved_changes";
                    else
                    {
                        try
                        {
                            if (!EditorSceneManager.CloseScene(previous, true))
                                reason = "close_failed";
                        }
                        catch (Exception close)
                        {
                            reason = $"close_failed: {close.Message}";
                        }
                    }
                    if (reason != null)
                        preservedScenes.Add(
                            new
                            {
                                sceneName = previous.name,
                                scenePath = previous.path,
                                reason,
                            }
                        );
                }
                bool replacementComplete = preservedScenes.Count == 0;
                return new SuccessResponse(
                    replacementComplete
                        ? template == null
                            ? $"Scene '{Path.GetFileName(relativePath)}' created successfully at '{relativePath}'."
                            : $"Created scene from template '{template}'."
                        : "Created the new scene; previous scenes remain loaded because they have unsaved changes or could not be closed.",
                    new
                    {
                        path = scene.path,
                        sceneName = scene.name,
                        scenePath = scene.path,
                        template,
                        rootObjectCount = scene.rootCount,
                        saved = !string.IsNullOrEmpty(scene.path),
                        replacementComplete,
                        preservedScenes,
                    }
                );
            }
            catch (Exception ex)
            {
                string recovery = "";
                if (!saved)
                {
                    try
                    {
                        if (previousActive.IsValid() && previousActive.isLoaded && !EnsureActiveScene(previousActive))
                            recovery += " Could not restore the previous active scene.";
                    }
                    catch (Exception restore)
                    {
                        recovery += $" Could not restore the previous active scene: {restore.Message}.";
                    }
                    try
                    {
                        if (scene.IsValid() && !EditorSceneManager.CloseScene(scene, true))
                            recovery += " Could not close the failed new scene.";
                    }
                    catch (Exception close)
                    {
                        recovery += $" Could not close the failed new scene: {close.Message}.";
                    }
                    try
                    {
                        if (!string.IsNullOrEmpty(relativePath) && File.Exists(AssetPathUtility.GetFullAssetPath(relativePath)))
                            recovery += $" A partial output may remain at '{relativePath}'.";
                    }
                    catch (Exception inspect)
                    {
                        recovery += $" Could not inspect the output path: {inspect.Message}.";
                    }
                }
                return new ErrorResponse($"Error creating scene: {ex.Message}{recovery}");
            }
        }

        private static object LoadScene(string relativePath, JObject observation = null)
        {
            if (!SceneAssetExists(relativePath))
            {
                return new ErrorResponse($"Scene file not found at '{relativePath}'.");
            }

            var dirtyError = RequireSavedScenesBeforeReplacement();
            if (dirtyError != null)
                return dirtyError;

            try
            {
                Scene scene = EditorSceneManager.OpenScene(relativePath, OpenSceneMode.Single);
                return SceneReceipt(
                    new SuccessResponse(
                        $"Scene '{relativePath}' loaded successfully.",
                        new { path = relativePath, name = Path.GetFileNameWithoutExtension(relativePath) }
                    ),
                    scene,
                    observation
                );
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Error loading scene '{relativePath}': {e.Message}");
            }
        }

        private static object LoadScene(int buildIndex, bool additive, JObject observation = null)
        {
            if (buildIndex < 0 || buildIndex >= SceneManager.sceneCountInBuildSettings)
            {
                return new ErrorResponse($"Invalid build index: {buildIndex}. Must be between 0 and {SceneManager.sceneCountInBuildSettings - 1}.");
            }

            if (!additive)
            {
                var dirtyError = RequireSavedScenesBeforeReplacement();
                if (dirtyError != null)
                    return dirtyError;
            }

            try
            {
                string scenePath = SceneUtility.GetScenePathByBuildIndex(buildIndex);
                if (additive)
                    return LoadSceneAdditive(scenePath, observation);
                Scene scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
                return SceneReceipt(
                    new SuccessResponse(
                        $"Scene at build index {buildIndex} ('{scenePath}') loaded successfully.",
                        new
                        {
                            path = scenePath,
                            name = Path.GetFileNameWithoutExtension(scenePath),
                            buildIndex = buildIndex,
                        }
                    ),
                    scene,
                    observation
                );
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Error loading scene with build index {buildIndex}: {e.Message}");
            }
        }

        private static ErrorResponse RequireSavedScenesBeforeReplacement()
        {
            // Single mode closes every open scene, including inactive additive scenes.
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (scene.isLoaded && scene.isDirty)
                    return new ErrorResponse($"Scene '{scene.name}' has unsaved changes. Please save or discard changes before replacing loaded scenes.");
            }
            return null;
        }

        private static object SaveScene(Scene currentScene, string fullPath, string relativePath, bool allowOverwrite, JObject observation)
        {
            try
            {
                using var folders = new AssetFolderScope();
                if (!currentScene.IsValid())
                {
                    return new ErrorResponse("No valid scene is currently active to save.");
                }

                bool saved;
                string finalPath = currentScene.path; // Path where it was last saved or will be saved

                if (
                    !string.IsNullOrEmpty(relativePath)
                    && !string.Equals(
                        currentScene.path,
                        relativePath,
                        Application.platform == RuntimePlatform.WindowsEditor ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal
                    )
                )
                {
                    // Save As...
                    // Ensure directory exists
                    relativePath = GetContainedScenePath(relativePath, true);
                    fullPath = AssetPathUtility.GetFullAssetPath(relativePath);
                    if (File.Exists(fullPath) && !allowOverwrite)
                        return new ErrorResponse($"Scene already exists at '{relativePath}'. Set allow_overwrite to true to replace it.");
                    folders.EnsureParentDirectory(relativePath);

                    AssetPathUtility.GetFullAssetPath(relativePath);
                    saved = EditorSceneManager.SaveScene(currentScene, relativePath);
                    finalPath = relativePath;
                }
                else
                {
                    // Save (overwrite existing or save untitled)
                    if (string.IsNullOrEmpty(currentScene.path))
                    {
                        // Scene is untitled, needs a path
                        return new ErrorResponse("Cannot save an untitled scene without providing a 'name' and 'path'. Use Save As functionality.");
                    }
                    string currentPath = GetContainedScenePath(currentScene.path, true);
                    AssetPathUtility.GetFullAssetPath(currentPath);
                    saved = EditorSceneManager.SaveScene(currentScene);
                }

                if (saved)
                {
                    var response = new SuccessResponse(
                        $"Scene '{currentScene.name}' saved successfully to '{finalPath}'.",
                        new { path = finalPath, name = currentScene.name }
                    );
                    folders.Complete();
                    return SceneReceipt(response, currentScene, observation);
                }
                else
                {
                    return new ErrorResponse($"Failed to save scene '{currentScene.name}'.");
                }
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Error saving scene: {e.Message}");
            }
        }

        private static object CaptureScreenshot(SceneCommand cmd, CancellationToken cancellationToken = default)
        {
            try
            {
                string fileName = cmd.fileName;
                int resolvedSuperSize = cmd.superSize ?? 1;
                ScreenshotUtility.ValidateSuperSize(resolvedSuperSize);
                bool includeImage = cmd.includeImage ?? false;
                int maxResolution = cmd.maxResolution ?? 0; // 0 = let ScreenshotUtility default to 640
                ScreenshotUtility.ValidateMaxResolution(maxResolution);
                string cameraRef = cmd.camera;
                string captureSource = string.IsNullOrWhiteSpace(cmd.captureSource) ? "game_view" : cmd.captureSource.Trim().ToLowerInvariant();

                if (captureSource != "game_view" && captureSource != "scene_view")
                {
                    return new ErrorResponse($"Invalid capture_source '{cmd.captureSource}'. Valid values: 'game_view', 'scene_view'.");
                }

                if (captureSource == "scene_view")
                {
                    if (resolvedSuperSize > 1)
                    {
                        return new ErrorResponse(
                            "capture_source='scene_view' does not support super_size above 1. Remove 'super_size' or use capture_source='game_view'."
                        );
                    }
                    if (!string.IsNullOrEmpty(cmd.batch))
                    {
                        return new ErrorResponse("capture_source='scene_view' does not support batch modes. Use capture_source='game_view' for batch capture.");
                    }
                    if (cmd.viewPosition.HasValue || cmd.viewRotation.HasValue)
                    {
                        return new ErrorResponse(
                            "capture_source='scene_view' does not support view_position/view_rotation. Use view_target to frame a GameObject or world position."
                        );
                    }
                    if (!string.IsNullOrEmpty(cameraRef))
                    {
                        return new ErrorResponse(
                            "capture_source='scene_view' does not support camera selection. Remove 'camera' or use capture_source='game_view'."
                        );
                    }
                    return CaptureSceneViewScreenshot(cmd, fileName, resolvedSuperSize, includeImage, maxResolution, cancellationToken);
                }

                // Batch capture (e.g., "surround" for 6 angles around the scene)
                if (!string.IsNullOrEmpty(cmd.batch))
                {
                    if (cmd.batch.Equals("surround", StringComparison.OrdinalIgnoreCase))
                        return CaptureSurroundBatch(cmd, cancellationToken);
                    if (cmd.batch.Equals("orbit", StringComparison.OrdinalIgnoreCase))
                        return CaptureOrbitBatch(cmd, cancellationToken);
                    return new ErrorResponse($"Unknown batch mode: '{cmd.batch}'. Valid modes: 'surround', 'orbit'.");
                }

                // Positioned view-based capture (creates temp camera at view_position, aimed at view_target)
                if ((cmd.viewTarget != null && cmd.viewTarget.Type != JTokenType.Null) || cmd.viewPosition.HasValue)
                {
                    return CapturePositionedScreenshot(cmd, cancellationToken);
                }

                // Batch mode warning
                if (Application.isBatchMode)
                {
                    McpLog.Warn("[ManageScene] Screenshot capture in batch mode uses camera-based fallback. Results may vary.");
                }

                // Resolve camera target
                Camera targetCamera = null;
                if (!string.IsNullOrEmpty(cameraRef))
                {
                    targetCamera = ResolveCamera(cameraRef);
                    if (targetCamera == null)
                    {
                        return new ErrorResponse($"Camera '{cameraRef}' not found. Provide a Camera GameObject name, path, or instance ID.");
                    }
                }

                if (targetCamera != null)
                {
                    string folderOverride = ScreenshotPreferences.Resolve(cmd.outputFolder);
                    ScreenshotCaptureResult result = ScreenshotUtility.CaptureFromCameraToProjectFolder(
                        targetCamera,
                        cancellationToken,
                        fileName,
                        resolvedSuperSize,
                        ensureUniqueFileName: true,
                        includeImage: includeImage,
                        maxResolution: maxResolution,
                        folderOverride: folderOverride
                    );

                    if (ScreenshotUtility.IsUnderAssets(result.ProjectRelativePath))
                        AssetDatabase.ImportAsset(result.ProjectRelativePath, ImportAssetOptions.ForceSynchronousImport);
                    string message = $"Screenshot captured to '{result.ProjectRelativePath}' (camera: {targetCamera.name}).";
                    return new SuccessResponse(message, BuildScreenshotResponseData(result, targetCamera.name, includeImage));
                }

                string captureFallback = ScreenshotUtility.GameViewCaptureFallbackCause;
                string defaultFolderOverride = ScreenshotPreferences.Resolve(cmd.outputFolder);
                if (captureFallback == null && !includeImage)
                    PrepareGameViewCapture(fileName, resolvedSuperSize, defaultFolderOverride, cancellationToken, EnsureGameView, Screen.width, Screen.height);
                if (includeImage && Application.isPlaying)
                {
                    // The registry awaits the composited frame returned by this synchronous handler.
                    return CaptureCompositedScreenshotAsync(defaultFolderOverride, fileName, resolvedSuperSize, maxResolution, cancellationToken);
                }

                ScreenshotCaptureResult defaultResult;
                try
                {
                    defaultResult = includeImage
                        ? ScreenshotUtility.CaptureWithCameraInstead(
                            fileName,
                            resolvedSuperSize,
                            ensureUniqueFileName: true,
                            includeImage: true,
                            maxResolution: maxResolution,
                            folderOverride: defaultFolderOverride,
                            cause: captureFallback ?? "Edit mode has no composited frame available for an inline screenshot",
                            cancellationToken: cancellationToken
                        )
                        : ScreenshotUtility.CaptureToProjectFolder(
                            cancellationToken,
                            fileName,
                            resolvedSuperSize,
                            ensureUniqueFileName: true,
                            folderOverride: defaultFolderOverride
                        );
                }
                catch (InvalidOperationException ex)
                {
                    return new ErrorResponse(ex.Message);
                }

                if (ScreenshotUtility.IsUnderAssets(defaultResult.ProjectRelativePath))
                {
                    if (defaultResult.IsAsync)
                        ScheduleAssetImportWhenFileExists(defaultResult.ProjectRelativePath, defaultResult.FullPath, timeoutSeconds: 30.0);
                    else
                        AssetDatabase.ImportAsset(defaultResult.ProjectRelativePath, ImportAssetOptions.ForceSynchronousImport);
                }

                string verb = defaultResult.IsAsync ? "Screenshot requested" : "Screenshot captured";
                string defaultMessage = $"{verb} to '{defaultResult.ProjectRelativePath}'.";
                if (defaultResult.FallbackReason != null)
                    defaultMessage += " " + defaultResult.FallbackReason;
                return new SuccessResponse(defaultMessage, BuildScreenshotResponseData(defaultResult, defaultResult.FallbackCameraName, includeImage));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Error capturing screenshot: {e.Message}");
            }
        }

        private static Dictionary<string, object> BuildScreenshotResponseData(ScreenshotCaptureResult result, string cameraName, bool includeImage)
        {
            var data = new Dictionary<string, object>
            {
                { "path", result.ProjectRelativePath },
                { "fullPath", result.FullPath },
                { "superSize", result.SuperSize },
                { "isAsync", result.IsAsync },
                { "captureSource", "game_view" },
            };
            if (cameraName != null)
                data["camera"] = cameraName;

            if (includeImage && result.ImageBase64 != null)
            {
                data["imageBase64"] = result.ImageBase64;
                data["imageWidth"] = result.ImageWidth;
                data["imageHeight"] = result.ImageHeight;
            }

            if (result.FallbackReason != null)
            {
                data["captureSource"] = "camera_fallback";
                data["fallbackReason"] = result.FallbackReason;
            }

            return data;
        }

        internal static void PrepareGameViewCapture(
            string fileName,
            int superSize,
            string folder,
            CancellationToken token,
            Action ensureView,
            int width,
            int height
        )
        {
            token.ThrowIfCancellationRequested();
            // Do not reserve a name here. A second capture can publish during
            // the wait, so the writer must revalidate and choose a unique path.
            ScreenshotUtility.ValidateCaptureDimensions(Mathf.Max(1, width), Mathf.Max(1, height), superSize, out _, out _);
            ScreenshotUtility.PrepareCaptureResult(fileName, superSize, true, folder, isAsync: true);
            token.ThrowIfCancellationRequested();
            TransportCommandDispatcher.CurrentGuard?.ThrowIfInterrupted();
            ensureView();
        }

        internal static async Task<object> CaptureCompositedScreenshotAsync(
            string folderOverride,
            string fileName,
            int resolvedSuperSize,
            int maxResolution,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            ScreenshotCaptureResult result;
            try
            {
                result = await ScreenshotUtility
                    .CaptureCompositedForViewAsync(
                        () =>
                        {
                            if (!Application.isPlaying)
                                throw new InvalidOperationException("Play mode ended before composited capture could start.");
                            PrepareGameViewCapture(fileName, resolvedSuperSize, folderOverride, cancellationToken, EnsureGameView, Screen.width, Screen.height);
                        },
                        cancellationToken,
                        fileName,
                        resolvedSuperSize,
                        ensureUniqueFileName: true,
                        includeImage: true,
                        maxResolution: maxResolution,
                        folderOverride: folderOverride
                    )
                    .ConfigureAwait(true);
            }
            catch (TimeoutException ex)
            {
                return new ErrorResponse(ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return new ErrorResponse(ex.Message);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                return new ErrorResponse($"Error capturing screenshot: {ex.Message}");
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (ScreenshotUtility.IsUnderAssets(result.ProjectRelativePath))
                AssetDatabase.ImportAsset(result.ProjectRelativePath, ImportAssetOptions.ForceSynchronousImport);

            // A fallback names the camera that actually rendered, which need not be Camera.main.
            string cameraName = result.FallbackCameraName ?? (Camera.main != null ? Camera.main.name : "composited");
            string message = $"Screenshot captured to '{result.ProjectRelativePath}' (camera: {cameraName}).";
            if (result.FallbackReason != null)
                message += " " + result.FallbackReason;
            return new SuccessResponse(message, BuildScreenshotResponseData(result, cameraName, includeImage: true));
        }

        private static object CaptureSceneViewScreenshot(
            SceneCommand cmd,
            string fileName,
            int resolvedSuperSize,
            bool includeImage,
            int maxResolution,
            CancellationToken cancellationToken = default
        )
        {
            double frameWait = SceneViewRepaintWait.ReadTimeout(cmd.frameWaitTimeout);
            if (Application.isBatchMode)
            {
                return new ErrorResponse("capture_source='scene_view' is not supported in batch mode.");
            }

            var sceneView = SceneView.lastActiveSceneView;
            if (sceneView == null)
            {
                return new ErrorResponse("No active Scene View found. Open a Scene View window first, then retry screenshot with capture_source='scene_view'.");
            }

            return CaptureSceneViewScreenshotAsync(cmd, fileName, resolvedSuperSize, includeImage, maxResolution, sceneView, frameWait, cancellationToken);
        }

        private static async Task<object> CaptureSceneViewScreenshotAsync(
            SceneCommand cmd,
            string fileName,
            int resolvedSuperSize,
            bool includeImage,
            int maxResolution,
            SceneView sceneView,
            double frameWait,
            CancellationToken cancellationToken
        )
        {
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bool entered = false;
            void Cancel() => operation.Cancel();
            AssemblyReloadEvents.beforeAssemblyReload += Cancel;
            EditorApplication.quitting += Cancel;
            try
            {
                operation.Token.ThrowIfCancellationRequested();
                double deadline = EditorApplication.timeSinceStartup + frameWait;
                entered = await SceneCaptureGate.WaitAsync(TimeSpan.FromSeconds(frameWait), operation.Token);
                if (!entered)
                    throw new TimeoutException("Scene View capture remained busy within timeout_seconds. No screenshot was written.");
                operation.Token.ThrowIfCancellationRequested();
                string sceneViewFolderOverride = ScreenshotPreferences.Resolve(cmd.outputFolder);
                ScreenshotCaptureResult result;
                int viewportWidth;
                int viewportHeight;
                try
                {
                    var preparedCapture = EditorWindowScreenshotUtility.PrepareSceneViewCapture(
                        fileName,
                        resolvedSuperSize,
                        true,
                        maxResolution,
                        sceneViewFolderOverride
                    );
                    EditorWindowScreenshotUtility.ValidateSceneViewViewport(sceneView);
                    var error = FocusCaptureView(cmd.viewTarget, operation.Token, sceneView.Focus, bounds => sceneView.Frame(bounds, true), deadline);
                    if (error != null)
                        return error;
                    double remaining = deadline - EditorApplication.timeSinceStartup;
                    if (remaining <= 0)
                        throw new TimeoutException("Scene View capture exceeded timeout_seconds before repaint. No screenshot was written.");
                    await SceneViewRepaintWait.WaitAsync(sceneView, remaining, operation.Token);
                    operation.Token.ThrowIfCancellationRequested();
                    result = EditorWindowScreenshotUtility.CaptureSceneViewViewportToProject(
                        sceneView,
                        fileName,
                        resolvedSuperSize,
                        ensureUniqueFileName: true,
                        includeImage: includeImage,
                        maxResolution: maxResolution,
                        out viewportWidth,
                        out viewportHeight,
                        folderOverride: sceneViewFolderOverride,
                        preparedCapture: preparedCapture
                    );
                }
                catch (InvalidOperationException ex) when (ex.Message.StartsWith("Screenshot folder", StringComparison.Ordinal))
                {
                    return new ErrorResponse(ex.Message);
                }

                if (ScreenshotUtility.IsUnderAssets(result.ProjectRelativePath))
                    AssetDatabase.ImportAsset(result.ProjectRelativePath, ImportAssetOptions.ForceSynchronousImport);
                string sceneViewName = sceneView.titleContent?.text ?? "Scene";

                var data = new Dictionary<string, object>
                {
                    { "path", result.ProjectRelativePath },
                    { "fullPath", result.FullPath },
                    { "superSize", result.SuperSize },
                    { "isAsync", false },
                    { "camera", sceneView.camera != null ? sceneView.camera.name : "SceneCamera" },
                    { "captureSource", "scene_view" },
                    { "captureMode", "scene_view_viewport" },
                    { "sceneViewName", sceneViewName },
                    { "viewportWidth", viewportWidth },
                    { "viewportHeight", viewportHeight },
                };

                if (cmd.viewTarget != null && cmd.viewTarget.Type != JTokenType.Null)
                {
                    data["viewTarget"] = cmd.viewTarget;
                }

                if (includeImage && result.ImageBase64 != null)
                {
                    data["imageBase64"] = result.ImageBase64;
                    data["imageWidth"] = result.ImageWidth;
                    data["imageHeight"] = result.ImageHeight;
                }

                return new SuccessResponse($"Scene View screenshot captured to '{result.ProjectRelativePath}' (scene view: {sceneViewName}).", data);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Error capturing Scene View screenshot: {e.Message}");
            }
            finally
            {
                AssemblyReloadEvents.beforeAssemblyReload -= Cancel;
                EditorApplication.quitting -= Cancel;
                if (entered)
                    SceneCaptureGate.Release();
            }
        }

        /// <summary>
        /// Captures screenshots from 6 angles around scene bounds (or a view_target) for AI scene understanding.
        /// Does NOT save to disk — returns all images as inline base64 PNGs. Always uses camera-based capture.
        /// </summary>
        private static object CaptureSurroundBatch(SceneCommand cmd, CancellationToken cancellationToken = default)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                int maxRes = cmd.maxResolution ?? 480;
                ScreenshotUtility.ValidateBatchCapture(Mathf.Max(1, Screen.width), Mathf.Max(1, Screen.height), 6, maxRes);

                Vector3 center;
                float radius;

                // If view_target is provided, center on that target instead of scene bounds
                if (cmd.viewTarget != null && cmd.viewTarget.Type != JTokenType.Null)
                {
                    var targetPos3 = VectorParsing.ParseVector3(cmd.viewTarget);
                    if (targetPos3.HasValue)
                    {
                        center = targetPos3.Value;
                        radius = 5f;
                    }
                    else
                    {
                        Scene targetScene = EditorSceneManager.GetActiveScene();
                        var targetGo = ResolveGameObject(cmd.viewTarget, targetScene);
                        if (targetGo == null)
                            return new ErrorResponse($"view_target '{cmd.viewTarget}' not found for batch capture.");

                        Bounds targetBounds = new Bounds(targetGo.transform.position, Vector3.zero);
                        foreach (var r in targetGo.GetComponentsInChildren<Renderer>())
                        {
                            if (r != null && r.gameObject.activeInHierarchy)
                                targetBounds.Encapsulate(r.bounds);
                        }
                        center = targetBounds.center;
                        radius = targetBounds.extents.magnitude * 2.5f;
                        radius = Mathf.Max(radius, 5f);
                    }
                }
                else
                {
                    // Default: calculate combined bounds of all renderers in the scene
                    Bounds bounds = new Bounds(Vector3.zero, Vector3.zero);
                    bool hasBounds = false;
                    var renderers = UnityFindObjectsCompat.FindAll<Renderer>();
                    foreach (var r in renderers)
                    {
                        if (r == null || !r.gameObject.activeInHierarchy)
                            continue;
                        if (!hasBounds)
                        {
                            bounds = r.bounds;
                            hasBounds = true;
                        }
                        else
                        {
                            bounds.Encapsulate(r.bounds);
                        }
                    }

                    if (!hasBounds)
                        return new ErrorResponse("No renderers found in the scene. Cannot determine scene bounds for batch capture.");

                    center = bounds.center;
                    radius = bounds.extents.magnitude * 2.5f;
                    radius = Mathf.Max(radius, 5f);
                }

                // Define 6 viewpoints: front, back, left, right, top, bird's-eye (45° elevated front-right)
                var angles = new[]
                {
                    ("front", new Vector3(center.x, center.y, center.z - radius)),
                    ("back", new Vector3(center.x, center.y, center.z + radius)),
                    ("left", new Vector3(center.x - radius, center.y, center.z)),
                    ("right", new Vector3(center.x + radius, center.y, center.z)),
                    ("top", new Vector3(center.x, center.y + radius, center.z)),
                    ("bird_eye", new Vector3(center.x + radius * 0.7f, center.y + radius * 0.7f, center.z - radius * 0.7f)),
                };

                string outputFolder = ResolveAbsoluteOutputFolder(cmd.outputFolder);

                // Create a temporary camera
                var tempGo = new GameObject("__MCP_MultiAngle_Temp_Camera__");
                tempGo.hideFlags |= HideFlags.DontSaveInEditor;
                Camera tempCam = tempGo.AddComponent<Camera>();
                tempCam.fieldOfView = 60f;
                tempCam.nearClipPlane = 0.1f;
                tempCam.farClipPlane = radius * 4f;
                tempCam.clearFlags = CameraClearFlags.Skybox;

                // Force material refresh once before capture loop
                EditorApplication.QueuePlayerLoopUpdate();
                SceneView.RepaintAll();

                var tiles = new List<Texture2D>();
                var captureBudget = new ScreenshotUtility.CaptureBatchBudget(cancellationToken);
                var tileLabels = new List<string>();
                var shotMeta = new List<object>();
                try
                {
                    ScreenshotUtility.ValidateBatchCapture(Mathf.Max(1, tempCam.pixelWidth), Mathf.Max(1, tempCam.pixelHeight), 6, maxRes);
                    foreach (var (label, pos) in angles)
                    {
                        tempCam.transform.position = pos;
                        tempCam.transform.LookAt(center);

                        Texture2D tile = ScreenshotUtility.RenderOwnedCameraTileToTexture(tempCam, maxRes, captureBudget);
                        tiles.Add(tile);
                        tileLabels.Add(label);
                        shotMeta.Add(new Dictionary<string, object> { { "angle", label }, { "position", new[] { pos.x, pos.y, pos.z } } });
                    }

                    captureBudget.ThrowIfCancellationRequested();
                    var (compositeB64, compW, compH) = ScreenshotUtility.ComposeContactSheet(tiles, tileLabels);

                    return new SuccessResponse(
                        $"Captured {shotMeta.Count} multi-angle screenshots as contact sheet ({compW}x{compH}). Scene bounds center: ({center.x:F1}, {center.y:F1}, {center.z:F1}), radius: {radius:F1}.",
                        new
                        {
                            sceneCenter = new[] { center.x, center.y, center.z },
                            sceneRadius = radius,
                            outputFolder = outputFolder,
                            imageBase64 = compositeB64,
                            imageWidth = compW,
                            imageHeight = compH,
                            shots = shotMeta,
                        }
                    );
                }
                finally
                {
                    ScreenshotUtility.ReleaseCaptureTiles(tiles);
                    UnityEngine.Object.DestroyImmediate(tempGo);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Error capturing batch screenshots: {e.Message}");
            }
        }

        /// <summary>
        /// Captures screenshots from a configurable orbit around a target for visual QA.
        /// Supports custom azimuth count, elevation angles, distance, and FOV.
        /// Returns a single composite contact-sheet image (imageBase64) plus per-shot metadata (no files saved to disk).
        /// </summary>
        private static object CaptureOrbitBatch(SceneCommand cmd, CancellationToken cancellationToken = default)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                int maxRes = cmd.maxResolution ?? 480;
                int azimuthCount = cmd.orbitAngles ?? 8;
                if (azimuthCount < 1 || azimuthCount > 36)
                    return new ErrorResponse("Orbit angles must be between 1 and 36.");
                float[] elevations = cmd.orbitElevations ?? new[] { 0f, 30f, -15f };
                if (
                    elevations.Length < 1
                    || elevations.Length > ScreenshotUtility.MaxOrbitElevations
                    || azimuthCount > ScreenshotUtility.MaxBatchShots / elevations.Length
                )
                    return new ErrorResponse("Orbit elevation or total shot count exceeds its budget.");
                foreach (float elevation in elevations)
                    if (float.IsNaN(elevation) || float.IsInfinity(elevation))
                        return new ErrorResponse("Orbit elevations must be finite.");
                int shots = azimuthCount * elevations.Length;
                ScreenshotUtility.ValidateBatchCapture(Mathf.Max(1, Screen.width), Mathf.Max(1, Screen.height), shots, maxRes);
                float fov = Mathf.Clamp(cmd.orbitFov ?? 60f, 10f, 120f);

                Vector3 center;
                float radius;

                // Resolve center and radius from view_target or scene bounds
                if (cmd.viewTarget != null && cmd.viewTarget.Type != JTokenType.Null)
                {
                    var targetPos3 = VectorParsing.ParseVector3(cmd.viewTarget);
                    if (targetPos3.HasValue)
                    {
                        center = targetPos3.Value;
                        radius = cmd.orbitDistance ?? 5f;
                    }
                    else
                    {
                        Scene targetScene = EditorSceneManager.GetActiveScene();
                        var targetGo = ResolveGameObject(cmd.viewTarget, targetScene);
                        if (targetGo == null)
                            return new ErrorResponse($"view_target '{cmd.viewTarget}' not found for orbit capture.");

                        Bounds targetBounds = new Bounds(targetGo.transform.position, Vector3.zero);
                        foreach (var r in targetGo.GetComponentsInChildren<Renderer>())
                        {
                            if (r != null && r.gameObject.activeInHierarchy)
                                targetBounds.Encapsulate(r.bounds);
                        }
                        center = targetBounds.center;
                        radius = cmd.orbitDistance ?? Mathf.Max(targetBounds.extents.magnitude * 2.0f, 3f);
                    }
                }
                else
                {
                    // Default: calculate combined bounds of all renderers in the scene
                    Bounds bounds = new Bounds(Vector3.zero, Vector3.zero);
                    bool hasBounds = false;
                    var renderers = UnityFindObjectsCompat.FindAll<Renderer>();
                    foreach (var r in renderers)
                    {
                        if (r == null || !r.gameObject.activeInHierarchy)
                            continue;
                        if (!hasBounds)
                        {
                            bounds = r.bounds;
                            hasBounds = true;
                        }
                        else
                            bounds.Encapsulate(r.bounds);
                    }

                    if (!hasBounds)
                        return new ErrorResponse("No renderers found in the scene. Cannot determine scene bounds for orbit capture.");

                    center = bounds.center;
                    radius = cmd.orbitDistance ?? Mathf.Max(bounds.extents.magnitude * 2.0f, 3f);
                }

                string outputFolder = ResolveAbsoluteOutputFolder(cmd.outputFolder);

                // Create a temporary camera
                var tempGo = new GameObject("__MCP_OrbitCapture_Temp_Camera__");
                tempGo.hideFlags |= HideFlags.DontSaveInEditor;
                Camera tempCam = tempGo.AddComponent<Camera>();
                tempCam.fieldOfView = fov;
                tempCam.nearClipPlane = 0.1f;
                tempCam.farClipPlane = radius * 4f;
                tempCam.clearFlags = CameraClearFlags.Skybox;

                // Force material refresh once before capture loop
                EditorApplication.QueuePlayerLoopUpdate();
                SceneView.RepaintAll();

                var tiles = new List<Texture2D>();
                var captureBudget = new ScreenshotUtility.CaptureBatchBudget(cancellationToken);
                var tileLabels = new List<string>();
                var shotMeta = new List<object>();
                try
                {
                    ScreenshotUtility.ValidateBatchCapture(Mathf.Max(1, tempCam.pixelWidth), Mathf.Max(1, tempCam.pixelHeight), shots, maxRes);
                    foreach (float elevDeg in elevations)
                    {
                        float elevRad = elevDeg * Mathf.Deg2Rad;
                        float y = Mathf.Sin(elevRad) * radius;
                        float horizontalRadius = Mathf.Cos(elevRad) * radius;

                        for (int i = 0; i < azimuthCount; i++)
                        {
                            float azimuthDeg = i * (360f / azimuthCount);
                            float azimuthRad = azimuthDeg * Mathf.Deg2Rad;

                            float x = Mathf.Sin(azimuthRad) * horizontalRadius;
                            float z = Mathf.Cos(azimuthRad) * horizontalRadius;

                            Vector3 pos = center + new Vector3(x, y, z);
                            tempCam.transform.position = pos;
                            tempCam.transform.LookAt(center);

                            string dirLabel = GetDirectionLabel(azimuthDeg);
                            if (azimuthCount > 8)
                                dirLabel += $"_{azimuthDeg:F0}deg";
                            string elevLabel =
                                elevDeg > 0 ? $"above{elevDeg:F0}"
                                : elevDeg < 0 ? $"below{Mathf.Abs(elevDeg):F0}"
                                : "level";
                            string angleLabel = $"{dirLabel}_{elevLabel}";

                            Texture2D tile = ScreenshotUtility.RenderOwnedCameraTileToTexture(tempCam, maxRes, captureBudget);
                            tiles.Add(tile);
                            tileLabels.Add(angleLabel);
                            shotMeta.Add(
                                new Dictionary<string, object>
                                {
                                    { "angle", angleLabel },
                                    { "azimuth", azimuthDeg },
                                    { "elevation", elevDeg },
                                    { "position", new[] { pos.x, pos.y, pos.z } },
                                }
                            );
                        }
                    }

                    // Compose all tiles into a single contact-sheet grid image
                    captureBudget.ThrowIfCancellationRequested();
                    var (compositeB64, compW, compH) = ScreenshotUtility.ComposeContactSheet(tiles, tileLabels);

                    return new SuccessResponse(
                        $"Captured {shotMeta.Count} orbit screenshots as contact sheet ({compW}x{compH}, {azimuthCount} azimuths x {elevations.Length} elevations). Center: ({center.x:F1}, {center.y:F1}, {center.z:F1}), radius: {radius:F1}.",
                        new
                        {
                            sceneCenter = new[] { center.x, center.y, center.z },
                            orbitRadius = radius,
                            orbitAngles = azimuthCount,
                            orbitElevations = elevations,
                            orbitFov = fov,
                            outputFolder = outputFolder,
                            imageBase64 = compositeB64,
                            imageWidth = compW,
                            imageHeight = compH,
                            shots = shotMeta,
                        }
                    );
                }
                finally
                {
                    ScreenshotUtility.ReleaseCaptureTiles(tiles);
                    UnityEngine.Object.DestroyImmediate(tempGo);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Error capturing orbit screenshots: {e.Message}");
            }
        }

        /// <summary>
        /// Captures a single screenshot from a temporary camera placed at view_position and aimed at view_target.
        /// Returns inline base64 PNG and also saves the image to the resolved screenshot folder
        /// (caller's <c>output_folder</c> override -> <c>ScreenshotPreferences.DefaultFolder</c> -> built-in <c>Assets/Screenshots</c>).
        /// </summary>
        private static object CapturePositionedScreenshot(SceneCommand cmd, CancellationToken cancellationToken)
        {
            try
            {
                var output = ScreenshotUtility.PrepareCaptureResult(cmd.fileName, 1, true, ScreenshotPreferences.Resolve(cmd.outputFolder), false);
                int maxRes = cmd.maxResolution ?? 640;

                // Resolve where to aim
                Vector3? targetPos = null;
                if (cmd.viewTarget != null && cmd.viewTarget.Type != JTokenType.Null)
                {
                    var parsedPos = VectorParsing.ParseVector3(cmd.viewTarget);
                    if (parsedPos.HasValue)
                    {
                        targetPos = parsedPos.Value;
                    }
                    else
                    {
                        Scene activeScene = EditorSceneManager.GetActiveScene();
                        var resolvedGo = ResolveGameObject(cmd.viewTarget, activeScene);
                        if (resolvedGo == null)
                            return new ErrorResponse($"view_target '{cmd.viewTarget}' not found.");
                        targetPos = resolvedGo.transform.position;
                    }
                }

                // Determine camera position
                Vector3 camPos;
                if (cmd.viewPosition.HasValue)
                {
                    camPos = cmd.viewPosition.Value;
                }
                else if (targetPos.HasValue)
                {
                    // Default: offset from view_target
                    camPos = targetPos.Value + new Vector3(0, 2, -5);
                }
                else
                {
                    return new ErrorResponse("Provide 'view_target' or 'view_position' for a positioned screenshot.");
                }

                // Create temporary camera
                var tempGo = new GameObject("__MCP_PositionedCapture_Temp__");
                tempGo.hideFlags |= HideFlags.DontSaveInEditor;
                Camera tempCam = tempGo.AddComponent<Camera>();
                tempCam.fieldOfView = 60f;
                tempCam.nearClipPlane = 0.1f;
                tempCam.farClipPlane = 1000f;
                tempCam.clearFlags = CameraClearFlags.Skybox;
                tempCam.transform.position = camPos;

                try
                {
                    if (cmd.viewRotation.HasValue)
                        tempCam.transform.rotation = Quaternion.Euler(cmd.viewRotation.Value);
                    else if (targetPos.HasValue)
                        tempCam.transform.LookAt(targetPos.Value);

                    var (b64, w, h) = ScreenshotUtility.RenderCameraToBase64(tempCam, maxRes, cancellationToken);

                    // Resolve output folder (per-call override → user pref → built-in default).
                    string resolvedFolderSpec = ScreenshotPreferences.Resolve(cmd.outputFolder);
                    string folderAbsolute;
                    try
                    {
                        folderAbsolute = ScreenshotUtility.ResolveFolderAbsolute(resolvedFolderSpec);
                    }
                    catch (InvalidOperationException ex)
                    {
                        return new ErrorResponse(ex.Message);
                    }
                    string fullPath = output.FullPath;
                    byte[] pngBytes = System.Convert.FromBase64String(b64);
                    cancellationToken.ThrowIfCancellationRequested();
                    ScreenshotFileUtility.WriteCaptureBytes(fullPath, pngBytes);

                    string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, "..")).Replace('\\', '/');
                    string normalizedFull = fullPath.Replace('\\', '/');
                    string normalizedRoot = projectRoot.EndsWith("/") ? projectRoot : projectRoot + "/";
                    string projectRelativePath = normalizedFull.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase)
                        ? normalizedFull.Substring(normalizedRoot.Length)
                        : normalizedFull;

                    if (ScreenshotUtility.IsUnderAssets(projectRelativePath))
                        AssetDatabase.ImportAsset(projectRelativePath, ImportAssetOptions.ForceSynchronousImport);

                    var data = new Dictionary<string, object>
                    {
                        { "imageBase64", b64 },
                        { "imageWidth", w },
                        { "imageHeight", h },
                        { "viewPosition", new[] { camPos.x, camPos.y, camPos.z } },
                        { "outputFolder", folderAbsolute.Replace('\\', '/') },
                        { "path", projectRelativePath },
                        { "fullPath", normalizedFull },
                    };
                    if (targetPos.HasValue)
                        data["viewTarget"] = new[] { targetPos.Value.x, targetPos.Value.y, targetPos.Value.z };

                    return new SuccessResponse($"Positioned screenshot captured (max {maxRes}px) and saved to '{projectRelativePath}'.", data);
                }
                finally
                {
                    UnityEngine.Object.DestroyImmediate(tempGo);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Error capturing positioned screenshot: {e.Message}");
            }
        }

        /// <summary>
        /// Resolves the per-call/per-pref/built-in screenshot folder spec to an absolute path.
        /// Propagates validation errors from <see cref="ScreenshotUtility.ResolveFolderAbsolute"/>
        /// so callers can surface them rather than silently writing somewhere else.
        /// </summary>
        private static string ResolveAbsoluteOutputFolder(string callerOverride)
        {
            string spec = ScreenshotPreferences.Resolve(callerOverride);
            return ScreenshotUtility.ResolveFolderAbsolute(spec).Replace('\\', '/');
        }

        private static string GetDirectionLabel(float azimuthDeg)
        {
            float a = ((azimuthDeg % 360f) + 360f) % 360f;
            if (a < 22.5f || a >= 337.5f)
                return "front";
            if (a < 67.5f)
                return "front_right";
            if (a < 112.5f)
                return "right";
            if (a < 157.5f)
                return "back_right";
            if (a < 202.5f)
                return "back";
            if (a < 247.5f)
                return "back_left";
            if (a < 292.5f)
                return "left";
            return "front_left";
        }

        /// <summary>
        /// Resolves a camera by name, path, or instance ID.
        /// </summary>
        private static Camera ResolveCamera(string cameraRef)
        {
            if (string.IsNullOrEmpty(cameraRef))
                return null;

            // Try instance ID
            if (int.TryParse(cameraRef, out int id))
            {
                var obj = GameObjectLookup.ResolveInstanceID(id);
                if (obj is Camera cam)
                    return cam;
                if (obj is GameObject go)
                    return go.GetComponent<Camera>();
            }

            // Search all cameras by name or path
            var allCams = UnityFindObjectsCompat.FindAll<Camera>();
            foreach (var cam in allCams)
            {
                if (cam.name == cameraRef)
                    return cam;
                if (cam.gameObject.name == cameraRef)
                    return cam;
            }

            // Try path-based lookup
            if (cameraRef.Contains("/"))
            {
                var ids = GameObjectLookup.SearchGameObjects("by_path", cameraRef, includeInactive: false, maxResults: 1);
                if (ids.Count > 0)
                {
                    var go = GameObjectLookup.FindById(ids[0]);
                    if (go != null)
                        return go.GetComponent<Camera>();
                }
            }

            return null;
        }

        /// <summary>
        /// Frames the Scene View on a target GameObject or the entire scene.
        /// </summary>
        private static object FrameSceneView(SceneCommand cmd, bool instant = false)
        {
            try
            {
                var sceneView = SceneView.lastActiveSceneView;
                if (sceneView == null)
                {
                    return new ErrorResponse("No active Scene View found. Open a Scene View window first.");
                }

                if (cmd.sceneViewTarget != null && cmd.sceneViewTarget.Type != JTokenType.Null)
                {
                    var error = ResolveFrameTarget(cmd.sceneViewTarget, out var target, out var bounds);
                    if (error != null)
                        return error;
                    sceneView.Frame(bounds, instant);
                    return new SuccessResponse($"Scene View framed on '{target.name}'.", new { target = target.name });
                }
                else
                {
                    // Frame entire scene by computing combined bounds of all renderers
                    Bounds allBounds = new Bounds(Vector3.zero, Vector3.zero);
                    bool hasAny = false;
                    foreach (var r in UnityFindObjectsCompat.FindAll<Renderer>())
                    {
                        if (r == null || !r.gameObject.activeInHierarchy)
                            continue;
                        if (!hasAny)
                        {
                            allBounds = r.bounds;
                            hasAny = true;
                        }
                        else
                            allBounds.Encapsulate(r.bounds);
                    }
                    if (!hasAny)
                        allBounds = new Bounds(Vector3.zero, Vector3.one * 10f);
                    sceneView.Frame(allBounds, instant);
                    return new SuccessResponse("Scene View framed on entire scene.");
                }
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Error framing Scene View: {e.Message}");
            }
        }

        private static ErrorResponse ResolveFrameTarget(JToken value, out GameObject target, out Bounds bounds)
        {
            target = ResolveGameObject(value, EditorSceneManager.GetActiveScene());
            bounds = default;
            if (target == null)
                return new ErrorResponse($"Target GameObject '{value}' not found for scene_view_frame.");
            bounds = CalculateFrameBounds(target);
            return null;
        }

        internal static ErrorResponse FocusCaptureView(
            JToken target,
            CancellationToken token,
            Action focus,
            Action<Bounds> frame,
            double deadline = double.PositiveInfinity
        )
        {
            token.ThrowIfCancellationRequested();
            bool hasTarget = target != null && target.Type != JTokenType.Null;
            Bounds bounds = default;
            if (target is JArray coordinates)
            {
                if (coordinates.Count != 3 || !coordinates.All(ParamCoercion.IsNumericToken))
                    return new ErrorResponse("view_target must contain exactly three finite coordinates [x, y, z].");

                Vector3 position = VectorParsing.ParseVector3(coordinates).Value;
                bounds = new Bounds(position, Vector3.one);
            }
            else if (hasTarget)
            {
                var error = ResolveFrameTarget(target, out _, out bounds);
                if (error != null)
                    return error;
            }
            token.ThrowIfCancellationRequested();
            TransportCommandDispatcher.CurrentGuard?.ThrowIfInterrupted();
            if (EditorApplication.timeSinceStartup >= deadline)
                throw new TimeoutException("Scene View capture exceeded timeout_seconds before focus. No screenshot was written.");
            focus();
            // Frame the selected view even if a focus callback changes the active tab.
            if (hasTarget)
                frame(bounds);
            return null;
        }

        private static Bounds CalculateFrameBounds(GameObject target)
        {
            if (target == null)
                return new Bounds(Vector3.zero, Vector3.one);

            if (TryGetRectTransformBounds(target, out Bounds rectBounds))
                return rectBounds;

            if (TryGetRendererBounds(target, out Bounds rendererBounds))
                return rendererBounds;

            if (TryGetColliderBounds(target, out Bounds colliderBounds))
                return colliderBounds;

            return new Bounds(target.transform.position, Vector3.one);
        }

        private static bool TryGetRectTransformBounds(GameObject target, out Bounds bounds)
        {
            bounds = default(Bounds);
            var rectTransforms = target.GetComponentsInChildren<RectTransform>(true);
            bool hasBounds = false;
            var corners = new Vector3[4];

            foreach (var rectTransform in rectTransforms)
            {
                if (rectTransform == null || !rectTransform.gameObject.activeInHierarchy)
                    continue;

                rectTransform.GetWorldCorners(corners);
                for (int i = 0; i < corners.Length; i++)
                {
                    if (!hasBounds)
                    {
                        bounds = new Bounds(corners[i], Vector3.zero);
                        hasBounds = true;
                    }
                    else
                    {
                        bounds.Encapsulate(corners[i]);
                    }
                }
            }

            if (!hasBounds)
                return false;

            if (bounds.size.sqrMagnitude < 0.0001f)
                bounds.Expand(1f);

            return true;
        }

        private static bool TryGetRendererBounds(GameObject target, out Bounds bounds)
        {
            bounds = default(Bounds);
            var renderers = target.GetComponentsInChildren<Renderer>(true);
            bool hasBounds = false;
            foreach (var renderer in renderers)
            {
                if (renderer == null || !renderer.gameObject.activeInHierarchy)
                    continue;

                if (!hasBounds)
                {
                    bounds = renderer.bounds;
                    hasBounds = true;
                }
                else
                {
                    bounds.Encapsulate(renderer.bounds);
                }
            }

            return hasBounds;
        }

        private static bool TryGetColliderBounds(GameObject target, out Bounds bounds)
        {
            bounds = default(Bounds);
            bool hasBounds = false;
#if MCP_FOR_UNITY_PHYSICS
            var colliders = target.GetComponentsInChildren<Collider>(true);
            foreach (var collider in colliders)
            {
                if (collider == null || !collider.gameObject.activeInHierarchy)
                    continue;

                if (!hasBounds)
                {
                    bounds = collider.bounds;
                    hasBounds = true;
                }
                else
                {
                    bounds.Encapsulate(collider.bounds);
                }
            }

#endif
#if MCP_FOR_UNITY_PHYSICS2D
            var colliders2D = target.GetComponentsInChildren<Collider2D>(true);
            foreach (var collider in colliders2D)
            {
                if (collider == null || !collider.gameObject.activeInHierarchy)
                    continue;

                if (!hasBounds)
                {
                    bounds = collider.bounds;
                    hasBounds = true;
                }
                else
                {
                    bounds.Encapsulate(collider.bounds);
                }
            }

#endif
            return hasBounds;
        }

        private static void EnsureGameView()
        {
            try
            {
                // Ensure a Game View exists and has a chance to repaint before capture.
                try
                {
                    if (!EditorApplication.ExecuteMenuItem("Window/General/Game"))
                    {
                        // Some Unity versions expose hotkey suffixes in menu paths.
                        EditorApplication.ExecuteMenuItem("Window/General/Game %2");
                    }
                }
                catch (Exception e)
                {
                    try
                    {
                        McpLog.Debug($"[ManageScene] screenshot: failed to open Game View via menu item: {e.Message}");
                    }
                    catch { }
                }

                try
                {
                    var gameViewType = Type.GetType("UnityEditor.GameView,UnityEditor");
                    if (gameViewType != null)
                    {
                        var window = EditorWindow.GetWindow(gameViewType);
                        if (window != null)
                            window.Repaint();
                    }
                }
                catch (Exception e)
                {
                    try
                    {
                        McpLog.Debug($"[ManageScene] screenshot: failed to repaint Game View: {e.Message}");
                    }
                    catch { }
                }

                try
                {
                    SceneView.RepaintAll();
                }
                catch (Exception e)
                {
                    try
                    {
                        McpLog.Debug($"[ManageScene] screenshot: failed to repaint Scene View: {e.Message}");
                    }
                    catch { }
                }

                try
                {
                    EditorApplication.QueuePlayerLoopUpdate();
                }
                catch (Exception e)
                {
                    try
                    {
                        McpLog.Debug($"[ManageScene] screenshot: failed to queue player loop update: {e.Message}");
                    }
                    catch { }
                }
            }
            catch (Exception e)
            {
                try
                {
                    McpLog.Debug($"[ManageScene] screenshot: EnsureGameView failed: {e.Message}");
                }
                catch { }
            }
        }

        private static void ScheduleAssetImportWhenFileExists(string assetsRelativePath, string fullPath, double timeoutSeconds)
        {
            if (string.IsNullOrWhiteSpace(assetsRelativePath) || string.IsNullOrWhiteSpace(fullPath))
            {
                McpLog.Warn("[ManageScene] ScheduleAssetImportWhenFileExists: invalid paths provided, skipping import scheduling.");
                return;
            }

            double start = EditorApplication.timeSinceStartup;
            int failureCount = 0;
            bool hasSeenFile = false;
            const int maxLoggedFailures = 3;
            EditorApplication.CallbackFunction tick = null;
            tick = () =>
            {
                try
                {
                    if (File.Exists(fullPath))
                    {
                        hasSeenFile = true;
                        AssetDatabase.ImportAsset(assetsRelativePath, ImportAssetOptions.ForceSynchronousImport);
                        McpLog.Debug($"[ManageScene] Imported asset at '{assetsRelativePath}'.");
                        EditorApplication.update -= tick;
                        return;
                    }
                }
                catch (Exception e)
                {
                    failureCount++;
                    if (failureCount <= maxLoggedFailures)
                    {
                        McpLog.Warn($"[ManageScene] Exception while importing asset '{assetsRelativePath}' from '{fullPath}' (attempt {failureCount}): {e}");
                    }
                }

                if (EditorApplication.timeSinceStartup - start > timeoutSeconds)
                {
                    if (!hasSeenFile)
                        McpLog.Warn(
                            $"[ManageScene] Timed out waiting for file '{fullPath}' (asset: '{assetsRelativePath}') after {timeoutSeconds:F1} seconds. The asset was not imported."
                        );
                    else
                        McpLog.Warn(
                            $"[ManageScene] Timed out importing asset '{assetsRelativePath}' from '{fullPath}' after {timeoutSeconds:F1} seconds. The file existed but the asset was not imported."
                        );
                    EditorApplication.update -= tick;
                }
            };

            EditorApplication.update += tick;
        }

        // ── Path helpers ───────────────────────────────────────────────────

        private static string GetProjectRoot()
        {
            return Application.dataPath.Substring(0, Application.dataPath.Length - "Assets".Length);
        }

        /// <summary>
        /// True when the path already carries a project root folder that Unity's asset APIs
        /// understand, so it must not be re-rooted under Assets/.
        /// </summary>
        internal static bool IsProjectRooted(string path)
        {
            if (string.IsNullOrEmpty(path))
                return false;
            string normalized = AssetPathUtility.NormalizeSeparators(path);
            return normalized.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Checks contained scene paths before any lookup. Unity resolves registered Packages
        /// paths, including PackageCache and local packages; Assets also permits a disk check
        /// for scenes written before an AssetDatabase refresh.
        /// </summary>
        internal static bool SceneAssetExists(string projectRelativePath)
        {
            if (string.IsNullOrEmpty(projectRelativePath))
                return false;
            try
            {
                projectRelativePath = GetContainedScenePath(projectRelativePath, false);
                if (AssetDatabase.LoadAssetAtPath<SceneAsset>(projectRelativePath) != null)
                    return true;
                // Registered package scenes are resolved by Unity, including PackageCache and
                // local packages. Never turn a virtual package path into a raw filesystem read.
                if (projectRelativePath.StartsWith("Packages/", StringComparison.Ordinal))
                    return false;
                return File.Exists(AssetPathUtility.GetFullAssetPath(projectRelativePath));
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string GetContainedScenePath(string path, bool forWrite)
        {
            string normalized = AssetPathUtility.NormalizeSeparators(path);
            if (string.IsNullOrWhiteSpace(normalized) || normalized.StartsWith("/", StringComparison.Ordinal) || normalized.IndexOf(':') >= 0)
                throw new ArgumentException("A project-relative scene path is required.");
            normalized = normalized.TrimEnd('/');
            if (!normalized.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase) && !normalized.Equals("Packages", StringComparison.OrdinalIgnoreCase))
                return AssetPathUtility.GetContainedAssetPath(normalized);
            if (forWrite)
                throw new ArgumentException("Package scenes are read-only; save scenes under Assets.");
            return AssetPathUtility.GetAssetReferencePath(normalized, allowPackages: true);
        }

        // ── Multi-scene editing ────────────────────────────────────────────

        private static int CountLoadedScenes()
        {
            int count = 0;
            for (int i = 0; i < SceneManager.sceneCount; i++)
                if (SceneManager.GetSceneAt(i).isLoaded)
                    count++;
            return count;
        }

        private static object LoadSceneAdditive(string scenePath, JObject observation = null)
        {
            if (!SceneAssetExists(scenePath))
                return new ErrorResponse($"Scene not found: '{scenePath}'");

            var existing = SceneManager.GetSceneByPath(scenePath);
            if (existing.IsValid() && existing.isLoaded)
                return new ErrorResponse($"Scene '{existing.name}' is already loaded.");

            var scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Additive);
            return SceneReceipt(
                new SuccessResponse(
                    $"Opened '{scene.name}' additively.",
                    new
                    {
                        sceneName = scene.name,
                        scenePath = scene.path,
                        loadedSceneCount = CountLoadedScenes(),
                    }
                ),
                scene,
                observation
            );
        }

        private static object SceneReceipt(SuccessResponse response, Scene scene, JObject parameters)
        {
            var data = JObject.FromObject(response.Data);
            try
            {
                data["scene_state"] = new JObject
                {
                    ["scene_handle"] = SceneValidation.SceneHandle(scene),
                    ["path"] = scene.path,
                    ["loaded"] = scene.isLoaded,
                    ["dirty"] = scene.isDirty,
                    ["active"] = SceneManager.GetActiveScene() == scene,
                };
                if ((bool?)parameters?["verify"] == true)
                {
                    object observation = SceneValidation.Handle(
                        new JObject
                        {
                            ["scene_handle"] = SceneValidation.SceneHandle(scene),
                            ["max_objects"] = 100,
                            ["max_milliseconds"] = 10,
                        },
                        CancellationToken.None
                    );
                    JObject result = JObject.FromObject(observation);
                    var observed = result["data"] as JObject;
                    data["verification"] =
                        observed == null
                            ? PostEditVerification.Unavailable("affected_scene_validation", "validation_unavailable")
                            : PostEditVerification.Summary(
                                "affected_scene_validation; one100_object_10ms_slice",
                                observed,
                                observed["issues"] as JArray,
                                (bool?)observed["scanComplete"] == true
                            );
                }
            }
            catch (Exception)
            {
                data["verification"] = PostEditVerification.Unavailable("affected_scene_validation", "scene_state_changed_after_operation");
            }
            return new SuccessResponse(response.Message, data);
        }

        private static object CloseScene(SceneCommand cmd, Scene scene)
        {
            if (scene.isLoaded && CountLoadedScenes() <= 1)
                return new ErrorResponse("Cannot close the last loaded scene.");

            if (scene.isDirty)
                return new ErrorResponse($"Scene '{scene.name}' has unsaved changes. Save first or data will be lost.");

            string capturedName = scene.name;
            string capturedPath = scene.path;
            bool remove = cmd.removeScene ?? false;
            bool closed = EditorSceneManager.CloseScene(scene, remove);
            string verb = remove ? "Removed" : "Unloaded";
            if (!closed)
                return new ErrorResponse($"Failed to {verb.ToLowerInvariant()} scene '{capturedName}'.");
            return new SuccessResponse(
                $"{verb} scene '{capturedName}'.",
                new
                {
                    sceneName = capturedName,
                    scenePath = capturedPath,
                    removed = remove,
                    loadedSceneCount = CountLoadedScenes(),
                }
            );
        }

        // An additive Editor operation can select its result before we ask.
        // Unity can return false on the redundant call even though it is active.
        private static bool EnsureActiveScene(Scene scene)
        {
            if (!scene.IsValid() || !scene.isLoaded)
                return false;
            if (SceneManager.GetActiveScene() != scene)
                SceneManager.SetActiveScene(scene);
            return SceneManager.GetActiveScene() == scene;
        }

        private static object SetActiveScene(Scene scene)
        {
            if (!scene.isLoaded)
                return new ErrorResponse($"Scene '{scene.name}' is not loaded. Open it first.");

            string capturedName = scene.name;
            if (!EnsureActiveScene(scene))
                return new ErrorResponse($"Failed to set '{capturedName}' as the active scene.");
            return new SuccessResponse($"Set '{capturedName}' as the active scene.", new { sceneName = capturedName, scenePath = scene.path });
        }

        private static object GetLoadedScenes()
        {
            var activeScene = SceneManager.GetActiveScene();
            var scenes = new List<object>();
            int loadedSceneCount = 0;
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var s = SceneManager.GetSceneAt(i);
                bool isLoaded = s.isLoaded;
                if (isLoaded)
                    loadedSceneCount++;
                scenes.Add(
                    new
                    {
                        name = s.name,
                        path = s.path,
                        scene_handle = isLoaded ? SceneValidation.SceneHandle(s) : null,
                        buildIndex = s.buildIndex,
                        isLoaded = isLoaded,
                        isDirty = s.isDirty,
                        isActive = s == activeScene,
                        rootCount = isLoaded ? s.rootCount : 0,
                    }
                );
            }
            return new SuccessResponse($"{loadedSceneCount} scene(s) loaded.", new { scenes });
        }

        private static object MoveToScene(SceneCommand cmd, Scene targetScene)
        {
            if (cmd.target == null || cmd.target.Type == JTokenType.Null || string.IsNullOrEmpty(cmd.target.ToString()))
                return new ErrorResponse("'target' (GameObject name/path/instanceID) is required for move_to_scene.");
            if (cmd.target.Type != JTokenType.String && cmd.target.Type != JTokenType.Integer)
                return new ErrorResponse("'target' must be a GameObject name/path or integer instance ID.");

            var go = ResolveMoveSource(cmd.target, out bool ambiguous);
            if (ambiguous)
                return new ErrorResponse("Target matches multiple GameObjects in loaded scenes. Use an instance ID.");
            if (go == null)
                return new ErrorResponse("GameObject not found in a loaded scene.");
            if (go.transform.parent != null)
                return new ErrorResponse($"'{go.name}' is not a root GameObject. Only root objects can be moved between scenes.");

            if (!targetScene.isLoaded)
                return new ErrorResponse($"Target scene '{targetScene.name}' is not loaded.");

            var sourceScene = go.scene;
            int instanceId = go.GetInstanceIDCompat();
            if (Application.isPlaying)
                SceneManager.MoveGameObjectToScene(go, targetScene);
            else
                Undo.MoveGameObjectToScene(go, targetScene, $"Move '{go.name}' to scene '{targetScene.name}'");
            return new SuccessResponse(
                $"Moved '{go.name}' to scene '{targetScene.name}'.",
                new
                {
                    sceneName = targetScene.name,
                    scenePath = targetScene.path,
                    instanceID = instanceId,
                    sourceSceneName = sourceScene.name,
                    sourceScenePath = sourceScene.path,
                    sourceSceneHandle = sourceScene.handle,
                }
            );
        }

        private static GameObject ResolveMoveSource(JToken targetToken, out bool ambiguous)
        {
            ambiguous = false;
            string target = targetToken.ToString();
            if (targetToken.Type == JTokenType.Integer)
            {
                if (!int.TryParse(target, out int exactId))
                    return null;
                var exact = ResolveMoveSourceById(exactId);
                return exact != null && exact.scene.IsValid() && exact.scene.isLoaded ? exact : null;
            }
            if (int.TryParse(target, out int id))
            {
                var byId = ResolveMoveSourceById(id);
                if (byId != null)
                    return byId.scene.IsValid() && byId.scene.isLoaded ? byId : null;
            }

            GameObject match = null;
            bool isPath = target.Contains("/");
            var pending = new Stack<Transform>();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded)
                    continue;
                foreach (var root in scene.GetRootGameObjects())
                    pending.Push(root.transform);
                while (pending.Count > 0)
                {
                    var current = pending.Pop();
                    var candidate = current.gameObject;
                    if (isPath ? GameObjectLookup.MatchesPath(candidate, target) : candidate.name == target)
                    {
                        if (match != null)
                        {
                            ambiguous = true;
                            return null;
                        }
                        match = candidate;
                    }
                    foreach (Transform child in current)
                        pending.Push(child);
                }
            }
            return match;
        }

        private static GameObject ResolveMoveSourceById(int id)
        {
            var obj = GameObjectLookup.ResolveInstanceID(id);
            if (obj is GameObject gameObject && gameObject != null)
                return gameObject;
            if (obj is Component component && component != null)
                return component.gameObject;
            return null;
        }

        // ModifyBuildSettings removed — use manage_build(action="scenes") instead.

        // ── Scene templates ────────────────────────────────────────────────

        private static object CreateSceneFromTemplate(string fullPath, string relativePath, string template)
        {
            NewSceneSetup setup;
            switch (template)
            {
                case "empty":
                    setup = NewSceneSetup.EmptyScene;
                    break;
                case "default":
                case "3d_basic":
                case "2d_basic":
                    setup = NewSceneSetup.DefaultGameObjects;
                    break;
                default:
                    return new ErrorResponse($"Unknown template: '{template}'. Valid: empty, default, 3d_basic, 2d_basic.");
            }

            if (!string.IsNullOrEmpty(fullPath) && File.Exists(fullPath))
                return new ErrorResponse($"Scene already exists at '{relativePath}'. Delete it first or use a different name.");

            using var folders = new AssetFolderScope();
            if (!string.IsNullOrEmpty(fullPath) && !string.IsNullOrEmpty(relativePath))
                folders.EnsureParentDirectory(relativePath);
            var response = CreateAndReplaceScene(setup, relativePath, template);
            if (response is ErrorResponse)
                return response;
            folders.Complete();
            return response;
        }

        // ── Scene validation ───────────────────────────────────────────────

        private static object GetActiveSceneInfo()
        {
            try
            {
                try
                {
                    McpLog.Info("[ManageScene] get_active: querying EditorSceneManager.GetActiveScene", always: false);
                }
                catch { }
                Scene activeScene = EditorSceneManager.GetActiveScene();
                try
                {
                    McpLog.Info(
                        $"[ManageScene] get_active: got scene valid={activeScene.IsValid()} loaded={activeScene.isLoaded} name='{activeScene.name}'",
                        always: false
                    );
                }
                catch { }
                if (!activeScene.IsValid())
                {
                    return new ErrorResponse("No active scene found.");
                }

                var sceneInfo = new
                {
                    name = activeScene.name,
                    path = activeScene.path,
                    buildIndex = activeScene.buildIndex, // -1 if not in build settings
                    isDirty = activeScene.isDirty,
                    isLoaded = activeScene.isLoaded,
                    rootCount = activeScene.rootCount,
                };

                return new SuccessResponse("Retrieved active scene information.", sceneInfo);
            }
            catch (Exception e)
            {
                try
                {
                    McpLog.Error($"[ManageScene] get_active: exception {e.Message}");
                }
                catch { }
                return new ErrorResponse($"Error getting active scene info: {e.Message}");
            }
        }

        private static object GetBuildSettingsScenes()
        {
            try
            {
                var scenes = new List<object>();
                var buildScenes = EditorBuildSettings.scenes;
                int buildIndex = 0;
                for (int i = 0; i < buildScenes.Length; i++)
                {
                    var scene = buildScenes[i];
                    scenes.Add(
                        new
                        {
                            path = scene.path,
                            guid = scene.guid.ToString(),
                            enabled = scene.enabled,
                            buildIndex = scene.enabled ? buildIndex++ : -1,
                        }
                    );
                }
                return new SuccessResponse("Retrieved scenes from Build Settings.", scenes);
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Error getting scenes from Build Settings: {e.Message}");
            }
        }

        private static object GetSceneHierarchyPaged(SceneCommand cmd)
        {
            try
            {
                // Check Prefab Stage first
                var prefabStage = PrefabStageUtility.GetCurrentPrefabStage();
                Scene activeScene;

                if (prefabStage != null)
                {
                    activeScene = prefabStage.scene;
                    try
                    {
                        McpLog.Info("[ManageScene] get_hierarchy: using Prefab Stage scene", always: false);
                    }
                    catch { }
                }
                else
                {
                    try
                    {
                        McpLog.Info("[ManageScene] get_hierarchy: querying EditorSceneManager.GetActiveScene", always: false);
                    }
                    catch { }
                    activeScene = EditorSceneManager.GetActiveScene();
                }

                try
                {
                    McpLog.Info(
                        $"[ManageScene] get_hierarchy: got scene valid={activeScene.IsValid()} loaded={activeScene.isLoaded} name='{activeScene.name}'",
                        always: false
                    );
                }
                catch { }
                if (!activeScene.IsValid() || !activeScene.isLoaded)
                {
                    return new ErrorResponse("No valid and loaded scene is active to get hierarchy from.");
                }

                // Defaults tuned for safety; callers can override but we clamp to sane maxes.
                // NOTE: pageSize is "items per page", not "number of pages".
                // Keep this conservative to reduce peak response sizes when callers omit page_size.
                int resolvedPageSize = Mathf.Clamp(cmd.pageSize ?? 50, 1, 500);
                int resolvedCursor = Mathf.Max(0, cmd.cursor ?? 0);
                int resolvedMaxNodes = Mathf.Clamp(cmd.maxNodes ?? 1000, 1, 5000);
                int effectiveTake = Mathf.Min(resolvedPageSize, resolvedMaxNodes);
                int resolvedMaxChildrenPerNode = Mathf.Clamp(cmd.maxChildrenPerNode ?? 200, 0, 2000);
                bool includeTransform = cmd.includeTransform ?? false;

                // NOTE: maxDepth is accepted for forward-compatibility, but current paging mode
                // returns a single level (roots or direct children). This keeps payloads bounded.

                List<GameObject> nodes = null;
                Transform parentTransform = null;
                string scope;

                GameObject parentGo = ResolveGameObject(cmd.parent, activeScene);
                if (cmd.parent == null || cmd.parent.Type == JTokenType.Null)
                {
                    try
                    {
                        McpLog.Info("[ManageScene] get_hierarchy: listing root objects (paged summary)", always: false);
                    }
                    catch { }
                    nodes = new List<GameObject>(activeScene.rootCount + 1);
                    activeScene.GetRootGameObjects(nodes);
                    nodes.RemoveAll(go => go == null);
                    scope = "roots";
                }
                else
                {
                    if (parentGo == null)
                    {
                        return new ErrorResponse($"Parent GameObject ('{cmd.parent}') not found.");
                    }
                    if (!parentGo.scene.IsValid() || !parentGo.scene.isLoaded)
                        return new ErrorResponse($"Parent GameObject ('{cmd.parent}') does not belong to a loaded scene.");
                    try
                    {
                        McpLog.Info($"[ManageScene] get_hierarchy: listing children of '{parentGo.name}' (paged summary)", always: false);
                    }
                    catch { }
                    parentTransform = parentGo.transform;
                    scope = "children";
                }

                int total = parentTransform != null ? parentTransform.childCount : nodes.Count;
                if (resolvedCursor > total)
                    resolvedCursor = total;
                int end = resolvedCursor + Mathf.Min(effectiveTake, total - resolvedCursor);

                var items = new List<object>(Mathf.Max(0, end - resolvedCursor));
                var componentScratch = new List<Component>(8);
                for (int i = resolvedCursor; i < end; i++)
                {
                    var go = parentTransform != null ? parentTransform.GetChild(i).gameObject : nodes[i];
                    if (go == null)
                        continue;
                    items.Add(BuildGameObjectSummary(go, includeTransform, resolvedMaxChildrenPerNode, componentScratch));
                }

                bool truncated = end < total;
                string nextCursor = truncated ? end.ToString() : null;

                Scene scene = parentTransform != null ? parentGo.scene : activeScene;
                var payload = new
                {
                    scope = scope,
                    sceneName = scene.name,
                    scenePath = scene.path,
                    scene_handle = SceneValidation.SceneHandle(scene),
                    cursor = resolvedCursor,
                    pageSize = effectiveTake,
                    next_cursor = nextCursor,
                    truncated = truncated,
                    total = total,
                    items = items,
                };

                var resp = new SuccessResponse($"Retrieved hierarchy page for scene '{scene.name}'.", payload);
                try
                {
                    McpLog.Info("[ManageScene] get_hierarchy: success", always: false);
                }
                catch { }
                return resp;
            }
            catch (Exception e)
            {
                try
                {
                    McpLog.Error($"[ManageScene] get_hierarchy: exception {e.Message}");
                }
                catch { }
                return new ErrorResponse($"Error getting scene hierarchy: {e.Message}");
            }
        }

        private static GameObject ResolveGameObject(JToken targetToken, Scene activeScene)
        {
            if (targetToken == null || targetToken.Type == JTokenType.Null)
                return null;

            try
            {
                if (targetToken.Type == JTokenType.Integer || int.TryParse(targetToken.ToString(), out _))
                {
                    if (int.TryParse(targetToken.ToString(), out int id))
                    {
                        var obj = GameObjectLookup.ResolveInstanceID(id);
                        if (obj is GameObject go)
                            return go;
                        if (obj is Component c)
                            return c.gameObject;
                    }
                }
            }
            catch { }

            string s = targetToken.ToString();
            if (string.IsNullOrEmpty(s))
                return null;

            // Path-based find (e.g., "Root/Child/GrandChild")
            if (s.Contains("/"))
            {
                try
                {
                    var ids = GameObjectLookup.SearchGameObjects("by_path", s, includeInactive: true, maxResults: 1);
                    if (ids.Count > 0)
                    {
                        var byPath = GameObjectLookup.FindById(ids[0]);
                        if (byPath != null)
                            return byPath;
                    }
                }
                catch { }
            }

            // Name-based find (first match, includes inactive)
            try
            {
                var all = activeScene.GetRootGameObjects();
                foreach (var root in all)
                {
                    if (root == null)
                        continue;
                    if (root.name == s)
                        return root;
                    var trs = root.GetComponentsInChildren<Transform>(includeInactive: true);
                    foreach (var t in trs)
                    {
                        if (t == null)
                            continue;
                        var candidate = t.gameObject;
                        if (candidate != null && candidate.name == s)
                            return candidate;
                    }
                }
            }
            catch { }

            return null;
        }

        private static object BuildGameObjectSummary(GameObject go, bool includeTransform, int maxChildrenPerNode, List<Component> componentScratch)
        {
            if (go == null)
                return null;

            int childCount = 0;
            try
            {
                childCount = go.transform != null ? go.transform.childCount : 0;
            }
            catch { }
            bool childrenTruncated = childCount > 0; // We do not inline children in summary mode.

            // Reuse only page-scoped scratch; returned names remain detached scalar data.
            List<string> componentTypes = null;
            try
            {
                go.GetComponents(componentScratch);
                componentTypes = new List<string>(componentScratch.Count);
                foreach (var component in componentScratch)
                    if (component != null)
                        componentTypes.Add(component.GetType().Name);
            }
            catch (Exception ex)
            {
                McpLog.Debug($"[ManageScene] Failed to enumerate components for '{go.name}': {ex.Message}");
            }
            finally
            {
                componentScratch.Clear();
            }
            componentTypes ??= new List<string>();

            var d = new Dictionary<string, object>(14)
            {
                { "name", go.name },
                { "instanceID", go.GetInstanceIDCompat() },
                { "activeSelf", go.activeSelf },
                { "activeInHierarchy", go.activeInHierarchy },
                { "tag", go.tag },
                { "layer", go.layer },
                { "isStatic", GameObjectUtility.GetStaticEditorFlags(go) != 0 },
                { "path", GetGameObjectPath(go) },
                { "childCount", childCount },
                { "childrenTruncated", childrenTruncated },
                { "childrenCursor", childCount > 0 ? "0" : null },
                { "childrenPageSizeDefault", maxChildrenPerNode },
                { "componentTypes", componentTypes },
            };

            if (includeTransform && go.transform != null)
            {
                var t = go.transform;
                var position = t.localPosition;
                var rotation = t.localRotation.eulerAngles;
                var scale = t.localScale;
                d["transform"] = new
                {
                    position = new[] { position.x, position.y, position.z },
                    rotation = new[] { rotation.x, rotation.y, rotation.z },
                    scale = new[] { scale.x, scale.y, scale.z },
                };
            }

            return d;
        }

        private static string GetGameObjectPath(GameObject go)
        {
            if (go == null)
                return string.Empty;
            try
            {
                var names = new Stack<string>();
                Transform t = go.transform;
                while (t != null)
                {
                    names.Push(t.name);
                    t = t.parent;
                }
                return string.Join("/", names);
            }
            catch
            {
                return go.name;
            }
        }
    }
}

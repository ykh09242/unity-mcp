using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Tools.Build;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.Build;

namespace MCPForUnity.Editor.Tools
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    [McpForUnityTool(
        "manage_build",
        AutoRegister = false,
        RequiresExplicitConsent = true,
        Group = "core",
        RequiresPolling = true,
        PollAction = "status",
        MaxPollSeconds = 600
    )]
    public static class ManageBuild
    {
        private static readonly string[] ValidActions =
        {
            "build",
            "plan",
            "build_from_plan",
            "status",
            "platform",
            "settings",
            "scenes",
            "profiles",
            "batch",
            "cancel",
            "clean_output",
            "report_history",
            "report",
            "compare_reports",
        };

        internal static string GuardError(JObject request, string action)
        {
            if ((action is "build" or "batch" or "build_from_plan") && request["buildId"] != null)
                return "Use build_id for a build start.";
            if (action == "status" && ToolParams.StatusJobIdError(request) is string invalid)
                return invalid;
            foreach (
                var (field, alias, allowed) in new[]
                {
                    ("dry_run", "dryRun", "clean_output"),
                    ("expected_plan_sha256", "expectedPlanSha256", "build_from_plan"),
                }
            )
            {
                var first = request[field];
                var second = request[alias];
                if (first != null && second != null && !JToken.DeepEquals(first, second))
                    return $"Conflicting aliases for {field}.";
                var value = first ?? second;
                if (value != null && value.Type != JTokenType.Null && action != allowed)
                    return $"{field} is supported only for {allowed}.";
            }
            return null;
        }

        public static object HandleCommand(JObject @params) => Handle(@params, CancellationToken.None, false).GetAwaiter().GetResult();

        public static Task<object> HandleCommand(JObject @params, CancellationToken cancellationToken) => Handle(@params, cancellationToken, true);

        private static async Task<object> Handle(JObject @params, CancellationToken cancellationToken, bool cooperative)
        {
            if (@params == null)
                return new ErrorResponse("Parameters cannot be null.");

            var p = new ToolParams(@params);
            var actionResult = p.GetRequired("action");
            if (!actionResult.IsSuccess)
                return new ErrorResponse(actionResult.ErrorMessage);

            string action = actionResult.Value.ToLowerInvariant();

            if (!ValidActions.Contains(action))
                return new ErrorResponse($"Unknown action '{action}'. Valid actions: {string.Join(", ", ValidActions)}");
            if (action == "platform" && p.RefuseIgnored(action, "scripting_backend", "development") is ErrorResponse ignoredPlatform)
                return ignoredPlatform;
            if (action == "profiles" && string.IsNullOrWhiteSpace(p.Get("profile")) && p.RefuseIgnored(action, "activate") is ErrorResponse ignoredActivate)
                return ignoredActivate;
            if (GuardError(@params, action) is string error)
                return new ErrorResponse(error);
            if (@params.Property("dryRun") != null || @params.Property("expectedPlanSha256") != null)
            {
                @params = (JObject)@params.DeepClone();
                GameObjects.ManageGameObject.ResolveParameterAlias(@params, "dry_run", "dryRun");
                GameObjects.ManageGameObject.ResolveParameterAlias(@params, "expected_plan_sha256", "expectedPlanSha256");
                p = new ToolParams(@params);
            }

            if (BuildReportStore.IsAction(action))
                return BuildReportStore.Handle(@params);
            if (BuildReportStore.HasOptions(@params))
                return new ErrorResponse("invalid_build_report_request");

            try
            {
                string buildId = null;
                string requestHash = null;
                if ((action == "build" || action == "batch" || action == "build_from_plan") && @params.TryGetValue("build_id", out var idToken))
                {
                    buildId = idToken.Type == JTokenType.String ? (string)idToken : null;
                    string prefix = action == "batch" ? "batch-" : "build-";
                    if (
                        buildId == null
                        || buildId.Length != prefix.Length + 32
                        || !buildId.StartsWith(prefix, StringComparison.Ordinal)
                        || !Guid.TryParseExact(buildId.Substring(prefix.Length), "N", out var guid)
                        || buildId != prefix + guid.ToString("N")
                    )
                        return new ErrorResponse("Invalid build_id for this start action.");
                    var command = new JObject(@params.Properties().Where(prop => prop.Name != "build_id").OrderBy(prop => prop.Name, StringComparer.Ordinal));
                    command["action"] = action;
                    requestHash = BuildQueueJournal.Hash(command.ToString(Newtonsoft.Json.Formatting.None));
                    if (BuildQueueCheckpoint.IsStartReplay(buildId, requestHash))
                        return HandleStatus(new ToolParams(new JObject { ["job_id"] = buildId }));
                }
                if (BuildOutputCleaner.Busy && action is "build" or "build_from_plan" or "batch" or "platform" or "clean_output")
                    return new ErrorResponse("Build-output cleanup is in progress.");
                switch (action)
                {
                    case "plan":
                        return HandleBuildPlan(@params, apply: false);
                    case "build_from_plan":
                        return HandleBuildPlan(@params, apply: true, buildId, requestHash);
                    case "build":
                        return HandleBuild(p, buildId, requestHash);
                    case "status":
                        return HandleStatus(p);
                    case "platform":
                        return HandlePlatform(p);
                    case "settings":
                        return HandleSettings(p);
                    case "scenes":
                        return HandleScenes(p);
                    case "profiles":
                        return HandleProfiles(p);
                    case "batch":
                        return HandleBatch(p, buildId, requestHash);
                    case "cancel":
                        return HandleCancel(p);
                    case "clean_output":
                        var dryRunToken = p.GetRaw("dry_run");
                        if (dryRunToken != null && dryRunToken.Type != JTokenType.Null && dryRunToken.Type != JTokenType.Boolean)
                            return new ErrorResponse("'dry_run' must be a boolean.");
                        return await BuildOutputCleaner.CleanAsync(
                            System.IO.Path.GetFullPath(System.IO.Path.Combine(UnityEngine.Application.dataPath, "..")),
                            p.Get("output_path"),
                            p.GetBool("dry_run", true),
                            () => BuildPipeline.isBuildingPlayer || BuildJobStore.ActiveJobId != null,
                            cancellationToken,
                            cooperative
                        );
                    default:
                        return new ErrorResponse($"Unknown action: '{action}'");
                }
            }
            catch (Exception ex)
            {
                return new ErrorResponse(ex.Message, new { stackTrace = ex.StackTrace });
            }
        }

        // ── build ──────────────────────────────────────────────────────

        private static object HandleBuild(ToolParams p, string buildId, string requestHash)
        {
            if (BuildPipeline.isBuildingPlayer)
                return new ErrorResponse("A build is already in progress.");
            if (p.GetStringArray("profiles", strict: true)?.Length > 0)
                return new ErrorResponse("Use 'profile' for a single build or 'batch' with 'profiles'.");
            if (p.GetStringArray("targets", strict: true)?.Length > 0 || p.Get("output_dir") != null)
                return new ErrorResponse("Use 'targets' and 'output_dir' only with a batch build.");

            string targetName = p.Get("target");
            if (!BuildTargetMapping.TryResolveBuildTarget(targetName, out var target))
                return new ErrorResponse(BuildTargetMapping.GetUnknownBuildTargetMessage(targetName));

            string profilePath = p.Get("profile");
            bool useProfile = !string.IsNullOrEmpty(profilePath);
            if (useProfile)
                BuildProfileApi.Installed.RequireBuild();
            var group = BuildTargetMapping.GetTargetGroup(target);
            int subtarget = ReadSubtarget(p);
            if (!useProfile)
                BuildTargetMapping.ValidateBuildSubtarget(target, subtarget);
            if (!useProfile && !BuildPipeline.IsBuildTargetSupported(group, target))
                return new ErrorResponse($"Platform '{target}' is not installed. Install it via Unity Hub.");

            string outputPath = p.Get("output_path") ?? (useProfile ? null : BuildTargetMapping.GetDefaultOutputPath(target, PlayerSettings.productName));
            string[] scenes = ReadBuildScenes(p);
            bool development = p.GetBool("development");
            var buildOptions = BuildRunner.ParseBuildOptions(ReadBuildOptionNames(p.GetRaw("options")), development);
            string scriptingBackend = p.Get("scripting_backend");
            if (outputPath != null)
                BuildRunner.ValidateOutputPath(outputPath);
            BuildRunner.ValidateScenePaths(scenes);

            // Validate first; apply this persistent setting only after build preparation succeeds.
            ScriptingImplementation? scriptingImplementation = null;
            if (!string.IsNullOrEmpty(scriptingBackend))
            {
                string backendLower = scriptingBackend.ToLowerInvariant();
                if (backendLower != "il2cpp" && backendLower != "mono")
                    return new ErrorResponse($"Unknown scripting_backend '{scriptingBackend}'. Valid: mono, il2cpp");
                scriptingImplementation = backendLower == "il2cpp" ? ScriptingImplementation.IL2CPP : ScriptingImplementation.Mono2x;
            }

            if (useProfile)
                return HandleProfileBuild(p, profilePath, outputPath, buildOptions, scriptingImplementation, buildId, requestHash);

            var options = BuildRunner.CreateBuildOptions(target, outputPath, scenes, buildOptions, subtarget);

            var job = new BuildJob(buildId ?? BuildJobStore.CreateJobId(), target, outputPath) { RequestHash = requestHash };
            return BuildRunner.SchedulePreparedBuild(job, options, scriptingImplementation);
        }

        internal static Func<BuildJob, BuildPlayerOptions, ScriptingImplementation?, JObject, BuildPlan, object> SchedulePlan = (
            job,
            options,
            backend,
            request,
            plan
        ) => BuildRunner.SchedulePreparedBuild(job, options, backend, request, plan);

        private static object HandleBuildPlan(JObject request, bool apply, string buildId = null, string requestHash = null)
        {
            var p = new ToolParams(request);
            string expected = p.Get("expected_plan_sha256");
            if (apply && (p.GetRaw("expected_plan_sha256")?.Type != JTokenType.String || !BuildPlan.IsExpectedHash(expected)))
                return new ErrorResponse(
                    "build_plan_hash_invalid",
                    new { message = "expected_plan_sha256 must be exactly 64 hexadecimal characters. Request a fresh plan." }
                );
            if (!apply && p.GetRaw("expected_plan_sha256") != null)
                return new ErrorResponse("build_plan_scope_unsupported", new { message = "expected_plan_sha256 is supported only for build_from_plan." });
            try
            {
                // Retain no caller-owned token/array references across the next-update boundary.
                var detached = (JObject)request.DeepClone();
                detached.Remove("build_id");
                BuildPlan plan = BuildPlan.Capture(detached);
                if (!apply)
                    return new SuccessResponse("Build plan observed. No settings or build effects were applied.", plan.ToData());
                if (!string.Equals(expected, plan.Sha256, StringComparison.OrdinalIgnoreCase))
                    return new ErrorResponse(
                        "build_plan_stale",
                        new { message = "Build observations differ from the expected plan. Request a fresh plan before applying." }
                    );
                BuildPlayerOptions options = plan.CopyOptions();
                var job = new BuildJob(buildId ?? BuildJobStore.CreateJobId(), options.target, options.locationPathName) { RequestHash = requestHash };
                return SchedulePlan(job, options, plan.RequestedBackend, detached, plan);
            }
            catch (BuildPlanException error)
            {
                return new ErrorResponse(error.Code, error.ToData());
            }
        }

        internal static int ReadSubtarget(ToolParams p)
        {
            var token = p.GetRaw("subtarget");
            if (token == null || token.Type == JTokenType.Null)
                return BuildTargetMapping.ResolveSubtarget(null);
            if (token.Type != JTokenType.String)
                throw new ArgumentException("'subtarget' must be player or server.");
            return BuildTargetMapping.ResolveSubtarget(token.Value<string>());
        }

        internal static string[] ReadBuildOptionNames(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null)
                return null;
            JArray array;
            try
            {
                if (token.Type == JTokenType.String)
                {
                    string value = token.Value<string>();
                    string trimmed = value.Trim();
                    if (!trimmed.StartsWith("[", StringComparison.Ordinal) || !trimmed.EndsWith("]", StringComparison.Ordinal))
                        return new[] { value };
                    array = JArray.Parse(trimmed);
                }
                else if (token is JArray values)
                {
                    array = values;
                    // Preserve exactly the single wrapper forms accepted by ToolParams.
                    if (array.Count == 1 && array[0] is JArray nested)
                        array = nested;
                    else if (array.Count == 1 && array[0].Type == JTokenType.String)
                    {
                        string inner = array[0].Value<string>().Trim();
                        if (inner.StartsWith("[", StringComparison.Ordinal) && inner.EndsWith("]", StringComparison.Ordinal))
                            array = JArray.Parse(inner);
                    }
                }
                else
                    throw new ArgumentException("'options' must be a string or an array of BuildOptions names.");
            }
            catch (Newtonsoft.Json.JsonException ex)
            {
                throw new ArgumentException("'options' must contain supported BuildOptions names.", ex);
            }
            if (array.Any(item => item.Type != JTokenType.String))
                throw new ArgumentException("'options' must contain only BuildOptions names as strings.");
            return array.Select(item => item.Value<string>()).ToArray();
        }

        private static string[] ReadBuildScenes(ToolParams p)
        {
            var raw = p.GetRaw("scenes");
            if (raw == null || raw.Type == JTokenType.Null)
                return null;
            ValidateSceneArgument(raw);
            return p.GetStringArray("scenes", strict: true) ?? Array.Empty<string>();
        }

        internal static void ValidateSceneArgument(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null)
                return;
            if (token.Type == JTokenType.String)
            {
                string value = token.ToString().Trim();
                if (string.IsNullOrEmpty(value))
                    throw new ArgumentException("'scenes' must contain non-empty scene asset paths.");
                if (value.StartsWith("[", StringComparison.Ordinal) && value.EndsWith("]", StringComparison.Ordinal))
                {
                    try
                    {
                        ValidateSceneArgument(JArray.Parse(value));
                    }
                    catch (Newtonsoft.Json.JsonException ex)
                    {
                        throw new ArgumentException("'scenes' must contain scene asset paths.", ex);
                    }
                }
                return;
            }
            if (token is not JArray array)
                throw new ArgumentException("'scenes' must be an array of scene asset paths.");

            // Preserve the stringified/single nested array forms accepted by ToolParams.
            if (array.Count == 1 && (array[0].Type == JTokenType.String || array[0].Type == JTokenType.Array))
            {
                ValidateSceneArgument(array[0]);
                return;
            }
            foreach (JToken scene in array)
                if (scene.Type != JTokenType.String || string.IsNullOrWhiteSpace(scene.ToString()))
                    throw new ArgumentException("'scenes' must contain non-empty scene asset paths.");
        }

        private static object HandleProfileBuild(
            ToolParams p,
            string profilePath,
            string outputPath,
            BuildOptions buildOptions,
            ScriptingImplementation? scriptingImplementation,
            string buildId,
            string requestHash
        )
        {
            profilePath = AssetPathUtility.GetContainedAssetPath(profilePath);
            var profile = BuildProfileApi.Installed.Load(profilePath);
            if (profile == null)
                return new ErrorResponse($"Build profile not found at: {profilePath}");

            if (!TryGetProfileBuildTarget(profile, out var target, out var subtarget, out var targetError))
                return new ErrorResponse(targetError);
            if (p.Get("target") != null && BuildTargetMapping.TryResolveBuildTarget(p.Get("target"), out var requested) && requested != target)
                return new ErrorResponse($"Requested target '{requested}' conflicts with profile target '{target}'.");
            if (p.Get("subtarget") != null && (BuildTargetMapping.GetTargetGroup(target) != BuildTargetGroup.Standalone || ReadSubtarget(p) != (int)subtarget))
                return new ErrorResponse($"Requested subtarget conflicts with the build profile '{profilePath}'.");
            if (p.GetRaw("scenes") is JToken sceneToken && sceneToken.Type != JTokenType.Null)
                return new ErrorResponse("The build profile supplies its scenes. Omit 'scenes' or build without a profile.");
            var targetGroup = BuildPipeline.GetBuildTargetGroup(target);
            if (!BuildPipeline.IsBuildTargetSupported(targetGroup, target))
                return new ErrorResponse($"Platform '{target}' is not installed. Install it via Unity Hub.");
            outputPath ??= BuildTargetMapping.GetDefaultOutputPath(target, PlayerSettings.productName);
            BuildRunner.ValidateOutputPath(outputPath);

            var options = new BuildPlayerOptions
            {
                target = target,
                subtarget = (int)subtarget,
                locationPathName = outputPath,
                options = buildOptions,
            };

            var job = new BuildJob(buildId ?? BuildJobStore.CreateJobId(), target, outputPath) { RequestHash = requestHash };
            return BuildRunner.SchedulePreparedProfileBuild(job, profile, options, scriptingImplementation);
        }

        private static bool TryGetProfileBuildTarget(
            UnityEngine.Object profile,
            out BuildTarget target,
            out StandaloneBuildSubtarget subtarget,
            out string error
        )
        {
            // Unity 6 stores this target in the profile; its CLR getter is internal.
            using var serializedProfile = new SerializedObject(profile);
            using var targetProperty = serializedProfile.FindProperty("m_BuildTarget");
            target = targetProperty != null ? (BuildTarget)targetProperty.intValue : BuildTarget.NoTarget;
            using var subtargetProperty = serializedProfile.FindProperty("m_Subtarget");
            subtarget = subtargetProperty != null ? (StandaloneBuildSubtarget)subtargetProperty.intValue : StandaloneBuildSubtarget.Player;
            if (targetProperty == null || !Enum.IsDefined(typeof(BuildTarget), target) || BuildPipeline.GetBuildTargetGroup(target) == BuildTargetGroup.Unknown)
            {
                error = "Build profile does not contain a supported build target.";
                return false;
            }
            if (
                BuildPipeline.GetBuildTargetGroup(target) == BuildTargetGroup.Standalone
                && (subtargetProperty == null || !Enum.IsDefined(typeof(StandaloneBuildSubtarget), subtarget))
            )
            {
                error = "Build profile does not contain a supported standalone subtarget.";
                return false;
            }
            error = null;
            return true;
        }

        // ── status ─────────────────────────────────────────────────────

        private static object HandleStatus(ToolParams p)
        {
            string jobId = p.Get("job_id");
            if (string.IsNullOrEmpty(jobId))
                jobId = BuildJobStore.ActiveJobId;

            if (string.IsNullOrEmpty(jobId))
            {
                var last = BuildJobStore.LastCompletedJob;
                if (last != null)
                    return new SuccessResponse("Last completed build.", last.ToStatusResponse());

                var persisted = BuildReportStore.FindStatus();
                if (persisted != null)
                    return new SuccessResponse("Last retained completed build observation.", persisted);
                var latestReport = BuildReportStore.GetLatestReport?.Invoke();
                if (latestReport != null)
                {
                    var s = latestReport.summary;
                    return new SuccessResponse(
                        "Last build report from Unity.",
                        new
                        {
                            result = s.result.ToString().ToLowerInvariant(),
                            platform = s.platform.ToString(),
                            output_path = s.outputPath,
                            total_size_mb = Math.Round(s.totalSize / (1024.0 * 1024.0), 2),
                            duration_seconds = s.totalTime.TotalSeconds,
                            errors = s.totalErrors,
                            warnings = s.totalWarnings,
                        }
                    );
                }
                return new ErrorResponse("No build jobs found.");
            }

            // Check batch jobs first
            var batchJob = BuildJobStore.GetBatchJob(jobId);
            if (batchJob != null)
            {
                if (batchJob.State == BuildJobState.Building || batchJob.State == BuildJobState.Pending)
                    return new PendingResponse(
                        $"Batch {batchJob.State.ToString().ToLowerInvariant()}...",
                        pollIntervalSeconds: 10.0,
                        data: batchJob.ToStatusResponse()
                    );
                return new SuccessResponse($"Batch {batchJob.State}.", batchJob.ToStatusResponse());
            }

            var buildJob = BuildJobStore.GetBuildJob(jobId);
            if (buildJob == null)
            {
                var persisted = BuildReportStore.FindStatus(jobId);
                return persisted != null
                    ? new SuccessResponse("Retained completed build observation.", persisted)
                    : new ErrorResponse($"No job found with ID: {jobId}");
            }

            if (buildJob.State == BuildJobState.Building || buildJob.State == BuildJobState.Pending)
            {
                return new PendingResponse(
                    $"Build {buildJob.State.ToString().ToLowerInvariant()}...",
                    pollIntervalSeconds: 5.0,
                    data: buildJob.ToStatusResponse()
                );
            }

            return new SuccessResponse($"Build {buildJob.State}.", buildJob.ToStatusResponse());
        }

        // ── platform ───────────────────────────────────────────────────

        private static object HandlePlatform(ToolParams p)
        {
            int subtarget = ReadSubtarget(p);
            string targetName = p.Get("target");

            if (string.IsNullOrEmpty(targetName))
            {
                var active = EditorUserBuildSettings.activeBuildTarget;
                var activeGroup = BuildTargetMapping.GetTargetGroup(active);
                BuildTargetMapping.ValidateBuildSubtarget(active, subtarget);
                return new SuccessResponse(
                    "Current platform.",
                    new
                    {
                        target = active.ToString(),
                        target_group = activeGroup.ToString(),
                        subtarget = BuildTargetMapping.ActiveSubtarget.ToString(),
                    }
                );
            }

            // Switch platform
            if (!BuildTargetMapping.TryResolveBuildTarget(targetName, out var target))
                return new ErrorResponse(BuildTargetMapping.GetUnknownBuildTargetMessage(targetName));

            BuildTargetMapping.ValidateBuildSubtarget(target, subtarget);
            var group = BuildTargetMapping.GetTargetGroup(target);
            if (!BuildPipeline.IsBuildTargetSupported(group, target))
                return new ErrorResponse($"Platform '{target}' is not installed. Install it via Unity Hub.");

            var subtargetToken = p.GetRaw("subtarget");
            var previousSubtarget = EditorUserBuildSettings.standaloneBuildSubtarget;
            bool changeSubtarget =
                group == BuildTargetGroup.Standalone
                && subtargetToken != null
                && subtargetToken.Type != JTokenType.Null
                && previousSubtarget != (StandaloneBuildSubtarget)subtarget;
            if (EditorUserBuildSettings.activeBuildTarget == target && !changeSubtarget)
                return new SuccessResponse("Already on this platform.", new { target = target.ToString() });

            string previousTarget = EditorUserBuildSettings.activeBuildTarget.ToString();
            bool switched = false;
            try
            {
                // The public switch API reads the selected subtarget, including same-target changes.
                if (changeSubtarget)
                    EditorUserBuildSettings.standaloneBuildSubtarget = (StandaloneBuildSubtarget)subtarget;
                switched = EditorUserBuildSettings.SwitchActiveBuildTarget(group, target);
                if (!switched)
                    return new ErrorResponse($"Failed to switch to build platform '{target}'.");

                return new SuccessResponse(
                    $"Switched to {target}. Assets reimported for new platform.",
                    new { target = target.ToString(), previous = previousTarget }
                );
            }
            finally
            {
                if (!switched && changeSubtarget)
                    EditorUserBuildSettings.standaloneBuildSubtarget = previousSubtarget;
            }
        }

        // ── settings ───────────────────────────────────────────────────

        private static object HandleSettings(ToolParams p)
        {
            var propertyResult = p.GetRequired("property");
            if (!propertyResult.IsSuccess)
                return new ErrorResponse(propertyResult.ErrorMessage);

            string property = propertyResult.Value.ToLowerInvariant();
            string targetName = p.Get("target");
            string value = p.Get("value");

            // Resolve target
            string err = BuildTargetMapping.TryResolveNamedBuildTarget(targetName, ReadSubtarget(p), out var namedTarget);
            if (err != null)
                return new ErrorResponse(err);

            var valueToken = p.GetRaw("value");
            if (valueToken == null || valueToken.Type == JTokenType.Null)
            {
                // Read
                var result = BuildSettingsHelper.ReadProperty(property, namedTarget);
                if (result == null)
                    return new ErrorResponse($"Unknown property '{property}'. Valid: {string.Join(", ", BuildSettingsHelper.ValidProperties)}");
                return new SuccessResponse($"Read {property}.", result);
            }

            // Write
            string writeErr = BuildSettingsHelper.WriteProperty(property, value, namedTarget);
            if (writeErr != null)
                return new ErrorResponse(writeErr);
            return new SuccessResponse($"Set {property} = {value}.", BuildSettingsHelper.ReadProperty(property, namedTarget));
        }

        // ── scenes ─────────────────────────────────────────────────────

        private static object HandleScenes(ToolParams p)
        {
            var scenesRaw = p.GetRaw("scenes");

            if (scenesRaw == null || scenesRaw.Type == JTokenType.Null)
            {
                // Read current scene list
                var scenes = EditorBuildSettings
                    .scenes.Select(s => new
                    {
                        path = s.path,
                        enabled = s.enabled,
                        guid = s.guid.ToString(),
                    })
                    .ToArray();

                return new SuccessResponse($"Build scenes ({scenes.Length}).", new { scenes });
            }

            // Handle string input: try JSON parse, then comma-separated
            if (scenesRaw.Type == JTokenType.String)
            {
                string scenesStr = scenesRaw.ToString();
                try
                {
                    scenesRaw = JArray.Parse(scenesStr);
                }
                catch (Newtonsoft.Json.JsonException)
                {
                    if (scenesStr.TrimStart().StartsWith("[", StringComparison.Ordinal))
                        return new ErrorResponse("'scenes' must contain a valid JSON array.");
                    // Treat as comma-separated paths
                    var paths = scenesStr.Split(',').Select(s => s.Trim()).Where(s => !string.IsNullOrEmpty(s)).ToArray();
                    if (paths.Length == 0)
                        return new ErrorResponse("'scenes' string contained no valid paths.");
                    scenesRaw = new JArray(paths);
                }
            }

            // Write scene list — accepts array of strings or array of {path, enabled} objects
            var sceneArray = scenesRaw as JArray;
            if (sceneArray == null)
                return new ErrorResponse("'scenes' must be an array of scene paths or {path, enabled} objects.");

            var newScenes = new List<EditorBuildSettingsScene>();
            foreach (var item in sceneArray)
            {
                var row = item as JObject;
                var pathToken = row == null ? item : row["path"];
                if (pathToken?.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)pathToken))
                    return new ErrorResponse("Each scene must have a nonempty string path.");
                string path = ((string)pathToken).Replace('\\', '/');
                BuildRunner.ValidateScenePaths(new[] { path });
                bool enabled = row?["enabled"]?.ReadScalar<bool?>() ?? true;
                newScenes.Add(new EditorBuildSettingsScene(path, enabled));
            }

            EditorBuildSettings.scenes = newScenes.ToArray();
            return new SuccessResponse(
                $"Updated build scenes ({newScenes.Count}).",
                new { scenes = newScenes.Select(s => new { path = s.path, enabled = s.enabled }).ToArray() }
            );
        }

        // ── profiles ───────────────────────────────────────────────────

        private static object HandleProfiles(ToolParams p)
        {
            string profilePath = p.Get("profile");
            bool activate = p.GetBool("activate");
            var api = BuildProfileApi.Installed;

            if (string.IsNullOrEmpty(profilePath))
            {
                var active = api.GetActive();
                var guids = AssetDatabase.FindAssets("t:BuildProfile", new[] { "Assets" });
                var profiles = guids
                    .Select(guid => AssetPathUtility.GetAssetPathFromGuid(guid))
                    .Where(path => api.Load(path) != null)
                    .Select(path => new { path, name = System.IO.Path.GetFileNameWithoutExtension(path) })
                    .ToArray();

                return new SuccessResponse(
                    $"Found {profiles.Length} build profiles.",
                    new { profiles, active_profile = active != null ? AssetDatabase.GetAssetPath(active) : null }
                );
            }

            profilePath = AssetPathUtility.GetContainedAssetPath(profilePath);
            var loadedProfile = api.Load(profilePath);
            if (loadedProfile == null)
                return new ErrorResponse($"Build profile not found at: {profilePath}");

            if (activate)
            {
                api.SetActive(loadedProfile);
                return new SuccessResponse($"Activated build profile: {profilePath}", new { profile = profilePath, activated = true });
            }

            var profileScenes = api.Scenes(loadedProfile).Select(s => s.path).ToArray();
            return new SuccessResponse($"Profile: {profilePath}", new { profile = profilePath, scenes = profileScenes });
        }

        // ── batch ──────────────────────────────────────────────────────

        private static object HandleBatch(ToolParams p, string buildId, string requestHash)
        {
            if (BuildPipeline.isBuildingPlayer)
                return new ErrorResponse("A build is already in progress.");

            string[] targets = p.GetStringArray("targets", strict: true);
            string[] profiles = p.GetStringArray("profiles", strict: true);
            if (targets?.Length > BuildQueueJournal.MaxChildren || profiles?.Length > BuildQueueJournal.MaxChildren)
                return new ErrorResponse($"A batch accepts at most {BuildQueueJournal.MaxChildren} targets or profiles.");
            if (!string.IsNullOrEmpty(p.Get("profile")))
                return new ErrorResponse("Use 'profiles' for a batch or 'build' with 'profile'.");
            if (p.Get("target") != null || p.Get("output_path") != null || p.Get("scripting_backend") != null)
                return new ErrorResponse(
                    "Batch builds use 'targets' or 'profiles' and 'output_dir'. An explicit target, output_path or scripting_backend is unsupported."
                );
            string outputDir = p.Get("output_dir") ?? "Builds";
            bool development = p.GetBool("development");
            var buildOpts = BuildRunner.ParseBuildOptions(ReadBuildOptionNames(p.GetRaw("options")), development);

            if ((targets == null || targets.Length == 0) && (profiles == null || profiles.Length == 0))
                return new ErrorResponse("'targets' or 'profiles' is required for batch builds.");
            if (targets != null && targets.Length > 0 && profiles != null && profiles.Length > 0)
                return new ErrorResponse("Provide 'targets' or 'profiles', not both.");
            BuildRunner.ValidateOutputPath(outputDir, "output_dir");

            // Validate all targets/profiles upfront before creating store entries
            if (targets != null && targets.Length > 0)
            {
                string[] scenes = ReadBuildScenes(p);
                int subtarget = ReadSubtarget(p);
                var resolvedTargets = new List<BuildPlayerOptions>();
                foreach (var t in targets)
                {
                    if (!BuildTargetMapping.TryResolveBuildTarget(t, out var bt))
                        return new ErrorResponse(BuildTargetMapping.GetUnknownBuildTargetMessage(t));
                    var btGroup = BuildTargetMapping.GetTargetGroup(bt);
                    BuildTargetMapping.ValidateBuildSubtarget(bt, subtarget);
                    if (!BuildPipeline.IsBuildTargetSupported(btGroup, bt))
                        return new ErrorResponse($"Platform '{bt}' is not installed. Install it via Unity Hub.");
                    string defaultPath = BuildTargetMapping.GetDefaultOutputPath(bt, PlayerSettings.productName);
                    string path = defaultPath.StartsWith("Builds/") ? $"{outputDir}/{defaultPath.Substring(7)}" : $"{outputDir}/{defaultPath}";
                    resolvedTargets.Add(BuildRunner.CreateBuildOptions(bt, path, scenes, buildOpts, subtarget));
                }

                string collision = FindBatchOutputCollision(resolvedTargets.Select(item => item.locationPathName));
                if (collision != null)
                    return new ErrorResponse($"Batch builds have conflicting output locations: {collision}");

                string batchId = buildId ?? BuildJobStore.CreateBatchId();
                var batch = new BatchJob(batchId);
                batch.State = BuildJobState.Building;
                var checkpoint = new BuildQueueEntry
                {
                    Id = batchId,
                    RequestHash = requestHash,
                    Batch = true,
                    DeadlineUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + BuildQueueJournal.StartWindowMs,
                };

                foreach (var options in resolvedTargets)
                {
                    var child = new BuildJob(BuildJobStore.CreateJobId(), options.target, options.locationPathName);
                    batch.Children.Add(child);
                    BuildQueueChild frozen = BuildQueueChild.Capture(child, options);
                    frozen.SwitchTarget = true;
                    checkpoint.Children.Add(frozen);
                }

                BuildQueueCheckpoint.Enqueue(checkpoint, jobs: batch.Children, batch: batch);

                return new PendingResponse(
                    $"Batch build started ({batch.Children.Count} builds).",
                    pollIntervalSeconds: 10.0,
                    data: new
                    {
                        job_id = batchId,
                        total = batch.Children.Count,
                        effective_options = checkpoint.Children.Select(child => child.AdmissionOptions()).ToArray(),
                    }
                );
            }
            if (profiles != null && profiles.Length > 0)
            {
                if (p.Get("subtarget") != null || (p.GetRaw("scenes") is JToken sceneToken && sceneToken.Type != JTokenType.Null))
                    return new ErrorResponse("Batch build profiles supply their scenes and subtargets. Omit 'scenes' and 'subtarget' or use 'targets'.");
                BuildProfileApi.Installed.RequireBuild();
                // Validate all profiles exist before creating any store entries
                var loadedProfiles = new List<UnityEngine.Object>();
                var profileTargets = new List<(BuildTarget target, StandaloneBuildSubtarget subtarget)>();
                var profilePaths = new List<string>();
                foreach (var profilePath in profiles)
                {
                    var profile = BuildProfileApi.Installed.Load(AssetPathUtility.GetContainedAssetPath(profilePath));
                    if (profile == null)
                        return new ErrorResponse($"Profile not found: {profilePath}");
                    if (!TryGetProfileBuildTarget(profile, out var target, out var subtarget, out var targetError))
                        return new ErrorResponse(targetError);
                    if (!BuildPipeline.IsBuildTargetSupported(BuildPipeline.GetBuildTargetGroup(target), target))
                        return new ErrorResponse($"Platform '{target}' is not installed. Install it via Unity Hub.");
                    string name = System.IO.Path.GetFileNameWithoutExtension(profilePath);
                    string fileName = System.IO.Path.GetFileName(BuildTargetMapping.GetDefaultOutputPath(target, PlayerSettings.productName));
                    string path = $"{outputDir}/{name}/{fileName}";
                    BuildRunner.ValidateOutputPath(path);
                    profilePaths.Add(path);
                    loadedProfiles.Add(profile);
                    profileTargets.Add((target, subtarget));
                }

                string collision = FindBatchOutputCollision(profilePaths);
                if (collision != null)
                    return new ErrorResponse($"Batch builds have conflicting output locations: {collision}");

                string batchId = buildId ?? BuildJobStore.CreateBatchId();
                var batch = new BatchJob(batchId);
                batch.State = BuildJobState.Building;
                var checkpoint = new BuildQueueEntry
                {
                    Id = batchId,
                    RequestHash = requestHash,
                    Batch = true,
                    DeadlineUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + BuildQueueJournal.StartWindowMs,
                };

                for (int i = 0; i < profiles.Length; i++)
                {
                    var (target, subtarget) = profileTargets[i];
                    string path = profilePaths[i];
                    var child = new BuildJob(BuildJobStore.CreateJobId(), target, path);
                    batch.Children.Add(child);
                    BuildQueueChild frozen = BuildQueueChild.Capture(
                        child,
                        new BuildPlayerOptions
                        {
                            target = target,
                            subtarget = (int)subtarget,
                            locationPathName = path,
                            options = buildOpts,
                        }
                    );
                    BuildRunner.CaptureProfile(frozen, loadedProfiles[i]);
                    checkpoint.Children.Add(frozen);
                }

                BuildQueueCheckpoint.Enqueue(checkpoint, jobs: batch.Children, batch: batch);

                return new PendingResponse(
                    $"Batch build started ({batch.Children.Count} builds).",
                    pollIntervalSeconds: 10.0,
                    data: new
                    {
                        job_id = batchId,
                        total = batch.Children.Count,
                        effective_options = checkpoint.Children.Select(child => child.AdmissionOptions()).ToArray(),
                    }
                );
            }

            return new ErrorResponse("'targets' or 'profiles' is required for batch builds.");
        }

        private static string FindBatchOutputCollision(IEnumerable<string> paths)
        {
            // Use a conservative case-insensitive comparison for portable build outputs.
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in paths)
            {
                string normalized = System.IO.Path.GetFullPath(path).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
                if (!seen.Add(normalized))
                    return normalized;
            }
            return null;
        }

        // ── cancel ─────────────────────────────────────────────────────

        private static object HandleCancel(ToolParams p)
        {
            var jobIdResult = p.GetRequired("job_id");
            if (!jobIdResult.IsSuccess)
                return new ErrorResponse(jobIdResult.ErrorMessage);

            string jobId = jobIdResult.Value;

            if (BuildQueueCheckpoint.Cancel(jobId))
                return new SuccessResponse(
                    "Build cancellation recorded. An invoked native build will finish; queued work will not start.",
                    new { job_id = jobId, state = "cancelled" }
                );

            var batchJob = BuildJobStore.GetBatchJob(jobId);
            if (batchJob != null)
            {
                if (batchJob.State == BuildJobState.Building)
                {
                    batchJob.State = BuildJobState.Cancelled;
                    BuildReportStore.Complete(batchJob);
                    return new SuccessResponse(
                        "Batch cancelled. The current build will finish but no more builds will start.",
                        new { job_id = jobId, state = "cancelled" }
                    );
                }
                return new ErrorResponse($"Batch is already {batchJob.State}.");
            }

            var buildJob = BuildJobStore.GetBuildJob(jobId);
            if (buildJob != null)
            {
                if (buildJob.State == BuildJobState.Building)
                    return new ErrorResponse(
                        "Cannot cancel a single build in progress. BuildPipeline.BuildPlayer is " + "synchronous and blocks the editor until completion."
                    );
                return new ErrorResponse($"Build is already {buildJob.State}.");
            }

            return new ErrorResponse($"No job found with ID: {jobId}");
        }
    }
}

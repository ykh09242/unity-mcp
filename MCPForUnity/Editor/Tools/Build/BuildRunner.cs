using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine.SceneManagement;

namespace MCPForUnity.Editor.Tools.Build
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    public static class BuildRunner
    {
        private const string NativeOwnerKey = "MCPForUnity.Build.NativeOwnerV1";
        private static readonly HashSet<string> NativeOwners = new();
        private static readonly HashSet<string> InvokedOwners = new();
        internal static bool HasNativeOwner => NativeOwners.Count != 0;
        internal static bool NativeRecoveryRequired => InvokedOwners.Count == 0 && SessionState.GetBool(NativeOwnerKey, false);

        internal static bool HasForeignNativeOwner(string jobId, string batchId) =>
            NativeOwners.Any(owner => !string.Equals(owner, jobId, StringComparison.Ordinal) && !string.Equals(owner, batchId, StringComparison.Ordinal));

        internal static void ReserveNative(string id)
        {
            NativeOwners.Add(id);
        }

        internal static void MarkNativeInvocation(string id)
        {
            if (NativeRecoveryRequired)
                throw new InvalidOperationException("Queued build native admission blocked: recovery_required");
            SessionState.SetBool(NativeOwnerKey, true);
            if (!SessionState.GetBool(NativeOwnerKey, false))
                throw new IOException("Build invocation ownership could not be persisted.");
            InvokedOwners.Add(id);
        }

        internal static void ReleaseNative(string id)
        {
            NativeOwners.Remove(id);
            // Queued callbacks and between-child continuations vanish at reload without
            // invoking native work. They cannot create or discharge a lost-invocation fence.
            if (InvokedOwners.Remove(id))
                SessionState.SetBool(NativeOwnerKey, InvokedOwners.Count != 0);
        }

        public static object ScheduleBuild(BuildJob job, BuildPlayerOptions options, Action beforeBuild = null)
        {
            return SchedulePreparedBuild(job, options, null, null, null, beforeBuild);
        }

        internal static object SchedulePreparedBuild(
            BuildJob job,
            BuildPlayerOptions options,
            ScriptingImplementation? backend,
            JObject planRequest = null,
            BuildPlan plan = null,
            Action beforeBuild = null
        )
        {
            BuildQueueEntry entry = BuildQueueEntry.Single(job, options);
            BuildQueueChild child = entry.Children[0];
            child.Backend = backend.HasValue ? (int)backend.Value : null;
            child.PlanRequest = (JObject)planRequest?.DeepClone();
            child.PlanHash = plan?.Sha256;
            child.PlanData = plan?.ToData();
            child.UnsupportedPreparation = beforeBuild != null;
            job.State = BuildJobState.Pending;
            BuildQueueCheckpoint.Enqueue(entry, beforeBuild, new[] { job });

            return new PendingResponse(
                $"Build scheduled for {job.Target}. Polling for completion...",
                pollIntervalSeconds: 5.0,
                data: new
                {
                    job_id = job.JobId,
                    platform = job.Target.ToString(),
                    effective_options = child.AdmissionOptions(),
                }
            );
        }

#if UNITY_6000_0_OR_NEWER
        // Keep the public, strongly typed entry point for callers compiled against Unity 6.
        public static object ScheduleProfileBuild(BuildJob job, BuildPlayerWithProfileOptions options)
        {
            return SchedulePreparedProfileBuild(
                job,
                options.buildProfile,
                new BuildPlayerOptions
                {
                    target = job.Target,
                    locationPathName = options.locationPathName,
                    assetBundleManifestPath = options.assetBundleManifestPath,
                    options = options.options,
                },
                null
            );
        }
#endif

        internal static object SchedulePreparedProfileBuild(
            BuildJob job,
            UnityEngine.Object profile,
            BuildPlayerOptions options,
            ScriptingImplementation? backend
        )
        {
            BuildQueueEntry entry = BuildQueueEntry.Single(job, options);
            CaptureProfile(entry.Children[0], profile);
            entry.Children[0].Backend = backend.HasValue ? (int)backend.Value : null;
            job.State = BuildJobState.Pending;
            BuildQueueCheckpoint.Enqueue(entry, jobs: new[] { job });

            return new PendingResponse(
                $"Profile build scheduled for {job.Target}. Polling for completion...",
                pollIntervalSeconds: 5.0,
                data: new
                {
                    job_id = job.JobId,
                    platform = job.Target.ToString(),
                    effective_options = entry.Children[0].AdmissionOptions(),
                }
            );
        }

        internal static void CaptureProfile(BuildQueueChild child, UnityEngine.Object profile)
        {
            var api = BuildProfileApi.Installed;
            api.RequireBuild(child.Options.assetBundleManifestPath);
            string path = AssetDatabase.GetAssetPath(profile);
            if (string.IsNullOrEmpty(path))
                throw new ArgumentException("A persistent build profile asset is required for a queued profile build.");
            child.ProfilePath = path;
            child.ProfileGuid = AssetDatabase.AssetPathToGUID(path);
            child.ProfileHash = AssetDatabase.GetAssetDependencyHash(path).ToString();
            var scenes = api.EffectiveScenes(profile, out child.ProfileOverridesGlobalScenes);
            child.ProfileSceneSettings = BuildQueueCheckpoint.CaptureProfileSceneSettings(scenes);
            child.Options.scenes = scenes.Where(scene => scene.enabled).Select(scene => scene.path).ToArray();
        }

        internal static void ScheduleCheckpointBuild(BuildJob job, BuildQueueChild child)
        {
            ReserveNative(job.JobId);
            BuildReport InvokeNative()
            {
                if (child.ProfilePath != null)
                {
                    var api = BuildProfileApi.Installed;
                    var profile = api.Load(child.ProfilePath);
                    if (profile == null)
                        throw new InvalidOperationException("Queued build profile is unavailable.");
                    object options = api.CreateOptions(profile, child.Options);
                    BuildQueueCheckpoint.MarkNativeStarted(child);
                    return BuildProfileForQueuedBuild(options);
                }
                BuildQueueCheckpoint.MarkNativeStarted(child);
                return BuildPlayerForQueuedBuild(child.Options);
            }
            ScheduleOnNextUpdate(() =>
            {
                if (job.State != BuildJobState.Pending)
                {
                    try
                    {
                        BuildQueueCheckpoint.Complete(job);
                    }
                    finally
                    {
                        ReleaseNative(job.JobId);
                    }
                    return;
                }
                try
                {
                    BuildQueueCheckpoint.Prepare(child);
                    // Setters may request a domain reload after they return. The next
                    // callback waits for compilation/import, or is rebuilt after reload.
                    ScheduleOwnedBuild(job, InvokeNative, () => BuildQueueCheckpoint.ValidateNativeAdmission(child));
                }
                catch (Exception error)
                {
                    try
                    {
                        RunBuildCore(job, InvokeNative, () => throw error);
                    }
                    finally
                    {
                        ReleaseNative(job.JobId);
                    }
                }
            });
        }

        // The seam allows disposable-Editor reload fixtures to count native admission
        // without creating a Player. Production always uses BuildPipeline.BuildPlayer.
        internal static Func<BuildPlayerOptions, BuildReport> BuildPlayerForQueuedBuild = options => BuildPipeline.BuildPlayer(options);
        internal static Func<object, BuildReport> BuildProfileForQueuedBuild = options => BuildProfileApi.Installed.Build(options);

        public static BuildPlayerOptions CreateBuildOptions(BuildTarget target, string outputPath, string[] scenes, BuildOptions buildOptions, int subtarget)
        {
            ValidateOutputPath(outputPath);
            scenes ??= GetDefaultScenes();
            ValidateScenePaths(scenes);
            var options = new BuildPlayerOptions
            {
                target = target,
                targetGroup = BuildTargetMapping.GetTargetGroup(target),
                locationPathName = outputPath,
                scenes = scenes,
                options = buildOptions,
            };

            // Subtarget is only meaningful for Standalone (Server vs Player).
            // On Android/iOS it maps to MobileTextureSubtarget (texture compression format).
            // Passing StandaloneBuildSubtarget.Player (0) for mobile platforms forces
            // a specific texture format — confirmed Unity bug IN-102413 where value 0
            // on Unity 6000+ triggers PVRTC, ignoring Player Settings.
            // Leave at platform default (0) so Unity respects Player Settings.
            if (
                target == BuildTarget.StandaloneWindows
                || target == BuildTarget.StandaloneWindows64
                || target == BuildTarget.StandaloneOSX
                || target == BuildTarget.StandaloneLinux64
            )
            {
                options.subtarget = subtarget;
            }

            return options;
        }

        internal static void ValidateOutputPath(string outputPath, string parameterName = "output_path")
        {
            if (string.IsNullOrWhiteSpace(outputPath))
                throw new ArgumentException($"'{parameterName}' must be a valid build output path.");
            try
            {
                // Build output supports both project-relative and absolute destinations.
                // Resolve syntax only; Unity creates missing output directories during the build.
                Path.GetFullPath(outputPath);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                throw new ArgumentException($"'{parameterName}' must be a valid build output path.", ex);
            }
        }

        internal static void ValidateScenePaths(string[] scenes)
        {
            if (scenes == null)
                return;
            foreach (string scene in scenes)
            {
                if (string.IsNullOrWhiteSpace(scene))
                    throw new ArgumentException("'scenes' must contain existing scene asset paths.");
                ValidateOutputPath(scene, "scenes");
                if (AssetDatabase.LoadAssetAtPath<SceneAsset>(scene.Replace('\\', '/')) == null)
                    throw new ArgumentException($"'scenes' contains a missing or invalid scene asset: {scene}");
            }
        }

        public static BuildOptions ParseBuildOptions(string[] optionNames, bool development)
        {
            var opts = BuildOptions.None;
            if (development)
                opts |= BuildOptions.Development;

            if (optionNames == null)
                return opts;

            foreach (var name in optionNames)
            {
                switch (name?.ToLowerInvariant())
                {
                    case "clean_build":
                        opts |= BuildOptions.CleanBuildCache;
                        break;
                    case "auto_run":
                        opts |= BuildOptions.AutoRunPlayer;
                        break;
                    case "deep_profiling":
                        opts |= BuildOptions.EnableDeepProfilingSupport;
                        break;
                    case "compress_lz4":
                        opts |= BuildOptions.CompressWithLz4;
                        break;
                    case "strict_mode":
                        opts |= BuildOptions.StrictMode;
                        break;
                    case "detailed_report":
                        opts |= BuildOptions.DetailedBuildReport;
                        break;
                    case "allow_debugging":
                        opts |= BuildOptions.AllowDebugging;
                        break;
                    case "connect_profiler":
                        opts |= BuildOptions.ConnectWithProfiler;
                        break;
                    case "scripts_only":
                        opts |= BuildOptions.BuildScriptsOnly;
                        break;
                    case "show_player":
                        opts |= BuildOptions.ShowBuiltPlayer;
                        break;
                    case "include_tests":
                        opts |= BuildOptions.IncludeTestAssemblies;
                        break;
                    default:
                        throw new ArgumentException($"Unknown build options name '{name}'. Use supported BuildOptions names.", nameof(optionNames));
                }
            }
            return opts;
        }

        private static void ScheduleOwnedBuild(BuildJob job, Func<BuildReport> buildFunc, Action beforeBuild = null)
        {
            try
            {
                ScheduleOnNextUpdate(() =>
                {
                    try
                    {
                        RunBuildCore(job, buildFunc, beforeBuild);
                    }
                    finally
                    {
                        ReleaseNative(job.JobId);
                    }
                });
            }
            catch
            {
                ReleaseNative(job.JobId);
                throw;
            }
        }

        private static void RunBuildCore(BuildJob job, Func<BuildReport> buildFunc, Action beforeBuild = null)
        {
            if (job.State != BuildJobState.Pending)
            {
                BuildQueueCheckpoint.Complete(job);
                return;
            }

            job.State = BuildJobState.Building;
            if (job.StartedAt == default)
                job.StartedAt = DateTime.UtcNow;
            BuildReportStore.Observe(job);
            BuildReport capturedReport = null;
            JObject buildConditions = null;

            try
            {
                beforeBuild?.Invoke();
                SaveBeforeBuild();
                // Persist immediately before the indivisible native invocation, after any
                // preparation that can fail without ever entering BuildPlayer.
                MarkNativeInvocation(job.JobId);
                BuildReport report = BuildConditionCapture.Invoke(job, buildFunc, out buildConditions);
                capturedReport = report;
                job.CompletedAt = DateTime.UtcNow;

                // Extract summary data immediately, then let the BuildReport be GC'd
                var summary = report.summary;
                job.TotalSizeMb = Math.Round(summary.totalSize / (1024.0 * 1024.0), 2);
                job.TotalErrors = summary.totalErrors;
                job.TotalWarnings = summary.totalWarnings;

                if (summary.result == BuildResult.Succeeded)
                {
                    job.State = BuildJobState.Succeeded;
                }
                else
                {
                    job.State = BuildJobState.Failed;
                    job.ErrorMessage = BuildReportStore.SummarizeErrors?.Invoke(report) ?? $"Build failed with result: {summary.result}";
                }
            }
            catch (Exception ex)
            {
                if (job.State == BuildJobState.Skipped || job.State == BuildJobState.Cancelled)
                {
                    BuildQueueCheckpoint.Complete(job);
                    return;
                }
                job.State = BuildJobState.Failed;
                job.CompletedAt = DateTime.UtcNow;
                job.ErrorMessage = ex.Message;
            }

            BuildReportStore.CompleteWithConditions(job, capturedReport, buildConditions);
            BuildJobStore.SetLastCompleted(job);
            BuildQueueCheckpoint.Complete(job);

            // Emit console signal so the build result is visible in Unity's Console
            if (job.State == BuildJobState.Succeeded)
            {
                UnityEngine.Debug.Log(
                    $"[MCP Build] Build succeeded: {job.Target} → {job.OutputPath} "
                        + $"({job.TotalSizeMb} MB, {(job.CompletedAt.Value - job.StartedAt).TotalSeconds:F1}s)"
                );
            }
            else
            {
                UnityEngine.Debug.LogError($"[MCP Build] ✗ Build failed: {job.Target} — {job.ErrorMessage}");
            }
        }

        public static void ScheduleNextBatchBuild(BatchJob batch, Func<int, BuildJob> createChildBuild)
        {
            ReserveNative(batch.JobId);
            try
            {
                ScheduleNextBatchBuildCore(batch, createChildBuild);
            }
            catch
            {
                // No continuation was installed. Separately scheduled children retain
                // their own reservation until their actual callback settles.
                ReleaseNative(batch.JobId);
                throw;
            }
        }

        private static void ScheduleNextBatchBuildCore(BatchJob batch, Func<int, BuildJob> createChildBuild)
        {
            batch.CurrentIndex++;
            BuildReportStore.Observe(batch);

            if (batch.State == BuildJobState.Cancelled)
            {
                for (int i = batch.CurrentIndex; i < batch.Children.Count; i++)
                {
                    batch.Children[i].State = BuildJobState.Skipped;
                    BuildReportStore.Complete(batch.Children[i]);
                }
                try
                {
                    BuildReportStore.Complete(batch);
                }
                finally
                {
                    ReleaseNative(batch.JobId);
                }
                return;
            }

            if (batch.CurrentIndex >= batch.Children.Count)
            {
                bool anyFailed = batch.Children.Any(c => c.State == BuildJobState.Failed);
                batch.State = anyFailed ? BuildJobState.Failed : BuildJobState.Succeeded;
                try
                {
                    BuildReportStore.Complete(batch);
                }
                finally
                {
                    ReleaseNative(batch.JobId);
                }
                return;
            }

            var child = batch.Children[batch.CurrentIndex];
            try
            {
                createChildBuild(batch.CurrentIndex);
            }
            catch (Exception ex)
            {
                child.State = BuildJobState.Failed;
                child.CompletedAt = DateTime.UtcNow;
                child.ErrorMessage = ex.Message;
                BuildJobStore.AddBuildJob(child);
                BuildJobStore.SetLastCompleted(child);
                ScheduleOnNextUpdate(() => ScheduleNextBatchBuild(batch, createChildBuild));
                return;
            }

            // Safety timeout: if child never transitions out of Building/Pending after 2 hours,
            // unregister the delegate to prevent an orphaned update loop
            var watchStart = DateTime.UtcNow;
            var maxWait = TimeSpan.FromHours(2);

            void WaitForCompletion()
            {
                // Public terminal state and elapsed time cannot advance a batch past
                // a child whose scheduled/native callback still owns cleanup.
                if (NativeOwners.Contains(child.JobId))
                    return;
                if (DateTime.UtcNow - watchStart > maxWait)
                {
                    EditorApplication.update -= WaitForCompletion;
                    if (child.State == BuildJobState.Building || child.State == BuildJobState.Pending)
                    {
                        child.State = BuildJobState.Failed;
                        child.ErrorMessage = "Build timed out after 2 hours.";
                        BuildReportStore.Complete(child);
                    }
                    ScheduleNextBatchBuild(batch, createChildBuild);
                    return;
                }

                if (child.State == BuildJobState.Building || child.State == BuildJobState.Pending)
                    return;

                EditorApplication.update -= WaitForCompletion;
                ScheduleNextBatchBuild(batch, createChildBuild);
            }
            EditorApplication.update += WaitForCompletion;
        }

        /// <summary>
        /// Schedule an action to run on the next EditorApplication.update tick.
        /// Unlike delayCall, update callbacks are guaranteed to fire since the
        /// TransportCommandDispatcher processes commands through the same mechanism.
        /// </summary>
        internal static void ScheduleOnNextUpdate(Action action)
        {
            bool executed = false;
            void RunOnce()
            {
                if (executed)
                    return;
                if (EditorApplication.isCompiling || EditorApplication.isUpdating || EditorStateCache.IsDomainReloadPending)
                    return;
                executed = true;
                EditorApplication.update -= RunOnce;
                action();
            }
            EditorApplication.update += RunOnce;
        }

        private static string[] GetDefaultScenes()
        {
            return EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray();
        }

        internal static Func<Scene, bool> SaveSceneForBuild = scene => EditorSceneManager.SaveScene(scene);

        /// <summary>
        /// Saves assets and dirty open scenes before building so BuildPipeline does not block on
        /// a save dialog. Scenes that have never been saved carry an empty path, and handing one
        /// to Unity's save API opens the modal "Save Scene" file panel — the exact block this is
        /// meant to prevent — so those are skipped with a warning instead. Mirrors the guard in
        /// TestRunnerService.SaveDirtyScenes. Failure to save a named scene aborts preparation.
        /// </summary>
        internal static void SaveBeforeBuild()
        {
            AssetDatabase.SaveAssets();

            int sceneCount = SceneManager.sceneCount;
            for (int i = 0; i < sceneCount; i++)
            {
                Scene scene = SceneManager.GetSceneAt(i);
                if (!scene.isDirty)
                    continue;

                if (string.IsNullOrEmpty(scene.path))
                {
                    McpLog.Warn(
                        $"[MCP Build] Skipping unsaved scene '{scene.name}': it has never been saved, "
                            + "so saving it would open a modal file dialog. Save it manually, or the build "
                            + "will use the last saved state of the build-settings scenes."
                    );
                    continue;
                }

                bool saved;
                try
                {
                    saved = SaveSceneForBuild(scene);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException($"Failed to save dirty scene '{scene.path}': {ex.Message}", ex);
                }
                if (!saved)
                    throw new InvalidOperationException($"Failed to save dirty scene '{scene.path}': Unity returned false.");
            }
        }
    }
}

using System;
using MCPForUnity.Editor.Services.PlayScenarios;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Editor.Tools.Build;
using MCPForUnity.Editor.Tools.ProjectAuditor;
using Newtonsoft.Json.Linq;
using UnityEditor;

namespace MCPForUnity.Editor.Services.Transport
{
    internal struct NativeBarrierState
    {
        internal bool Compiling;
        internal bool Importing;
        internal bool Transitioning;
        internal bool OwnedJob;
        internal bool RecoveryRequired;
        internal NativeRecoveryDetails RecoveryDetails;
        internal string OwnedCompilation;
        internal bool CanExitPlayMode;
        internal NativeRecoveryDetails CompilationRecovery;
        internal bool PackageMutation;
        internal bool PackageQuery;
        internal bool PackageMutationRecovery;
        internal bool PackageQueryRecovery;
        internal bool DeferredScriptRefresh;
    }

    // Admission reads actual owners, never Activity rows or public job outcomes. All reads
    // happen on the Editor main thread immediately before invoking a non-control handler.
    internal static class NativeOperationBarriers
    {
        internal static bool TryGetBlocker(string commandName, JObject parameters, out NativeAdmissionBlocker blocker) =>
            Evaluate(commandName, parameters, Capture(), out blocker);

        // A resumed build may exclude only its own child and parent reservations.
        // Lost invocations and all other native families remain admission fences.
        internal static bool TryGetBuildContinuationBlocker(string jobId, string batchId, out NativeAdmissionBlocker blocker) =>
            Evaluate(null, null, Capture(buildJobId: jobId, buildBatchId: batchId), out blocker);

        internal static bool TryGetTestContinuationBlocker(string jobId, out NativeAdmissionBlocker blocker)
        {
            if (string.IsNullOrEmpty(jobId) || jobId != TestJobManager.CurrentJobId)
            {
                blocker = new NativeAdmissionBlocker("stale_parent", false);
                return true;
            }
            return Evaluate(null, null, Capture(startingTestJobId: jobId), out blocker);
        }

        internal static bool TryGetScenarioBlocker(string startingJobId, string suiteChildId, out NativeAdmissionBlocker blocker) =>
            Evaluate(null, null, Capture(startingJobId: startingJobId, suiteChildId: suiteChildId), out blocker);

        // Deferred callbacks own their queue. An admitted immediate import
        // also precedes work queued reentrantly during the native call.
        internal static bool TryGetScriptRefreshBlocker(string generation, out NativeAdmissionBlocker blocker, bool ignoreQueue = true)
        {
            var state = Capture();
            if (ignoreQueue)
                state.DeferredScriptRefresh = false;
            if (generation != null && CompilationJobTracker.Reservation.State?.Generation == generation && state.OwnedCompilation != "recovery_required")
            {
                state.OwnedCompilation = null;
                state.CompilationRecovery = null;
            }
            return Evaluate(null, null, state, out blocker);
        }

        // General readiness shares ordinary-read admission. Read-only UPM queries
        // still fence Client calls/execute_code, but do not block every tool.
        internal static NativeAdmissionBlocker ObserveReadiness(bool compiling)
        {
            Evaluate("read_console", null, Capture(compiling), out var blocker);
            return blocker;
        }

        private static NativeBarrierState Capture(
            bool? compiling = null,
            string buildJobId = null,
            string buildBatchId = null,
            string startingJobId = null,
            string suiteChildId = null,
            string startingTestJobId = null
        )
        {
            var retired = TestRunnerService.RetiredRunRecoveryDetails;
            // The matching restored control can settle this marker independently of
            // callback reattachment. An unrelated run cannot clear its ownership.
            if (retired != null && TestJobManager.ControlFor(retired.JobId) is { Released: false })
                retired = null;
            var recovery = PreferRecovery(PreferRecovery(TestJobManager.NativeRecoveryDetails, retired), ProjectAuditorJobs.RecoveryDetails);
            recovery = PreferRecovery(recovery, PlayScenarioService.CleanupRecovery);
            bool scenePending = UnityPlayScenarioHost.ObservePendingSceneOperation(out bool sceneUnknown);
            if (scenePending)
                recovery = PreferRecovery(
                    recovery,
                    new NativeRecoveryDetails(
                        "scene_operation",
                        sceneUnknown ? "completion_unknown" : "operation_pending",
                        sceneUnknown ? "scene_operation_state_unknown" : "scene_operation_pending",
                        sceneUnknown ? "restart_required" : "recoverable",
                        sceneUnknown ? "inspect_native_work_then_restart_editor" : "wait_for_scene_operation",
                        sceneUnknown
                            ? "A retained scene operation lost its native completion observer. Inspect scene activity, then restart the Editor before new native work; idle Editor flags do not prove completion."
                            : "A retained scene operation is still pending after its waiter ended. Wait for the native operation to complete; cancellation or releasing the waiter does not end its ownership."
                    )
                );
            if (BuildRunner.NativeRecoveryRequired)
                recovery = PreferRecovery(
                    recovery,
                    new NativeRecoveryDetails(
                        "build",
                        "owner_lost",
                        "build_completion_observer_lost",
                        "restart_required",
                        "inspect_native_work_then_restart_editor",
                        "A build reservation survived a domain reload, but its managed completion observer did not. "
                            + "Unity being idle cannot prove whether that build finished. Inspect the build in Unity, then restart the Editor to reset this session's ownership."
                    )
                );
            return new NativeBarrierState
            {
                // Event snapshots already know this flag. Do not reenter the native
                // compilation pipeline from an AssemblyBuilder completion callback.
                Compiling = compiling ?? EditorStateCache.GetActualIsCompiling(),
                Importing = EditorApplication.isUpdating,
                Transitioning = EditorStateCache.IsDomainReloadPending || EditorStateCache.IsPlayModeTransition || PlayModeReadiness.HasPendingPlayRequest,
                OwnedJob =
                    (
                        startingTestJobId == null
                            ? TestJobManager.HasRunningJob || TestJobManager.NativeAdmissionBlocked
                            : TestJobManager.OtherNativeAdmissionBlocked(startingTestJobId)
                    )
                    || TestRunnerService.HasOwnedNativeRun
                    || (buildJobId == null ? BuildRunner.HasNativeOwner : BuildRunner.HasForeignNativeOwner(buildJobId, buildBatchId))
                    || BuildOutputCleaner.Busy
                    || BuildPipeline.isBuildingPlayer
                    || PlayScenarioService.HasForeignNativeOwner(startingJobId)
                    || PlayScenarioSuiteService.HasForeignNativeOwner(suiteChildId)
                    || scenePending
                    || ProjectAuditorJobs.HasNativeOwner,
                RecoveryRequired = RequiresRecovery(recovery),
                RecoveryDetails = recovery,
                CanExitPlayMode = CompilationJobTracker.Reservation.CanExitPlayMode && EditorApplication.isPlaying,
                OwnedCompilation = CompilationJobTracker.Reservation.Blocker(EditorApplication.timeSinceStartup),
                CompilationRecovery = CompilationJobTracker.Reservation.Recovery(EditorApplication.timeSinceStartup),
                PackageMutation = ManagePackages.HasNativeMutation,
                PackageQuery = ManagePackages.HasNativeQuery,
                PackageMutationRecovery = ManagePackages.MutationRecoveryRequired,
                PackageQueryRecovery = ManagePackages.QueryRecoveryRequired,
                DeferredScriptRefresh = RefreshDebounce.HasPendingNativeRefresh,
            };
        }

        internal static bool Evaluate(string commandName, JObject parameters, NativeBarrierState state, out NativeAdmissionBlocker blocker)
        {
            // Recompile After Finished Playing can require a stop before the
            // pipeline starts or reload settles. Keep the reservation and all
            // other barriers, including the actual running pipeline.
            if (
                commandName == "manage_editor"
                && parameters?["action"]?.Type == JTokenType.String
                && string.Equals((string)parameters["action"], "stop", StringComparison.OrdinalIgnoreCase)
                && state.CanExitPlayMode
                && state.OwnedCompilation == "native_job_active"
            )
            {
                state.OwnedCompilation = null;
                state.CompilationRecovery = null;
            }
            bool packageCandidate = StartsPackageClient(commandName, parameters);
            string reason =
                state.RecoveryRequired
                || RequiresRecovery(state.RecoveryDetails)
                || state.OwnedCompilation == "recovery_required"
                || state.PackageMutationRecovery
                || packageCandidate && state.PackageQueryRecovery
                    ? "recovery_required"
                : state.Compiling ? "editor_compiling"
                : state.Importing ? "editor_importing"
                : state.Transitioning
                || state.OwnedJob
                || state.RecoveryDetails != null
                || state.OwnedCompilation != null
                || state.DeferredScriptRefresh
                || state.PackageMutation
                || packageCandidate && state.PackageQuery
                    ? "native_job_active"
                : null;
            NativeRecoveryDetails recovery = null;
            if (reason == "recovery_required")
            {
                if (RequiresRecovery(state.RecoveryDetails))
                    recovery = state.RecoveryDetails;
                if (state.OwnedCompilation == "recovery_required")
                    recovery = PreferRecovery(recovery, state.CompilationRecovery);
                if (state.PackageMutationRecovery || packageCandidate && state.PackageQueryRecovery)
                    recovery = PreferRecovery(
                        recovery,
                        new NativeRecoveryDetails(
                            "package_manager",
                            "request_handle_lost",
                            "package_request_handle_lost",
                            "restart_required",
                            "inspect_native_work_then_restart_editor",
                            "The Package Manager Request handle is unavailable after invocation or domain reload. "
                                + "Installed package metadata cannot prove the request completed. Wait for Package Manager activity to settle, then restart the Editor to reset this session's ownership."
                        )
                    );
            }
            else if (reason != null)
            {
                recovery = PreferRecovery(state.RecoveryDetails, state.CompilationRecovery);
                if (recovery == null && (state.PackageMutation || packageCandidate && state.PackageQuery))
                    recovery = new NativeRecoveryDetails(
                        "package_manager",
                        "request_active",
                        "package_request_pending",
                        "recoverable",
                        "wait_for_native_work",
                        "The Package Manager Request handle is retained. Wait for its completion; restarting the Editor is not required."
                    );
            }
            blocker = new NativeAdmissionBlocker(reason, reason != "recovery_required", recovery);
            return reason != null;
        }

        private static bool RequiresRecovery(NativeRecoveryDetails recovery) => recovery != null && recovery.Mode != "recoverable";

        // An observable owner must not hide a different owner whose completion proof was lost.
        internal static NativeRecoveryDetails PreferRecovery(NativeRecoveryDetails first, NativeRecoveryDetails second)
        {
            int Rank(NativeRecoveryDetails value) =>
                value == null ? 0
                : value.Mode == "restart_required" ? 3
                : value.Mode == "unknown" ? 2
                : 1;
            return Rank(second) > Rank(first) ? second : first;
        }

        private static bool StartsPackageClient(string commandName, JObject parameters)
        {
            // Arbitrary code may call Client too. Ordinary scene/cached reads can continue
            // while a retained read-only UPM request runs; another Client method cannot.
            if (string.IsNullOrEmpty(commandName) || commandName == "execute_code" || commandName == "manage_editor")
                return true;
            if (!string.Equals(commandName, "manage_packages", StringComparison.Ordinal))
                return false;
            string action = parameters?["action"]?.Type == JTokenType.String ? ((string)parameters["action"]).ToLowerInvariant() : "";
            // A retained ID reaches either status or an argument conflict, never a Client call.
            if (
                action is "list_packages" or "search_packages"
                && parameters?["query_id"] is JValue { Type: JTokenType.String } id
                && PackageQueryJobStore.Has((string)id)
            )
                return false;
            return action == "add_package"
                || action == "remove_package"
                || action == "embed_package"
                || action == "list_packages"
                || action == "search_packages"
                || action == "resolve_packages"
                || action == "add_registry"
                || action == "remove_registry";
        }
    }
}

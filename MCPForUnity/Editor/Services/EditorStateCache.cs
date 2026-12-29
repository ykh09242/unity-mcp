using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Threading;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services.SourceFreshness;
using MCPForUnity.Editor.Services.Transport;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MCPForUnity.Editor.Services
{
    /// <summary>
    /// Maintains a cached readiness snapshot (v2) so status reads remain fast even when Unity is busy.
    /// Updated on the main thread via Editor callbacks and periodic update ticks.
    /// </summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    [InitializeOnLoad]
    internal static class EditorStateCache
    {
        private static readonly object LockObj = new();
        private static readonly int MainThreadId = Thread.CurrentThread.ManagedThreadId;
        internal static readonly string Epoch = Guid.NewGuid().ToString("N");
        private static readonly List<Action<EditorStateFrame>> Observers = new();
        private static Action<EditorStateFrame>[] _observerSnapshot = Array.Empty<Action<EditorStateFrame>>();
        private static JObject _publishedSource;
        private static EditorStateFrame.Content _publishedContent;
        private static long _sequence;
        private static long _observedUnixMs;

        private static bool _lastIsCompiling;
        private static string _lastTrackedNativeBarrierReason;
        private static NativeRecoveryDetails _lastTrackedNativeRecovery;
        private static TestRunSummary _lastTrackedTestSummary;
        private const string PlayTransitionKey = "MCPForUnity.EditorState.PlayTransition";
        internal static bool IsPlayModeTransition =>
            SessionState.GetBool(PlayTransitionKey, false) || EditorApplication.isPlaying != EditorApplication.isPlayingOrWillChangePlaymode;

        private static void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            // Persist the edge across the domain reload between Exiting and Entered events.
            SessionState.SetBool(PlayTransitionKey, state == PlayModeStateChange.ExitingEditMode || state == PlayModeStateChange.ExitingPlayMode);
            ForceUpdate("playmode");
        }

        // Compile edges live in SessionState, recorded from the CompilationPipeline
        // events, rather than in statics sampled off the update tick. Two reasons,
        // both load-bearing:
        //
        //  - A successful compile ends in a domain reload that wipes every static in
        //    this class, including the "was compiling" flag the falling edge was
        //    derived from. The finish of the very compile a client is waiting on was
        //    therefore unobservable: both timestamps read null afterwards, so nothing
        //    downstream could tell "finished" from "never started" (issue #814).
        //  - The events fire at the true edges. Sampling quantised them to the 1s
        //    update throttle and dropped any compile shorter than one tick entirely.
        //
        // SessionState survives domain reloads and dies with the editor session,
        // which is exactly the lifetime these values describe.
        private const string CompileStartedKey = "MCPForUnity.EditorState.CompileStartedUnixMs";
        private const string CompileFinishedKey = "MCPForUnity.EditorState.CompileFinishedUnixMs";
        private const string CompileCountKey = "MCPForUnity.EditorState.CompileCount";

        private static bool _domainReloadPending;
        internal static bool IsDomainReloadPending => _domainReloadPending;
        private const string ReloadBeforeKey = "MCPForUnity.EditorState.ReloadBefore";
        private const string ReloadAfterKey = "MCPForUnity.EditorState.ReloadAfter";

        private static double _lastUpdateTimeSinceStartup;
        private const double MinUpdateIntervalSeconds = 1.0; // Reduced frequency: 1s instead of 0.25s

        // State tracking to detect when snapshot actually changes (checked BEFORE building)
        private static string _lastTrackedScenePath;
        private static string _lastTrackedSceneName;
        private static Scene _lastTrackedScene;
        private static string _lastTrackedSceneEpoch;
        private static bool _lastTrackedIsFocused;
        private static bool _lastTrackedIsPlaying;
        private static bool _lastTrackedIsPaused;
        private static bool _lastTrackedIsChanging;
        private static bool _lastTrackedIsUpdating;
        private static bool _lastTrackedTestsRunning;
        private static bool _lastTrackedNativeControlUnreleased;
        private static string _lastTrackedTestsMode;
        private static string _lastTrackedTestJobId;
        private static long? _lastTrackedTestStartedMs;
        private static long? _lastTrackedTestFinishedMs;
        private static string _lastTrackedActivityPhase;
        private static long _activitySinceUnixMs;
        private static int _lastTrackedBatchLimit;

        private static JObject _cached;

        private sealed class EditorStateSnapshot
        {
            [JsonProperty("schema_version")]
            public string SchemaVersion { get; set; }

            [JsonProperty("observed_at_unix_ms")]
            public long ObservedAtUnixMs { get; set; }

            [JsonProperty("sequence")]
            public long Sequence { get; set; }

            [JsonProperty("unity")]
            public EditorStateUnity Unity { get; set; }

            [JsonProperty("editor")]
            public EditorStateEditor Editor { get; set; }

            [JsonProperty("activity")]
            public EditorStateActivity Activity { get; set; }

            [JsonProperty("compilation")]
            public EditorStateCompilation Compilation { get; set; }

            [JsonProperty("source_freshness")]
            public JObject SourceFreshness { get; set; }

            [JsonProperty("assets")]
            public EditorStateAssets Assets { get; set; }

            [JsonProperty("tests")]
            public EditorStateTests Tests { get; set; }

            [JsonProperty("native_coordination")]
            public EditorStateNativeCoordination NativeCoordination { get; set; }

            [JsonProperty("transport")]
            public EditorStateTransport Transport { get; set; }

            [JsonProperty("settings")]
            public EditorStateSettings Settings { get; set; }
        }

        private sealed class EditorStateUnity
        {
            [JsonProperty("instance_id")]
            public string InstanceId { get; set; }

            [JsonProperty("unity_version")]
            public string UnityVersion { get; set; }

            [JsonProperty("project_id")]
            public string ProjectId { get; set; }

            [JsonProperty("platform")]
            public string Platform { get; set; }

            [JsonProperty("is_batch_mode")]
            public bool? IsBatchMode { get; set; }
        }

        private sealed class EditorStateEditor
        {
            [JsonProperty("is_focused")]
            public bool? IsFocused { get; set; }

            [JsonProperty("play_mode")]
            public EditorStatePlayMode PlayMode { get; set; }

            [JsonProperty("active_scene")]
            public EditorStateActiveScene ActiveScene { get; set; }
        }

        private sealed class EditorStatePlayMode
        {
            [JsonProperty("is_playing")]
            public bool? IsPlaying { get; set; }

            [JsonProperty("is_paused")]
            public bool? IsPaused { get; set; }

            [JsonProperty("is_changing")]
            public bool? IsChanging { get; set; }
        }

        private sealed class EditorStateActiveScene
        {
            [JsonProperty("handle")]
            public JValue Handle { get; set; }

            [JsonProperty("lifetime_epoch")]
            public string LifetimeEpoch { get; set; }

            [JsonProperty("path")]
            public string Path { get; set; }

            [JsonProperty("guid")]
            public string Guid { get; set; }

            [JsonProperty("name")]
            public string Name { get; set; }
        }

        private sealed class EditorStateActivity
        {
            [JsonProperty("phase")]
            public string Phase { get; set; }

            [JsonProperty("since_unix_ms")]
            public long SinceUnixMs { get; set; }

            [JsonProperty("reasons")]
            public string[] Reasons { get; set; }
        }

        private sealed class EditorStateCompilation
        {
            [JsonProperty("latest_job")]
            public JObject LatestJob { get; set; }

            [JsonProperty("is_compiling")]
            public bool? IsCompiling { get; set; }

            [JsonProperty("is_domain_reload_pending")]
            public bool? IsDomainReloadPending { get; set; }

            [JsonProperty("last_compile_started_unix_ms")]
            public long? LastCompileStartedUnixMs { get; set; }

            [JsonProperty("last_compile_finished_unix_ms")]
            public long? LastCompileFinishedUnixMs { get; set; }

            [JsonProperty("last_domain_reload_before_unix_ms")]
            public long? LastDomainReloadBeforeUnixMs { get; set; }

            [JsonProperty("last_domain_reload_after_unix_ms")]
            public long? LastDomainReloadAfterUnixMs { get; set; }
        }

        private sealed class EditorStateAssets
        {
            [JsonProperty("is_updating")]
            public bool? IsUpdating { get; set; }

            [JsonProperty("external_changes_dirty")]
            public bool? ExternalChangesDirty { get; set; }

            [JsonProperty("external_changes_last_seen_unix_ms")]
            public long? ExternalChangesLastSeenUnixMs { get; set; }

            [JsonProperty("external_changes_dirty_since_unix_ms")]
            public long? ExternalChangesDirtySinceUnixMs { get; set; }

            [JsonProperty("external_changes_last_cleared_unix_ms")]
            public long? ExternalChangesLastClearedUnixMs { get; set; }

            [JsonProperty("refresh")]
            public EditorStateRefresh Refresh { get; set; }
        }

        private sealed class EditorStateRefresh
        {
            [JsonProperty("is_refresh_in_progress")]
            public bool? IsRefreshInProgress { get; set; }

            [JsonProperty("last_refresh_requested_unix_ms")]
            public long? LastRefreshRequestedUnixMs { get; set; }

            [JsonProperty("last_refresh_finished_unix_ms")]
            public long? LastRefreshFinishedUnixMs { get; set; }
        }

        private sealed class EditorStateTests
        {
            [JsonProperty("is_running")]
            public bool? IsRunning { get; set; }

            [JsonProperty("native_control_unreleased")]
            public bool NativeControlUnreleased { get; set; }

            [JsonProperty("mode")]
            public string Mode { get; set; }

            [JsonProperty("current_job_id")]
            public string CurrentJobId { get; set; }

            [JsonProperty("started_unix_ms")]
            public long? StartedUnixMs { get; set; }

            [JsonProperty("started_by")]
            public string StartedBy { get; set; }

            [JsonProperty("last_run")]
            public EditorStateLastRun LastRun { get; set; }
        }

        private sealed class EditorStateLastRun
        {
            [JsonProperty("finished_unix_ms")]
            public long? FinishedUnixMs { get; set; }

            [JsonProperty("result")]
            public string Result { get; set; }

            [JsonProperty("counts")]
            public object Counts { get; set; }
        }

        private sealed class EditorStateNativeCoordination
        {
            [JsonProperty("blocked")]
            public bool Blocked { get; set; }

            [JsonProperty("reason")]
            public string Reason { get; set; }

            [JsonProperty("retryable")]
            public bool Retryable { get; set; }

            [JsonProperty("recovery_action")]
            public string RecoveryAction { get; set; }

            [JsonProperty("recovery", NullValueHandling = NullValueHandling.Ignore)]
            public NativeRecoveryDetails Recovery { get; set; }
        }

        private sealed class EditorStateTransport
        {
            [JsonProperty("unity_bridge_connected")]
            public bool? UnityBridgeConnected { get; set; }

            [JsonProperty("last_message_unix_ms")]
            public long? LastMessageUnixMs { get; set; }
        }

        private sealed class EditorStateSettings
        {
            [JsonProperty("batch_execute_max_commands")]
            public int BatchExecuteMaxCommands { get; set; }
        }

        static EditorStateCache()
        {
            Initialize(() => BuildSnapshot("init"));
        }

        private static void Initialize(Func<JObject> initialSnapshot)
        {
            RegisterObservers();
            try
            {
                _observedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                _cached = initialSnapshot();
            }
            catch (Exception ex)
            {
                McpLog.Error($"[EditorStateCache] Failed to initialise: {ex.Message}\n{ex.StackTrace}");
            }
        }

        private static void RegisterObservers()
        {
            // Registration survives a failed first snapshot and remains idempotent
            // when initialization is retried. Never remove another service's callbacks.
            EditorApplication.update -= OnUpdate;
            EditorApplication.update += OnUpdate;
            EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
            UnityEditor.Compilation.CompilationPipeline.compilationStarted -= OnCompilationStarted;
            UnityEditor.Compilation.CompilationPipeline.compilationStarted += OnCompilationStarted;
            UnityEditor.Compilation.CompilationPipeline.compilationFinished -= OnCompilationFinished;
            UnityEditor.Compilation.CompilationPipeline.compilationFinished += OnCompilationFinished;
            UnityEditor.Compilation.CompilationPipeline.assemblyCompilationFinished -= OnAssemblyCompilationFinished;
            UnityEditor.Compilation.CompilationPipeline.assemblyCompilationFinished += OnAssemblyCompilationFinished;
            AssemblyReloadEvents.beforeAssemblyReload -= OnBeforeAssemblyReload;
            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeAssemblyReload;
            AssemblyReloadEvents.afterAssemblyReload -= OnAfterAssemblyReload;
            AssemblyReloadEvents.afterAssemblyReload += OnAfterAssemblyReload;
        }

        private static void OnCompilationStarted(object context)
        {
            // The running flag is per-domain; its timestamps survive reload in SessionState.
            _pipelineCompilationRunning = true;
            RecordCompilationStart(context, CompilationJobTracker.Reservation, CompilationJobTracker.Ledger, SourceFreshnessService.CompilationStarted);
            SetSessionUnixMs(CompileStartedKey, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            SessionState.SetInt(CompileCountKey, SessionState.GetInt(CompileCountKey, 0) + 1);
            ForceUpdate("compilation_started", _pipelineCompilationRunning);
        }

        internal static void RecordCompilationStart(object context, OwnedCompilationReservation owner, CompilationLedger ledger, Action invalidateSources)
        {
            // Both trackers collect termination of their previous native task in Started.
            owner.Started(context);
            ledger.Started(context);
            invalidateSources();
        }

        private static void OnCompilationFinished(object context)
        {
            _pipelineCompilationRunning = false;
            RecordCompilationFinish(context, CompilationJobTracker.Reservation, CompilationJobTracker.Ledger);
            // This edge precedes reload, so the next domain can observe the finish time.
            SetSessionUnixMs(CompileFinishedKey, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            ForceUpdate("compilation_finished", _pipelineCompilationRunning);
        }

        internal static void RecordCompilationFinish(object context, OwnedCompilationReservation owner, CompilationLedger ledger)
        {
            owner.ObserveNativeCompletion();
            ledger.ObserveNativeCompletion();
            owner.Finished(context);
            ledger.Finished(context);
        }

        private static void OnAssemblyCompilationFinished(string assembly, UnityEditor.Compilation.CompilerMessage[] messages)
        {
            CompilationJobTracker.Ledger.Assembly(assembly, messages);
            ForceUpdate("assembly_compilation_finished", _pipelineCompilationRunning);
        }

        private static void OnBeforeAssemblyReload()
        {
            // Save cancellation/failure evidence while its native task survives.
            CompilationJobTracker.ObserveNativeCompletion();
            CompilationJobTracker.Reservation.RetryCheckpointBeforeReload();
            _domainReloadPending = true;
            SetSessionUnixMs(ReloadBeforeKey, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            SessionState.EraseString(ReloadAfterKey);
            ForceUpdate("before_domain_reload");
        }

        private static void OnAfterAssemblyReload()
        {
            _domainReloadPending = false;
            SetSessionUnixMs(ReloadAfterKey, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            ForceUpdate("after_domain_reload");
        }

        private static void OnUpdate() => ObserveState(false);

        private static void ObserveState(bool force)
        {
            // Throttle to reduce overhead while keeping the snapshot fresh enough for polling clients.
            double now = EditorApplication.timeSinceStartup;
            // Use GetActualIsCompiling() to avoid isCompiling false positives (issues #549, #1276)
            bool isCompiling = GetActualIsCompiling();

            // Check for compilation edge transitions (always update on these)
            bool compilationEdge = isCompiling != _lastIsCompiling;

            if (!force && !compilationEdge && now - _lastUpdateTimeSinceStartup < MinUpdateIntervalSeconds)
            {
                return;
            }

            _lastUpdateTimeSinceStartup = now;

            // Fast state-change detection BEFORE building snapshot.
            // This avoids the expensive BuildSnapshot() call entirely when nothing changed.
            // These checks are much cheaper than building a full JSON snapshot.
            var scene = EditorSceneManager.GetActiveScene();
            string scenePath = string.IsNullOrEmpty(scene.path) ? null : scene.path;
            string sceneName = scene.name ?? string.Empty;
            bool isFocused = InternalEditorUtility.isApplicationActive;
            bool isPlaying = EditorApplication.isPlaying;
            bool isPaused = EditorApplication.isPaused;
            bool isChanging = IsPlayModeTransition;
            bool isUpdating = EditorApplication.isUpdating;
            bool testsRunning = TestRunStatus.IsRunning;
            bool nativeControlUnreleased = TestJobManager.NativeAdmissionBlocked;
            var nativeBarrier = NativeOperationBarriers.ObserveReadiness(isCompiling);
            string testsMode = TestRunStatus.Mode?.ToString();
            string testJobId = TestJobManager.CurrentJobId;
            int batchLimit = Tools.BatchExecute.GetMaxCommandsPerBatch();

            var activityPhase = "idle";
            if (testsRunning)
            {
                activityPhase = "running_tests";
            }
            else if (nativeControlUnreleased)
            {
                activityPhase = "native_test_cleanup";
            }
            else if (isCompiling)
            {
                activityPhase = "compiling";
            }
            else if (_domainReloadPending)
            {
                activityPhase = "domain_reload";
            }
            else if (isUpdating)
            {
                activityPhase = "asset_import";
            }
            else if (IsPlayModeTransition)
            {
                activityPhase = "playmode_transition";
            }
            else if (nativeBarrier.Reason != null)
            {
                activityPhase = nativeBarrier.Reason == "recovery_required" ? "native_recovery_required" : "native_job_active";
            }

            bool hasChanges =
                _cached == null
                || compilationEdge
                || _lastTrackedScenePath != scenePath
                || _lastTrackedSceneName != sceneName
                || _lastTrackedScene != scene
                || _lastTrackedSceneEpoch != ObjectHandles.Epoch
                || _lastTrackedIsFocused != isFocused
                || _lastTrackedIsPlaying != isPlaying
                || _lastTrackedIsPaused != isPaused
                || _lastTrackedIsChanging != isChanging
                || _lastTrackedIsUpdating != isUpdating
                || CaptureStateChanged()
                || _lastTrackedTestsRunning != testsRunning
                || _lastTrackedNativeControlUnreleased != nativeControlUnreleased
                || _lastTrackedNativeBarrierReason != nativeBarrier.Reason
                || !(_lastTrackedNativeRecovery?.Matches(nativeBarrier.Recovery) ?? nativeBarrier.Recovery == null)
                || _lastTrackedTestSummary != TestRunStatus.Summary
                || _lastTrackedTestsMode != testsMode
                || _lastTrackedTestJobId != testJobId
                || _lastTrackedTestStartedMs != TestRunStatus.StartedUnixMs
                || _lastTrackedTestFinishedMs != TestRunStatus.FinishedUnixMs
                || _lastTrackedActivityPhase != activityPhase
                || _lastTrackedBatchLimit != batchLimit;

            if (!hasChanges)
            {
                // No state change - skip the expensive BuildSnapshot entirely.
                // This is the key optimization that prevents the 28ms GC spikes.
                lock (LockObj)
                {
                    var refreshed = SnapshotObservation.WithLifecycle(
                        _cached,
                        JObject.FromObject(NativeCommandArbitrator.Shared.CaptureStatus()),
                        CommandResumeState.Journal.CaptureHealth(),
                        _sequence + 1
                    );
                    if (!ReferenceEquals(refreshed, _cached))
                    {
                        _cached = refreshed;
                        _sequence++;
                    }
                    _observedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    SnapshotObservation.UpdateTimestamp(_cached, _observedUnixMs);
                }
                NotifyObservers();
                return;
            }

            ForceUpdate(force ? "read" : "tick", isCompiling);
        }

        // A successful unchanged observation refreshes liveness without changing content.
        private static class SnapshotObservation
        {
            internal static JObject WithLifecycle(JObject snapshot, JObject owners, JObject journal, long sequence)
            {
                if (JToken.DeepEquals(snapshot["command_ownership"], owners) && JToken.DeepEquals(snapshot["command_resume"], journal))
                    return snapshot;
                // Preserve the expensive Unity observation and replace only bounded managed
                // diagnostics. A new source reference invalidates the publisher's content cache.
                var updated = (JObject)snapshot.DeepClone();
                updated["command_ownership"] = owners;
                updated["command_resume"] = journal;
                updated["sequence"] = sequence;
                return updated;
            }

            internal static void UpdateTimestamp(JObject snapshot, long observedAtUnixMs)
            {
                snapshot["observed_at_unix_ms"] = observedAtUnixMs;
            }
        }

        internal static void ForceUpdate(string reason, bool? compilationState = null)
        {
            lock (LockObj)
            {
                _cached = BuildSnapshotCore(reason, compilationState);
            }
            NotifyObservers();
        }

        /// <summary>
        /// Subscribe on the editor main thread; the initial snapshot and subsequent
        /// successful observations are delivered there. Disposal uses no Unity API.
        /// </summary>
        internal static IDisposable Subscribe(Action<EditorStateFrame> observer)
        {
            if (observer == null)
                throw new ArgumentNullException(nameof(observer));
            if (Thread.CurrentThread.ManagedThreadId != MainThreadId)
                throw new InvalidOperationException("Editor-state subscription requires the Unity main thread.");
            if (_cached != null && CaptureStateChanged())
                ObserveState(true);
            EditorStateFrame initial;
            lock (LockObj)
            {
                // A failed initial observation must not retain an owner that never
                // receives the disposable subscription needed to release its callback.
                initial = ObserveLocked();
                Observers.Add(observer);
                _observerSnapshot = Observers.ToArray();
            }
            try
            {
                observer(initial);
            }
            catch
            {
                lock (LockObj)
                    RemoveObserverLocked(observer);
                throw;
            }
            return new ObservationSubscription(observer);
        }

        private static bool CaptureStateChanged() =>
            (bool?)_cached["source_freshness"]?["observation_in_progress"] != SourceFreshnessService.ObservationInProgress;

        private static EditorStateFrame ObserveLocked()
        {
            // Only observation time mutates on an unchanged snapshot; content rebuilds
            // replace _cached. Serialize that content once and share immutable frames.
            if (!ReferenceEquals(_publishedSource, _cached))
            {
                _publishedContent = new EditorStateFrame.Content(Epoch, _cached);
                _publishedSource = _cached;
            }
            return _publishedContent.Observe(_cached.Value<long>("observed_at_unix_ms"));
        }

        private static void RemoveObserverLocked(Action<EditorStateFrame> observer)
        {
            if (!Observers.Remove(observer))
                return;
            _observerSnapshot = Observers.ToArray();
            if (Observers.Count == 0)
            {
                _publishedSource = null;
                _publishedContent = null;
            }
        }

        private static void NotifyObservers()
        {
            Action<EditorStateFrame>[] observers;
            EditorStateFrame snapshot;
            lock (LockObj)
            {
                observers = _observerSnapshot;
                if (observers.Length == 0)
                    return;
                snapshot = ObserveLocked();
            }
            foreach (var observer in observers)
            {
                try
                {
                    observer(snapshot);
                }
                catch (Exception ex)
                {
                    McpLog.Warn($"[EditorStateCache] Observer failed: {ex.Message}");
                }
            }
        }

        private sealed class ObservationSubscription : IDisposable
        {
            private Action<EditorStateFrame> _observer;

            internal ObservationSubscription(Action<EditorStateFrame> observer) => _observer = observer;

            public void Dispose()
            {
                var observer = Interlocked.Exchange(ref _observer, null);
                if (observer != null)
                    lock (LockObj)
                        RemoveObserverLocked(observer);
            }
        }

        private static class CompilationObservation
        {
            // Unity's AssemblyBuilder completion callback can run inside its own
            // compilation enumeration. Reentering isCompiling there mutates that
            // enumeration; use the event-tracked state only for that snapshot.
            internal static bool Read(bool? eventState, Func<bool> readNative) => eventState ?? readNative();
        }

        private static JObject BuildSnapshot(string reason) => BuildSnapshotCore(reason, null);

        private static JObject BuildSnapshotCore(string reason, bool? compilationState)
        {
            _sequence++;
            _observedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            bool isCompiling = CompilationObservation.Read(compilationState, GetActualIsCompiling);
            _lastIsCompiling = isCompiling;

            var scene = EditorSceneManager.GetActiveScene();
            string scenePath = string.IsNullOrEmpty(scene.path) ? null : scene.path;
            string sceneGuid = !string.IsNullOrEmpty(scenePath) ? AssetDatabase.AssetPathToGUID(scenePath) : null;

            bool testsRunning = TestRunStatus.IsRunning;
            bool nativeControlUnreleased = TestJobManager.NativeAdmissionBlocked;
            var nativeBarrier = NativeOperationBarriers.ObserveReadiness(isCompiling);
            var testSummary = TestRunStatus.Summary;
            var testsMode = TestRunStatus.Mode?.ToString();
            string currentJobId = TestJobManager.CurrentJobId;
            bool isFocused = InternalEditorUtility.isApplicationActive;

            var activityPhase = "idle";
            if (testsRunning)
            {
                activityPhase = "running_tests";
            }
            else if (nativeControlUnreleased)
            {
                activityPhase = "native_test_cleanup";
            }
            else if (isCompiling)
            {
                activityPhase = "compiling";
            }
            else if (_domainReloadPending)
            {
                activityPhase = "domain_reload";
            }
            else if (EditorApplication.isUpdating)
            {
                activityPhase = "asset_import";
            }
            else if (IsPlayModeTransition)
            {
                activityPhase = "playmode_transition";
            }
            else if (nativeBarrier.Reason != null)
            {
                activityPhase = nativeBarrier.Reason == "recovery_required" ? "native_recovery_required" : "native_job_active";
            }

            if (_activitySinceUnixMs == 0 || activityPhase != _lastTrackedActivityPhase)
                _activitySinceUnixMs = _observedUnixMs;

            var snapshot = new EditorStateSnapshot
            {
                SchemaVersion = "unity-mcp/editor_state@2",
                ObservedAtUnixMs = _observedUnixMs,
                Sequence = _sequence,
                Unity = new EditorStateUnity
                {
                    InstanceId = null,
                    UnityVersion = Application.unityVersion,
                    ProjectId = null,
                    Platform = Application.platform.ToString(),
                    IsBatchMode = Application.isBatchMode,
                },
                Editor = new EditorStateEditor
                {
                    IsFocused = isFocused,
                    PlayMode = new EditorStatePlayMode
                    {
                        IsPlaying = EditorApplication.isPlaying,
                        IsPaused = EditorApplication.isPaused,
                        IsChanging = IsPlayModeTransition,
                    },
                    ActiveScene = new EditorStateActiveScene
                    {
                        Handle = scene.IsValid() ? UnityJsonSerializer.SceneHandle(scene) : null,
                        LifetimeEpoch = ObjectHandles.Epoch,
                        Path = scenePath,
                        Guid = sceneGuid,
                        Name = scene.name ?? string.Empty,
                    },
                },
                Activity = new EditorStateActivity
                {
                    Phase = activityPhase,
                    SinceUnixMs = _activitySinceUnixMs,
                    Reasons = new[] { reason },
                },
                Compilation = new EditorStateCompilation
                {
                    LatestJob = CompilationJobTracker.Ledger.Summary(),
                    IsCompiling = isCompiling,
                    IsDomainReloadPending = _domainReloadPending,
                    LastCompileStartedUnixMs = GetSessionUnixMs(CompileStartedKey),
                    LastCompileFinishedUnixMs = GetSessionUnixMs(CompileFinishedKey),
                    LastDomainReloadBeforeUnixMs = GetSessionUnixMs(ReloadBeforeKey),
                    LastDomainReloadAfterUnixMs = GetSessionUnixMs(ReloadAfterKey),
                },
                SourceFreshness = SourceFreshnessService.Cached(),
                Assets = new EditorStateAssets
                {
                    IsUpdating = EditorApplication.isUpdating,
                    ExternalChangesDirty = false,
                    ExternalChangesLastSeenUnixMs = null,
                    ExternalChangesDirtySinceUnixMs = null,
                    ExternalChangesLastClearedUnixMs = null,
                    Refresh = new EditorStateRefresh
                    {
                        IsRefreshInProgress = false,
                        LastRefreshRequestedUnixMs = null,
                        LastRefreshFinishedUnixMs = null,
                    },
                },
                Tests = new EditorStateTests
                {
                    IsRunning = testsRunning,
                    NativeControlUnreleased = nativeControlUnreleased,
                    Mode = testsMode,
                    CurrentJobId = string.IsNullOrEmpty(currentJobId) ? null : currentJobId,
                    StartedUnixMs = TestRunStatus.StartedUnixMs,
                    // Only TestRunnerService marks this execution active, including reload resume.
                    StartedBy = testsRunning ? "mcp" : null,
                    LastRun = TestRunStatus.FinishedUnixMs.HasValue
                        ? new EditorStateLastRun
                        {
                            FinishedUnixMs = TestRunStatus.FinishedUnixMs,
                            Result = testSummary?.ResultState?.ToLowerInvariant() ?? "unknown",
                            Counts =
                                testSummary == null
                                    ? null
                                    : new
                                    {
                                        total = testSummary.Total,
                                        passed = testSummary.Passed,
                                        failed = testSummary.Failed,
                                        skipped = testSummary.Skipped,
                                        inconclusive = testSummary.Inconclusive,
                                    },
                        }
                        : null,
                },
                NativeCoordination = new EditorStateNativeCoordination
                {
                    Blocked = nativeBarrier.Reason != null,
                    Reason = nativeBarrier.Reason,
                    Retryable = nativeBarrier.Reason != null && nativeBarrier.Retryable,
                    RecoveryAction = nativeBarrier.RecoveryAction,
                    Recovery = nativeBarrier.Recovery,
                },
                Transport = new EditorStateTransport { UnityBridgeConnected = null, LastMessageUnixMs = null },
                Settings = new EditorStateSettings { BatchExecuteMaxCommands = Tools.BatchExecute.GetMaxCommandsPerBatch() },
            };

            // Record from the same captured values that produced this snapshot.
            // Callback-driven rebuilds then avoid a duplicate rebuild on the next
            // unchanged tick, and short completed test runs are still observed.
            _lastTrackedScenePath = scenePath;
            _lastTrackedSceneName = snapshot.Editor.ActiveScene.Name;
            _lastTrackedScene = scene;
            _lastTrackedSceneEpoch = snapshot.Editor.ActiveScene.LifetimeEpoch;
            _lastTrackedIsFocused = isFocused;
            _lastTrackedIsPlaying = snapshot.Editor.PlayMode.IsPlaying == true;
            _lastTrackedIsPaused = snapshot.Editor.PlayMode.IsPaused == true;
            _lastTrackedIsChanging = snapshot.Editor.PlayMode.IsChanging == true;
            _lastTrackedIsUpdating = snapshot.Assets.IsUpdating == true;
            _lastTrackedTestsRunning = testsRunning;
            _lastTrackedNativeControlUnreleased = nativeControlUnreleased;
            _lastTrackedNativeBarrierReason = nativeBarrier.Reason;
            _lastTrackedNativeRecovery = nativeBarrier.Recovery;
            _lastTrackedTestSummary = testSummary;
            _lastTrackedTestsMode = testsMode;
            _lastTrackedTestJobId = currentJobId;
            _lastTrackedTestStartedMs = TestRunStatus.StartedUnixMs;
            _lastTrackedTestFinishedMs = TestRunStatus.FinishedUnixMs;
            _lastTrackedActivityPhase = activityPhase;
            _lastTrackedBatchLimit = snapshot.Settings.BatchExecuteMaxCommands;
            var content = JObject.FromObject(snapshot);
            content["command_ownership"] = JObject.FromObject(NativeCommandArbitrator.Shared.CaptureStatus());
            content["command_resume"] = CommandResumeState.Journal.CaptureHealth();
            return content;
        }

        public static JObject GetSnapshot()
        {
            // A background Editor may not tick between a native admission change and
            // this RPC. Observe on the main thread before returning the cached content.
            if (Thread.CurrentThread.ManagedThreadId == MainThreadId)
                ObserveState(true);
            lock (LockObj)
            {
                // Defensive: if something went wrong early, rebuild once.
                if (_cached == null)
                {
                    _cached = BuildSnapshot("rebuild");
                }

                // Always return a fresh clone to prevent mutation bugs.
                // The main GC optimization comes from state-change detection (OnUpdate)
                // which prevents unnecessary _cached rebuilds, not from caching the clone.
                return (JObject)_cached.DeepClone();
            }
        }

        /// <summary>
        /// Compilations begun this editor session, surviving domain reloads. Callers
        /// that trigger a compile snapshot this first, then wait for it to move — the
        /// only signal that separates "a compile ran" from "one never started", which
        /// <see cref="GetActualIsCompiling"/> reads as idle either way.
        /// </summary>
        internal static int CompileCount => SessionState.GetInt(CompileCountKey, 0);

        internal static long? GetSessionUnixMs(string key)
        {
            string raw = SessionState.GetString(key, string.Empty);
            return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long value) ? value : (long?)null;
        }

        // SessionState has no long overload, so these round-trip through an
        // invariant string rather than losing precision through int or float.
        internal static void SetSessionUnixMs(string key, long value) => SessionState.SetString(key, value.ToString(CultureInfo.InvariantCulture));

        // Set/cleared by the CompilationPipeline.compilationStarted/Finished events
        // subscribed in the static ctor. NOTE: CompilationPipeline.isCompiling does not
        // exist on the supported Unity range (verified by reflection probe on 2021.3 and
        // 6000.4 — neither public nor non-public), so the reflection this replaced never
        // resolved and always fell back to the raw signal.
        private static bool _pipelineCompilationRunning;

        /// <summary>
        /// Returns the actual compilation state, working around known Unity quirks where
        /// EditorApplication.isCompiling reports false positives while no compilation is
        /// running: a recompile deferred by Recompile-After-Finished-Playing keeps it true
        /// for the whole play session (issue #549), and a project holding
        /// EditorApplication.LockReloadAssemblies keeps it true until the lock is released
        /// (issue #1276). In both cases the event-tracked pipeline flag is authoritative.
        /// </summary>
        internal static bool GetActualIsCompiling()
        {
            // If EditorApplication.isCompiling is false, Unity is definitely not compiling
            if (!EditorApplication.isCompiling)
            {
                return false;
            }

            // Otherwise trust the event-tracked pipeline state: isCompiling stays true for as
            // long as an assembly reload is deferred, with no compilation actually running.
            return _pipelineCompilationRunning;
        }
    }
}

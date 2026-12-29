using System;
using System.Globalization;
using System.IO;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services.Transport;
using MCPForUnity.Runtime.PlayScenarios;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Services.PlayScenarios
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal static class PlayScenarioEditorClock
    {
        // Stopwatch timestamps and SessionState survive the same Editor domain reloads.
        // Keep the original UTC offset so a reload also counts the time spent reloading.
        private const string Key = "MCPForUnity.PlayScenario.ClockOffsetMs";
        private static readonly PlayScenarioClock Clock = Restore();
        internal static long Now => Clock.Now;

        private static PlayScenarioClock Restore()
        {
            if (long.TryParse(SessionState.GetString(Key, ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out long offset))
                return new PlayScenarioClock(offset);
            var clock = new PlayScenarioClock();
            SessionState.SetString(Key, clock.Offset.ToString(CultureInfo.InvariantCulture));
            return clock;
        }
    }

    /// <summary>Owns editor subscriptions and the single current job across Play-entry reloads.</summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    [InitializeOnLoad]
    public static class PlayScenarioService
    {
        private const string SessionKey = "MCPForUnity.PlayScenario.V1";
        private static PlayScenarioEngine _engine;
        private static PlayScenarioLogBuffer _logs;
        private static Application.LogCallback _logCallback;
        private static bool _attached;
        private static IDisposable _playRequest;
        private static PlayScenarioEditorFramePump _framePump;
        private static bool _finalized;
        private static string _restoreReportError;
        private static long _retryRestoreAt;
        private static bool _suppressCapture;
        private static int _processedUnexpectedLogCount;
        private static PlayScenarioFailureCapture _failureCapture;
        internal static int ActiveSubscriptionCount =>
            _attached ? 5
            : _restoreReportError == null ? 0
            : 1;
        private static readonly PlayScenarioSessionCheckpoint Checkpoint = new(SessionKey, typeof(PlayScenarioRun), "scenario");
        private static int _savedRevision;
        private static long _savedPollRevision;
        private static long _savedLogRevision;
        private static long _checkpointAt;
        private static string _activityJobId;
        private static int _activityRevision = -1;
        private static bool _activityFinalized;
        private static bool? _activityResourcesReleased;
        private static string _storeRoot;
        private static PlayScenarioStore Store => new PlayScenarioStore(_storeRoot ??= Path.GetDirectoryName(Application.dataPath));
        private static long Now => PlayScenarioEditorClock.Now;

        static PlayScenarioService() => Restore();

        private static void Restore()
        {
            string saved = SessionState.GetString(SessionKey, "");
            if (string.IsNullOrEmpty(saved))
                return;
            PlayScenarioEngine restored;
            try
            {
                JObject checkpoint = Checkpoint.Read(saved);
                var state = checkpoint.ToObject<PlayScenarioRun>(JsonSerializer.Create());
                if (state == null)
                    return;
                PlayScenarioSessionCheckpoint.RestoreDetailBudget(checkpoint, state);
                restored = CreateEngine(state);
            }
            catch (Exception exception)
            {
                Detach();
                _failureCapture?.Dispose();
                _failureCapture = null;
                _logs = null;
                _engine?.Release();
                _engine = null;
                SessionState.EraseString(SessionKey);
                Checkpoint.Forget();
                Debug.LogWarning("MCP play scenario restore failed: " + exception.Message);
                return;
            }
            Detach();
            _failureCapture?.Dispose();
            _failureCapture = null;
            _logs = null;
            _processedUnexpectedLogCount = 0;
            _engine = restored;
            _finalized = !_engine.Running;
            if (!_finalized)
                RestoreRunningJob();
        }

        private static void RestoreRunningJob()
        {
            PlayScenarioRun state = _engine.State;
            PlayScenarioRun published;
            try
            {
                // A terminal report can be newer than this checkpoint. Until it can be read, retain ownership without dispatching work.
                published = FindPublishedReport(state.JobId);
                if (published != null && (published.Status == "running" || published.StartedUnixMs != state.StartedUnixMs))
                    throw new InvalidDataException("The stored report does not identify the completed run.");
            }
            catch (Exception exception)
            {
                if (_restoreReportError == null)
                    EditorApplication.update += RetryRestore;
                _restoreReportError = PlayScenarioEngine.Bounded("Recovery is waiting to read the job report. " + exception.Message, 1024);
                _retryRestoreAt = Now + 5000;
                return;
            }
            StopRestoreRetry();
            if (published != null)
            {
                _engine = CreateEngine(published);
                _finalized = true;
            }
            else
            {
                // A confirmed missing report is normal for an unfinished run, including after directory access recovers.
                Attach();
                if (state.Phase != "starting")
                    _engine.Interrupt("Assembly reload interrupted scenario execution; effects were not replayed.", Now);
            }
            try
            {
                Synchronize(true);
            }
            catch (Exception exception)
            {
                // The previous pointer and any published terminal report still identify this job on the next reload.
                Debug.LogWarning("MCP play scenario could not refresh its restored checkpoint: " + exception.Message);
            }
            if (_engine.Running && !state.PlayRequested)
                _playRequest = EditorMainThreadWakeup.Schedule(RequestPlay);
        }

        private static void RetryRestore()
        {
            if (_restoreReportError != null && Now >= _retryRestoreAt)
                RestoreRunningJob();
        }

        private static void StopRestoreRetry()
        {
            if (_restoreReportError == null)
                return;
            EditorApplication.update -= RetryRestore;
            _restoreReportError = null;
        }

        internal static void AppendActivity(System.Collections.Generic.List<OperationActivityRow> rows)
        {
            if (_engine != null)
                rows.Add(OperationActivity.ScenarioRow(_engine.State, _finalized));
        }

        internal static bool IsBusy =>
            (_engine != null && (!_finalized || _engine.Running || _engine.State.RunnerResourcesReleased == false)) || _failureCapture?.Pending == true;

        internal static NativeRecoveryDetails CleanupRecovery =>
            _finalized && _engine?.Running == false && _engine.State.RunnerResourcesReleased == false
                ? new NativeRecoveryDetails(
                    "play_scenario",
                    "cleanup_failed",
                    "scenario_resources_unreleased",
                    "restart_required",
                    "inspect_native_work_then_restart_editor",
                    "The scenario finished without confirming release of its runner resources. Inspect the job's cleanup and report errors, then restart the Editor before starting native work.",
                    jobId: _engine.State.JobId
                )
                : null;

        internal static bool HasForeignNativeOwner(string startingJobId) =>
            IsBusy
            && !(
                _restoreReportError == null
                && startingJobId != null
                && _engine?.Running == true
                && _engine.State.Phase == "starting"
                && _engine.State.JobId == startingJobId
            );

        public static object Start(string name, int repeatCount, int timeoutSeconds, string jobId, string sourceRevision = null, string dataset = null)
        {
            PlayScenarioDefinition.ValidateName(name);
            if (dataset != null)
                PlayScenarioDefinition.ValidateName(dataset);
            return StartCore(name, null, repeatCount, timeoutSeconds, jobId, sourceRevision, dataset);
        }

        internal static object Start(PlayScenarioDefinition definition, int repeatCount, int timeoutSeconds, string jobId, string sourceRevision = null)
        {
            if (definition == null)
                throw new ArgumentNullException(nameof(definition));
            return StartCore(definition.Name, definition, repeatCount, timeoutSeconds, jobId, sourceRevision, null);
        }

        internal static void ValidateSourceRevision(string sourceRevision)
        {
            PlayScenarioReproduction.ValidateSourceRevision(sourceRevision);
        }

        private static object StartCore(
            string name,
            PlayScenarioDefinition frozen,
            int repeatCount,
            int timeoutSeconds,
            string jobId,
            string sourceRevision,
            string dataset
        )
        {
            ValidateSourceRevision(sourceRevision);
            if (jobId != null)
            {
                PlayScenarioRun previous;
                try
                {
                    previous = _engine?.State.JobId == jobId ? _engine.State : Store.FindReportForStart(jobId);
                }
                catch (InvalidOperationException exception)
                {
                    return new ErrorResponse(exception.Message);
                }
                if (previous != null)
                {
                    if (
                        !MatchesRequestedScenario(previous, name, dataset, frozen)
                        || previous.RepeatCount != repeatCount
                        || previous.DeadlineUnixMs - previous.StartedUnixMs != timeoutSeconds * 1000L
                        || previous.Reproduction?.SourceRevision != sourceRevision
                    )
                        return new ErrorResponse("job_id already belongs to a different run request.");
                    return new SuccessResponse("Existing scenario job.", Snapshot(previous));
                }
            }
            string suiteChildId = frozen == null ? null : jobId;
            ErrorResponse RefusedBeforeStart(string reason, object details = null)
            {
                var evidence = details == null ? new JObject() : JObject.FromObject(details, JsonSerializer.Create());
                evidence["scenario_job_created"] = false;
                evidence["requested_job_id"] = jobId;
                return new ErrorResponse(reason, evidence);
            }
            if (PlayScenarioSuiteService.HasForeignNativeOwner(suiteChildId) || IsBusy)
                return RefusedBeforeStart("play_scenario_busy", new { job_id = _engine?.State.JobId });
            if (!PlayModeReadiness.IsEditorStable)
                return RefusedBeforeStart("Wait for the editor to finish compiling, importing or changing Play Mode.");
            if (NativeOperationBarriers.TryGetScenarioBlocker(null, suiteChildId, out var blocker))
                return RefusedBeforeStart(blocker.Reason, blocker.Recovery);
            // A terminal checkpoint is the last copy of this ID if both report and receipt writes failed.
            var previousState = _engine?.State;
            if (previousState?.ReportError != null && previousState.ReportPath == null && RememberUnpublishedJob(previousState) is string storageError)
                return RefusedBeforeStart(storageError);
            PlayScenarioRun state;
            try
            {
                var definition = frozen ?? PlayScenarioParameters.Materialize(Store.Get(name), dataset);
                state = PlayScenarioReportBudget.CreateRun(definition, jobId ?? Guid.NewGuid().ToString("N"), repeatCount, timeoutSeconds, Now, player: false);
            }
            catch (Exception exception)
                when (exception is ArgumentException
                    || exception is IOException
                    || exception is InvalidDataException
                    || exception is UnauthorizedAccessException
                    || exception is InvalidOperationException
                    || exception is JsonException
                )
            {
                return RefusedBeforeStart(exception.Message);
            }
            state.RequestedName = name;
            state.RequestedDataset = dataset;
            state.Reproduction.UnityVersion = Application.unityVersion;
            state.Reproduction.SourceRevision = sourceRevision;
            state.Reproduction.Environment = new PlayScenarioEnvironmentCapture().CaptureOnce();
            try
            {
                state.Reproduction.PackageVersion = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(PlayScenarioService).Assembly)?.version;
            }
            catch (Exception)
            {
                // A missing package registration must not prevent execution in an embedded project.
            }
            var previousEngine = _engine;
            bool previousFinalized = _finalized;
            bool previousSuppressCapture = _suppressCapture;
            int previousProcessedLogs = _processedUnexpectedLogCount;
            var previousCapture = _failureCapture;
            var previousLogs = _logs;
            string previousActivityJobId = _activityJobId;
            int previousActivityRevision = _activityRevision;
            bool previousActivityFinalized = _activityFinalized;
            bool? previousActivityResourcesReleased = _activityResourcesReleased;
            try
            {
                _engine = CreateEngine(state);
                _failureCapture = null;
                _processedUnexpectedLogCount = 0;
                _finalized = false;
                _suppressCapture = false;
                Attach();
                if (EditorApplication.isPlaying)
                    _engine.EnteredPlayMode();
                // Prepare all fallible work before publishing the durable checkpoint.
                var response = new SuccessResponse("Scenario job started.", Snapshot(state));
                if (!EditorApplication.isPlaying)
                    _playRequest = EditorMainThreadWakeup.Schedule(RequestPlay);
                Synchronize(true);
                try
                {
                    previousCapture?.Dispose();
                }
                catch (Exception)
                {
                    // Admission is already committed; an old capture cannot undo it.
                }
                return response;
            }
            catch
            {
                Detach();
                if (_failureCapture != previousCapture)
                    _failureCapture?.Dispose();
                _failureCapture = previousCapture;
                _logs = previousLogs;
                if (_engine != previousEngine)
                    _engine?.Release();
                _engine = previousEngine;
                _finalized = previousFinalized;
                _suppressCapture = previousSuppressCapture;
                _processedUnexpectedLogCount = previousProcessedLogs;
                _activityJobId = previousActivityJobId;
                _activityRevision = previousActivityRevision;
                _activityFinalized = previousActivityFinalized;
                _activityResourcesReleased = previousActivityResourcesReleased;
                OperationActivity.Invalidate();
                throw;
            }
        }

        private static bool MatchesRequestedScenario(PlayScenarioRun previous, string name, string dataset, PlayScenarioDefinition frozen)
        {
            if (previous.RequestedName != null)
            {
                if (previous.RequestedName != name || previous.RequestedDataset != dataset)
                    return false;
            }
            else
            {
                // Older reports stored only the effective name. The separator can also occur in literal names and in either selector.
                if (dataset != null || previous.Scenario.Name != name || (frozen == null && name.Contains("--")))
                    return false;
            }
            return frozen == null || previous.Reproduction?.DefinitionHash == PlayScenarioReproduction.Hash(frozen);
        }

        private static PlayScenarioEngine CreateEngine(PlayScenarioRun state)
        {
            return new PlayScenarioEngine(
                state,
                new UnityPlayScenarioHost(state.Scenario.LogPolicy, state.Scenario.UsesExplicitSceneSemantics),
                CaptureFailure,
                DrainAndApplyErrors,
                new UnityPlayScenarioResources(),
                new PlayScenarioStepObserver((step, png) => Store.SaveCheckpointScreenshot(state.JobId, step, png), () => !EditorApplication.isPaused)
            );
        }

        private static void CaptureFailure(PlayScenarioRun state, PlayScenarioStep step, long now)
        {
            if (state.FailureDiagnostics != null)
                return;
            // Consume the primary operation's logs before cleanup starts, so they are not
            // subsequently mislabeled as fresh cleanup failures.
            _logs?.DrainTo(state);
            _processedUnexpectedLogCount = state.UnexpectedLogCount;
            state.FailureDiagnostics = UnityPlayScenarioDiagnostics.DescribeFailure(state, step, now);
            _failureCapture = new PlayScenarioFailureCapture(state, Store, now, _suppressCapture);
        }

        private static void DrainAndApplyErrors()
        {
            if (_engine == null)
                return;
            _logs?.DrainTo(_engine.State);
            if (_engine.State.UnexpectedLogCount <= _processedUnexpectedLogCount)
                return;
            _processedUnexpectedLogCount = _engine.State.UnexpectedLogCount;
            _engine.ObserveUnexpectedError(_engine.State.LastUnexpectedLogError ?? _engine.State.UnexpectedLogError, Now);
        }

        public static object Status(string jobId)
        {
            PlayScenarioRun state = Find(jobId);
            return state == null ? new ErrorResponse("play_scenario_job_not_found") : new SuccessResponse("Scenario job status.", Snapshot(state));
        }

        internal static object CoordinationStatus(string jobId)
        {
            PlayScenarioRun state = Find(jobId);
            if (state == null)
                return new ErrorResponse("play_scenario_job_not_found");
            if (ReferenceEquals(state, _engine?.State) && (_engine.Running || !_finalized))
            {
                _logs?.DrainTo(state);
                return new SuccessResponse(
                    "Scenario job status.",
                    new JObject
                    {
                        ["job_id"] = state.JobId,
                        ["status"] = "running",
                        ["runner_resources_released"] = false,
                    }
                );
            }
            return new SuccessResponse("Scenario job status.", Snapshot(state));
        }

        internal static object EditorStatus(string jobId) => ProjectEditorStatus(jobId, null);

        internal static object ProjectEditorStatus(string jobId, PlayScenarioEditorSnapshot.Projection projection)
        {
            PlayScenarioRun state = Find(jobId);
            return state == null
                ? new ErrorResponse("play_scenario_job_not_found")
                : new SuccessResponse("Scenario job status.", new PlayScenarioEditorSnapshot(SnapshotCore(state, true, projection)));
        }

        public static object Cancel(string jobId)
        {
            if (_engine?.State.JobId == jobId)
            {
                if (_restoreReportError != null)
                    return new ErrorResponse(_restoreReportError, Snapshot(_engine.State));
                DrainAndApplyErrors();
                _engine.Cancel(Now);
                Synchronize(true);
                return new SuccessResponse("Scenario job cancellation processed.", Snapshot(_engine.State));
            }
            return Status(jobId);
        }

        private static PlayScenarioRun Find(string jobId)
        {
            if (_engine?.State.JobId == jobId)
                return _engine.State;
            return FindPublishedReport(jobId);
        }

        private static PlayScenarioRun FindPublishedReport(string jobId)
        {
            try
            {
                return Store.GetReport(jobId);
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }
        }

        private static JObject Snapshot(PlayScenarioRun state) => SnapshotCore(state, false);

        private static JObject SnapshotCore(PlayScenarioRun state, bool forEditor, PlayScenarioEditorSnapshot.Projection projection = null)
        {
            if (ReferenceEquals(state, _engine?.State))
                _logs?.DrainTo(state);
            var snapshot =
                projection != null ? PlayScenarioEditorSnapshot.Header(state)
                : forEditor ? PlayScenarioEditorSnapshot.FromState(state)
                : JObject.FromObject(state, JsonSerializer.Create());
            if (ReferenceEquals(state, _engine?.State) && _restoreReportError != null)
            {
                snapshot["phase"] = "recovering_report";
                snapshot["report_error"] = _restoreReportError;
                snapshot["runner_resources_released"] = false;
            }
            if (ReferenceEquals(state, _engine?.State) && !_engine.Running && !_finalized)
            {
                // Publish a terminal outcome only after optional evidence and report saving finish.
                // Otherwise the Editor/CLI can stop observing before the final report exists.
                if (!forEditor)
                    snapshot["pending_status"] = state.Status;
                snapshot["status"] = "running";
                snapshot["phase"] = "finalizing";
                snapshot["runner_resources_released"] = false;
            }
            return projection?.Update(state, snapshot) ?? snapshot;
        }

        private static void RequestPlay() => RequestPlayCore(() => Synchronize(true), () => EditorApplication.isPlaying = true);

        internal static void RequestPlayCore(Action checkpoint, Action enterPlay)
        {
            if (_restoreReportError != null || _engine?.Running != true || _engine.State.Phase != "starting")
                return;
            if (Now >= _engine.State.DeadlineUnixMs)
            {
                Tick();
                return;
            }
            if (_engine.State.PlayRequested || EditorApplication.isPlayingOrWillChangePlaymode)
                return;
            if (!CanContinueStart())
            {
                Synchronize(true);
                return;
            }
            var owner = _engine;
            owner.State.PlayRequested = true;
            checkpoint();
            // Synchronization drains logs and persists the reservation. It can finish the
            // job or consume the rest of the startup budget before the setter runs.
            if (_engine != owner || !owner.Running || owner.State.Phase != "starting")
                return;
            if (Now >= owner.State.DeadlineUnixMs)
            {
                owner.State.PlayRequested = false;
                Tick();
                return;
            }
            try
            {
                enterPlay();
            }
            catch (Exception exception)
            {
                _engine.Interrupt("Could not enter Play Mode: " + exception.Message, Now);
                Synchronize(true);
            }
        }

        private static bool CanContinueStart()
        {
            string jobId = _engine.State.JobId;
            if (!NativeOperationBarriers.TryGetScenarioBlocker(jobId, jobId, out var blocker))
                return true;
            _engine.Interrupt("Play Mode entry blocked: " + blocker.Reason, Now);
            return false;
        }

        private static void Tick() => TickEngine(false);

        private static void TickPlayerFrame()
        {
            if (_engine?.RequiresPlayerFrameEvaluation == true)
                TickEngine(true);
        }

        private static void StopFramePump()
        {
            if (_framePump != null)
                _framePump.Stop();
            _framePump = null;
        }

        private static void TickEngine(bool playerFrame)
        {
            if (_engine == null || _restoreReportError != null)
                return;
            _failureCapture?.Tick(Now);
            DrainAndApplyErrors();
            if (_failureCapture?.Pending == true)
            {
                StopFramePump();
                Synchronize(false);
                return;
            }
            if (_engine.Running)
            {
                try
                {
                    bool ready = EditorApplication.isPlaying && !EditorApplication.isPaused && PlayModeReadiness.IsEditorStable;
                    // A user or another callback may have entered Play after reservation. Sample
                    // ownership on a stable update, after all Play transition observers have run.
                    if (ready && _engine.State.Phase == "starting" && CanContinueStart())
                        EnterExecution();
                    bool measured = _engine.RequiresPlayerFrameEvaluation;
                    if (ready && measured && _framePump == null)
                        _framePump = PlayScenarioEditorFramePump.Begin(TickPlayerFrame);
                    // Editor updates still service wall-clock deadlines while paused. Evaluate a measured action
                    // only inside the Player loop, whose frame counters exclude EditorApplication.update work.
                    _engine.Tick(Now, ready && (playerFrame || !measured));
                }
                catch (Exception exception)
                {
                    _engine.Interrupt("Scenario runner failed: " + exception.Message, Now);
                }
            }
            if (!_engine.RequiresPlayerFrameEvaluation)
                StopFramePump();
            DrainAndApplyErrors();
            Synchronize(false);
        }

        private static void EnterExecution()
        {
            _engine.EnteredPlayMode();
            // Only "starting" resumes after a domain reload. Commit its exit before dispatching the first effect.
            Synchronize(true);
        }

        private static void PlayModeChanged(PlayModeStateChange state)
        {
            if (_engine?.Running != true)
                return;
            if (state == PlayModeStateChange.ExitingPlayMode || state == PlayModeStateChange.EnteredEditMode)
            {
                _suppressCapture = true;
                _failureCapture?.Stop("Play Mode ended before a screenshot became available.");
                _engine.Interrupt("Play Mode stopped before the scenario finished.", Now);
            }
            Synchronize(true);
        }

        private static void BeforeReload()
        {
            _suppressCapture = true;
            _failureCapture?.Stop("Assembly reload interrupted screenshot capture.");
            if (_engine?.Running == true && _engine.State.Phase != "starting")
                _engine.Interrupt("Assembly reload interrupted scenario execution; effects were not replayed.", Now);
            Synchronize(true);
            Detach();
            _engine?.Release();
        }

        private static void Quit()
        {
            _suppressCapture = true;
            _failureCapture?.Stop("Editor shutdown interrupted screenshot capture.");
            _engine?.Interrupt("Editor is quitting.", Now);
            Synchronize(true);
            Detach();
        }

        private static void Attach()
        {
            if (_attached)
                return;
            _attached = true;
            _logs = new PlayScenarioLogBuffer(_engine.State.Scenario.LogPolicy);
            PlayScenarioLogBuffer capture = _logs;
            _logCallback = (message, stack, type) => capture.Add(Now, type.ToString(), message, stack);
            Application.logMessageReceivedThreaded += _logCallback;
            EditorApplication.update += Tick;
            EditorApplication.playModeStateChanged += PlayModeChanged;
            AssemblyReloadEvents.beforeAssemblyReload += BeforeReload;
            EditorApplication.quitting += Quit;
        }

        private static void Detach()
        {
            StopRestoreRetry();
            StopFramePump();
            if (!_attached)
                return;
            _attached = false;
            Application.logMessageReceivedThreaded -= _logCallback;
            _logCallback = null;
            _logs?.Close();
            EditorApplication.update -= Tick;
            _playRequest?.Dispose();
            _playRequest = null;
            EditorApplication.playModeStateChanged -= PlayModeChanged;
            AssemblyReloadEvents.beforeAssemblyReload -= BeforeReload;
            EditorApplication.quitting -= Quit;
        }

        private static void ObserveActivityChange()
        {
            if (_engine == null)
                return;
            if (
                _activityJobId == _engine.State.JobId
                && _activityRevision == _engine.Revision
                && _activityFinalized == _finalized
                && _activityResourcesReleased == _engine.State.RunnerResourcesReleased
            )
                return;
            _activityJobId = _engine.State.JobId;
            _activityRevision = _engine.Revision;
            _activityFinalized = _finalized;
            _activityResourcesReleased = _engine.State.RunnerResourcesReleased;
            OperationActivity.Invalidate();
        }

        private static string RememberUnpublishedJob(PlayScenarioRun state)
        {
            try
            {
                Store.RememberUnpublishedJob(state.JobId);
                return null;
            }
            catch (Exception exception)
            {
                return PlayScenarioEngine.Bounded("Could not retain completed job_id " + state.JobId + ": " + exception.Message, 1024);
            }
        }

        private static void Synchronize(bool force)
        {
            if (_engine == null)
                return;
            DrainAndApplyErrors();
            ObserveActivityChange();
            long now = Now;
            if (!_engine.Running && !_finalized)
            {
                _logs?.Close();
                DrainAndApplyErrors();
                ObserveActivityChange();
                if (_failureCapture?.Pending == true)
                    return;
                Detach();
                _failureCapture?.Dispose();
                _failureCapture = null;
                _logs = null;
                _engine.Release();
                _engine.State.RunnerResourcesReleased = _engine.State.RunnerResourcesReleased != false && !_attached && _logCallback == null;
                _finalized = true;
                ObserveActivityChange();
                try
                {
                    Store.SaveReport(_engine.State, deferCleanupError: true, ownsCoordinator: true);
                }
                catch (Exception exception)
                {
                    var state = _engine.State;
                    state.ReportError = PlayScenarioEngine.Bounded(exception.Message, 2048);
                    if (state.ReportPath == null && RememberUnpublishedJob(state) is string storageError)
                        state.ReportError = PlayScenarioEngine.Bounded(exception.Message, 1024) + " " + storageError;
                }
                force = true;
            }
            long logRevision = _logs?.DrainedRevision ?? 0;
            if (
                !force
                && _savedRevision == _engine.Revision
                && (now < _checkpointAt || (_savedPollRevision == _engine.PollRevision && _savedLogRevision == logRevision))
            )
                return;
            Checkpoint.Write(_engine.State, _engine.State.Scenario);
            _savedRevision = _engine.Revision;
            _savedPollRevision = _engine.PollRevision;
            _savedLogRevision = logRevision;
            _checkpointAt = now + 1000;
        }
    }
}

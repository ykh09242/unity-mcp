using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditor.SceneManagement;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MCPForUnity.Editor.Services
{
    internal sealed class TestDiscoveryPage : PaginationResponse<Dictionary<string, string>>
    {
        [JsonProperty("snapshot", NullValueHandling = NullValueHandling.Ignore)]
        public string Snapshot { get; set; }
    }

    internal sealed class InvalidDiscoverySnapshotException : Exception
    {
        internal InvalidDiscoverySnapshotException()
            : base("Test discovery changed or the snapshot expired. Restart at cursor 0 without a snapshot.") { }
    }

    internal sealed class TestCaseSelectionException : Exception
    {
        internal string Code { get; }

        internal TestCaseSelectionException(string code, string hint)
            : base(hint) => Code = code;
    }

    /// <summary>
    /// Concrete implementation of <see cref="ITestRunnerService"/>.
    /// Coordinates Unity Test Runner operations and produces structured results.
    /// </summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal sealed class TestRunnerService : ITestRunnerService, IBudgetedTestDiscovery, ITestSceneSavePolicy, IErrorCallbacks, IDisposable
    {
        private static readonly TestMode[] AllModes = { TestMode.EditMode, TestMode.PlayMode };
        internal static Func<ExecutionSettings, string> ExecuteForTests = null;
        internal static Func<double> ProgressClockForTests = null;
        private const int ProgressVisitLimit = 10000;
        private const int ProgressDepthLimit = 256;
        private const double ProgressSecondsLimit = 0.02;

        private readonly TestRunnerApi _testRunnerApi;
        private readonly Action<TestMode, Action<ITestAdaptor>> _retrieveTestList;
        private readonly TimeSpan _retrievalTimeout;
        private readonly Action<CancellationTokenSource> _observeDiscoveryBudget;
        private readonly SemaphoreSlim _operationLock = new SemaphoreSlim(1, 1);
        private readonly CancellationTokenSource _lifetimeCancellation = new CancellationTokenSource();
        private readonly CancellationTokenSource _discoveryLifetime = new CancellationTokenSource();
        private readonly List<DiscoverySnapshot> _discoverySnapshots = new();
        private int _discoveryRevision;
        private readonly List<ITestResultAdaptor> _leafResults = new List<ITestResultAdaptor>();
        private TaskCompletionSource<TestRunResult> _runCompletionSource;
        private string _trackedJobId;
        private bool _disposed;
        internal Func<string, CancellationToken, Task<bool>> SourceAdmissionForTests;
        internal Func<Scene, bool> SaveSceneForTests;
        private bool _apiReleased;
        private static TestRunnerService _activeRunOwner;
        private static readonly HashSet<PendingRunAdmission> PendingRunAdmissions = new();

        private sealed class PendingRunAdmission
        {
            internal string JobId;
            internal string RetirementError;
            internal CancellationTokenSource Cancellation;
        }

        private const string RetiredRunSessionKey = "MCPForUnity.TestRunner.RetiredRunJobId";

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(TestRunnerService));
        }

        internal static bool HasRetiredRun => !string.IsNullOrEmpty(SessionState.GetString(RetiredRunSessionKey, string.Empty));
        internal static bool HasOwnedNativeRun => _activeRunOwner != null || HasRetiredRun;

        internal static void PreserveNativeOwnership(string jobId)
        {
            // Never replace another unresolved owner with an unrelated recovery record.
            if (!string.IsNullOrEmpty(jobId) && !HasRetiredRun)
                SessionState.SetString(RetiredRunSessionKey, jobId);
        }

        internal static bool RetiredRunHasLiveOwner =>
            HasRetiredRun
            && _activeRunOwner != null
            && !_activeRunOwner._apiReleased
            && !_activeRunOwner._disposed
            && _activeRunOwner._trackedJobId == SessionState.GetString(RetiredRunSessionKey, string.Empty);

        internal static Transport.NativeRecoveryDetails RetiredRunRecoveryDetails =>
            !HasRetiredRun
                ? null
                : new Transport.NativeRecoveryDetails(
                    "tests",
                    "native_cleanup",
                    RetiredRunHasLiveOwner ? "test_terminal_callback_pending" : "test_callback_owner_unavailable",
                    RetiredRunHasLiveOwner ? "recoverable" : "unknown",
                    RetiredRunHasLiveOwner ? "wait_for_test_cleanup" : "inspect_native_work",
                    RetiredRunHasLiveOwner
                        ? "The retired test run still has a registered callback owner. Wait for its terminal callback or stop the run in Test Runner."
                        : "The retired test run is retained but its callback owner is unavailable. Inspect Test Runner; callback ownership may reattach after reload.",
                    SessionState.GetString(RetiredRunSessionKey, string.Empty)
                );

        internal static void ThrowIfRetiredRunPending()
        {
            if (HasRetiredRun)
                throw new InvalidOperationException(
                    "The previous Unity test run was retired but has not stopped. Stop it in Test Runner or wait for its completion before retrying."
                );
        }

        internal static void RetireJob(string jobId, string message)
        {
            TestJobManager.RetireQueuedControl(jobId);
            lock (PendingRunAdmissions)
            {
                foreach (var pending in PendingRunAdmissions.Where(p => p.JobId == jobId).ToArray())
                {
                    pending.RetirementError ??= message;
                    pending.Cancellation.Cancel();
                }
            }
            var owner = _activeRunOwner;
            if (owner == null || owner._trackedJobId != jobId)
                return;

            // Fault the caller without transferring ownership of Unity's untagged callbacks.
            // SessionState preserves this quarantine if the managed domain reloads.
            SessionState.SetString(RetiredRunSessionKey, jobId);
            var completion = owner._runCompletionSource;
            owner._runCompletionSource = null;
            CheckpointObservedResults(jobId);
            owner._leafResults.Clear();
            TestRunnerNoThrottle.RestoreAfterRun();
            if (PlayModeOptionsGuard.IsPending)
                PlayModeOptionsGuard.Restore();
            completion?.TrySetException(new InvalidOperationException(message));
        }

        internal static void ConfirmNativeTermination(string jobId)
        {
            // Called only after the post-Dispose GUID witness and a later coherent idle check.
            var control = TestJobManager.ControlFor(jobId);
            if (control == null || !control.Released)
                return;
            var owner = _activeRunOwner;
            if (owner != null && owner._trackedJobId == jobId)
                owner.CompleteRun(null, new OperationCanceledException("Native test execution stopped."));
            if (SessionState.GetString(RetiredRunSessionKey, "") == jobId)
                SessionState.SetString(RetiredRunSessionKey, "");
        }

        public TestRunnerService()
            : this(null, TimeSpan.FromSeconds(OperationTimeouts.EnvironmentSeconds("UNITY_MCP_TEST_DISCOVERY_TIMEOUT", 300))) { }

        internal TestRunnerService(
            Action<TestMode, Action<ITestAdaptor>> retrieveTestList,
            TimeSpan retrievalTimeout,
            Action<CancellationTokenSource> observeDiscoveryBudget = null
        )
        {
            _testRunnerApi = ScriptableObject.CreateInstance<TestRunnerApi>();
            _retrieveTestList = retrieveTestList ?? _testRunnerApi.RetrieveTestList;
            _retrievalTimeout = retrievalTimeout;
            _observeDiscoveryBudget = observeDiscoveryBudget;
            _testRunnerApi.hideFlags = HideFlags.HideAndDontSave;
            _testRunnerApi.RegisterCallbacks(this);
            var retiredJobId = SessionState.GetString(RetiredRunSessionKey, string.Empty);
            if (!string.IsNullOrEmpty(retiredJobId))
            {
                _trackedJobId = retiredJobId;
                _activeRunOwner = this;
            }
            AssemblyReloadEvents.beforeAssemblyReload += ReleaseApi;
            EditorApplication.quitting += ReleaseApi;
            EditorApplication.projectChanged += InvalidateDiscovery;
            EditorApplication.playModeStateChanged += OnDiscoveryPlayModeChanged;
            CompilationPipeline.compilationStarted += OnDiscoveryCompilation;
        }

        internal void ResumeJobAfterReload(string jobId, string mode)
        {
            if (
                _runCompletionSource != null
                || _trackedJobId != null && _trackedJobId != jobId
                || string.IsNullOrEmpty(jobId)
                || TestJobManager.CurrentJobId != jobId
            )
            {
                return;
            }

            _trackedJobId = jobId;
            _activeRunOwner = this;
            if (Enum.TryParse<TestMode>(mode, out var testMode))
            {
                TestRunStatus.MarkStarted(testMode);
            }
        }

        private bool IsTrackingCurrentJob => !string.IsNullOrEmpty(_trackedJobId) && TestJobManager.CurrentJobId == _trackedJobId;

        public Task<IReadOnlyList<Dictionary<string, string>>> GetTestsAsync(TestMode? mode) => GetTestsAsync(mode, _retrievalTimeout);

        public async Task<IReadOnlyList<Dictionary<string, string>>> GetTestsAsync(TestMode? mode, TimeSpan budget) =>
            (await GetTestPageAsync(mode, budget, new PaginationRequest { PageSize = int.MaxValue }, null).ConfigureAwait(true)).Items;

        internal async Task<TestDiscoveryPage> GetTestPageAsync(
            TestMode? mode,
            TimeSpan budget,
            PaginationRequest pagination,
            string filter,
            string snapshot = null
        )
        {
            if (budget <= TimeSpan.Zero || budget.TotalSeconds > OperationTimeouts.MaximumSeconds)
                throw new ArgumentOutOfRangeException(nameof(budget));
            ThrowIfDisposed();
            ThrowIfRetiredRunPending();
            var lifetime = _discoveryLifetime.Token;
            using var observation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            observation.CancelAfter(budget);
            _observeDiscoveryBudget?.Invoke(observation);
            var cancellationToken = observation.Token;
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            bool entered = false;
            try
            {
                await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(true);
                entered = true;
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfDisposed();
                ThrowIfRetiredRunPending();
                filter ??= string.Empty;
                double now = EditorApplication.timeSinceStartup;
                _discoverySnapshots.RemoveAll(entry => now >= entry.Expires);
                if (snapshot != null)
                {
                    var cached = _discoverySnapshots.Find(entry => entry.Token == snapshot && entry.Matches(mode, filter));
                    if (cached == null)
                        throw new InvalidDiscoverySnapshotException();
                    return cached.Page(pagination);
                }
                int revision = _discoveryRevision;
                var candidate = pagination.Cursor == 0 && pagination.PageSize != int.MaxValue ? new DiscoverySnapshot(mode, filter) : null;
                var modes = mode.HasValue ? new[] { mode.Value } : AllModes;

                var results = new TestDiscoveryPage { Cursor = Math.Max(pagination.Cursor, 0), PageSize = pagination.PageSize };

                foreach (var m in modes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var remaining = budget - elapsed.Elapsed;
                    if (remaining <= TimeSpan.Zero)
                        throw new TimeoutException("Test discovery observation budget expired.");
                    var root = await RetrieveTestRootAsync(m, cancellationToken, remaining).ConfigureAwait(true);
                    // An accepted callback wins a later observation timer while the main
                    // thread continuation is paused. Disposal still invalidates the result.
                    lifetime.ThrowIfCancellationRequested();
                    if (root != null)
                    {
                        await CollectPageAsync(root, m, results, filter, lifetime, cancellationToken, candidate).ConfigureAwait(true);
                    }
                }

                results.Cursor = Math.Min(results.Cursor, results.TotalCount);
                int end = results.Cursor + results.Items.Count;
                results.NextCursor = end < results.TotalCount ? end : (int?)null;
                if (candidate != null)
                {
                    if (revision != _discoveryRevision)
                        throw new InvalidDiscoverySnapshotException();
                    if (results.TotalCount > 0 && candidate.Rows != null)
                    {
                        // Other readers may still be paging an earlier snapshot of the same filter.
                        if (_discoverySnapshots.Count >= 4)
                            _discoverySnapshots.RemoveAt(0);
                        candidate.Expires = EditorApplication.timeSinceStartup + 300;
                        _discoverySnapshots.Add(candidate);
                        results.Snapshot = candidate.Token;
                    }
                }
                return results;
            }
            catch (OperationCanceledException) when (!lifetime.IsCancellationRequested)
            {
                throw new TimeoutException("Test discovery observation budget expired.");
            }
            finally
            {
                if (entered && !_disposed)
                    _operationLock.Release();
            }
        }

        // UTF evaluates each group regex across the test tree. Only translate
        // an entire OR-list of canonical whole-name literals. testNames and
        // groupNames are separate AND clauses when both are present.
        internal static Filter ExecutionFilter(TestMode mode, TestFilterOptions options)
        {
            string[] names = UniqueSelectors(options?.TestNames);
            string[] groups = UniqueSelectors(options?.GroupNames);
            if (options?.CaseId == null && (names == null || names.Length == 0) && groups != null && groups.Length > 1)
            {
                var exact = new List<string>(groups.Length);
                foreach (string pattern in groups)
                {
                    if (!TryAddExactGroup(pattern, exact))
                    {
                        exact.Clear();
                        break;
                    }
                }
                if (exact.Count != 0)
                {
                    names = exact.Distinct(StringComparer.Ordinal).ToArray();
                    groups = null;
                }
            }
            return new Filter
            {
                testMode = mode,
                testNames = names,
                groupNames = groups,
                categoryNames = UniqueSelectors(options?.CategoryNames),
                assemblyNames = UniqueSelectors(options?.AssemblyNames),
            };
        }

        private static string[] UniqueSelectors(string[] values) =>
            values == null || values.Length < 2 ? values : values.Distinct(StringComparer.Ordinal).ToArray();

        private static bool TryAddExactGroup(string pattern, List<string> names)
        {
            if (string.IsNullOrEmpty(pattern))
                return false;
            int start =
                pattern.StartsWith("^", StringComparison.Ordinal) ? 1
                : pattern.StartsWith(@"\A", StringComparison.Ordinal) ? 2
                : 0;
            int end =
                pattern.EndsWith("$", StringComparison.Ordinal) ? 1
                : pattern.EndsWith(@"\z", StringComparison.Ordinal) ? 2
                : 0;
            if (start == 0 || end == 0 || pattern.Length <= start + end)
                return false;
            string body = pattern.Substring(start, pattern.Length - start - end);
            // Some UTF versions already treat ^PlainName$ as an exact selector.
            // Keep that version-dependent case on the native path.
            if (start == 1 && end == 1 && body.IndexOf('\\') < 0)
                return false;
            string literal;
            try
            {
                literal = Regex.Unescape(body);
            }
            catch (ArgumentException)
            {
                return false;
            }
            if (literal.StartsWith("!") || Regex.Escape(literal) != body)
                return false;
            names.Add(literal);
            // .NET $ also matches immediately before a single final LF.
            if (end == 1)
                names.Add(literal + "\n");
            return true;
        }

        public async Task<TestRunResult> RunTestsAsync(TestMode mode, TestFilterOptions filterOptions = null)
        {
            ThrowIfDisposed();
            ThrowIfRetiredRunPending();
            // The pre-reload Task no longer exists, but its Unity run may still be active.
            // Clearing a job must not let a second run consume the first run's callbacks.
            if (_trackedJobId != null && _runCompletionSource == null)
            {
                throw new InvalidOperationException("A recovered Unity test run is still in progress.");
            }

            if (TestJobManager.OtherNativeAdmissionBlocked(TestJobManager.CurrentJobId))
                throw new InvalidOperationException("A Unity test run or native cleanup is already in progress.");
            TestJobManager.EnsureNativeControl(TestJobManager.CurrentJobId);
            // Bind ownership before discovery or another operation can delay admission.
            // A retired waiter must never inherit the manager's later current job.
            var admission = new PendingRunAdmission
            {
                JobId = TestJobManager.CurrentJobId,
                Cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token),
            };
            lock (PendingRunAdmissions)
                PendingRunAdmissions.Add(admission);
            try
            {
                await _operationLock.WaitAsync(admission.Cancellation.Token).ConfigureAwait(true);
                return await RunAdmittedTestsAsync(mode, filterOptions, admission).ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (admission.RetirementError != null)
            {
                throw new InvalidOperationException(admission.RetirementError);
            }
            finally
            {
                lock (PendingRunAdmissions)
                {
                    PendingRunAdmissions.Remove(admission);
                    admission.Cancellation.Dispose();
                }
            }
        }

        private async Task<TestRunResult> RunAdmittedTestsAsync(TestMode mode, TestFilterOptions filterOptions, PendingRunAdmission admission)
        {
            string jobId = admission.JobId;
            Task<TestRunResult> runTask;
            TaskCompletionSource<TestRunResult> completionSource = null;
            bool nativeInvoked = false;
            var nativeControl = TestJobManager.ControlFor(jobId);
            bool appliedNoThrottling = false;
            using var freshnessDeadline =
                filterOptions?.RequireSourceFreshness == true ? CancellationTokenSource.CreateLinkedTokenSource(admission.Cancellation.Token) : null;
            double sourceBudget = Math.Min(
                TestJobManager.InitializationRemainingMs(jobId, out long initializationMs),
                nativeControl?.RemainingRunMs ?? double.PositiveInfinity
            );
            if (freshnessDeadline != null)
                freshnessDeadline.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(0, Math.Ceiling(sourceBudget))));
            TimeoutException SourceTimeout() =>
                new TimeoutException(
                    $"Test job failed to initialize during source freshness verification (initialization timeout {initializationMs}ms, remaining admission budget {Math.Max(0, sourceBudget):F0}ms)."
                );
            try
            {
                void CheckAdmission()
                {
                    ThrowIfDisposed();
                    ThrowIfRetiredRunPending();
                    nativeControl?.CheckAdmission();
                    if (admission.RetirementError != null || (jobId != null && TestJobManager.CurrentJobId != jobId))
                        throw new InvalidOperationException(admission.RetirementError ?? "Test job was retired before execution started.");
                    if (freshnessDeadline != null && (freshnessDeadline.IsCancellationRequested || TestJobManager.InitializationRemainingMs(jobId, out _) <= 0))
                        throw SourceTimeout();
                    if (freshnessDeadline == null)
                        TestJobManager.CheckInitializationDeadline(jobId);
                    if (EditorApplication.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode)
                        throw new InvalidOperationException(
                            "Cannot start a test run while the Editor is in or entering Play Mode. Stop Play Mode and try again."
                        );
                    if (jobId != null && Transport.NativeOperationBarriers.TryGetTestContinuationBlocker(jobId, out var blocker))
                        throw new InvalidOperationException("Test execution blocked before native dispatch: " + blocker.Reason);
                    if (EditorStateCache.GetActualIsCompiling() || EditorApplication.isUpdating || EditorStateCache.IsDomainReloadPending)
                        throw new InvalidOperationException(
                            "Editor became busy before test execution; wait for compilation, import and reload to settle before retrying."
                        );
                }
                CheckAdmission();
                if (_runCompletionSource != null && !_runCompletionSource.Task.IsCompleted)
                {
                    throw new InvalidOperationException("A Unity test run is already in progress.");
                }

                var filter = ExecutionFilter(mode, filterOptions);
                var settings = new ExecutionSettings(filter);

                async Task CheckSourceAsync()
                {
                    TestJobManager.CheckingSource(jobId, true);
                    try
                    {
                        var sourceCheck = SourceAdmissionForTests ?? SourceFreshness.SourceFreshnessService.CheckAdmissionAsync;
                        bool current = await sourceCheck(filterOptions.SourceToken, freshnessDeadline.Token);
                        CheckAdmission();
                        if (!current)
                            throw new InvalidOperationException("source_freshness_changed: obtain current source evidence before starting another test run.");
                    }
                    catch (OperationCanceledException) when (freshnessDeadline.IsCancellationRequested && !admission.Cancellation.IsCancellationRequested)
                    {
                        nativeControl?.Tick();
                        if ((string)nativeControl?.State["reason"] == "deadline")
                            throw new TimeoutException("Native test job deadline exceeded during source freshness verification.");
                        throw SourceTimeout();
                    }
                    finally
                    {
                        TestJobManager.CheckingSource(jobId, false);
                    }
                }
                if (freshnessDeadline != null)
                    await CheckSourceAsync();
                if (filterOptions?.CaseId != null)
                    filter.testNames = new[] { ResolveCase(mode, filterOptions) };
                // A stale queued request cannot save user scenes. Save callbacks can themselves
                // change source or admission, so recheck before native dispatch if a save occurred.
                var scenePolicy = filterOptions?.SceneSavePolicy;
                if (PrepareDirtyScenes(jobId, scenePolicy, CheckAdmission))
                {
                    CheckAdmission();
                    if (freshnessDeadline != null)
                        await CheckSourceAsync();
                    if (filterOptions?.CaseId != null)
                        ResolveCase(mode, filterOptions);
                    if (scenePolicy == "save" && DirtyScenes().Any())
                        throw new InvalidOperationException("Open scenes became dirty during test preparation. Inspect pending edits before retrying.");
                }
                // Untagged Unity callbacks can arrive during asynchronous source observation.
                // Only the native invocation owns them and the temporary Editor preferences.
                if (freshnessDeadline != null)
                    CheckAdmission();
                appliedNoThrottling = true;
                TestRunnerNoThrottle.ApplyNoThrottlingPreemptive();
                TestJobManager.MarkRunExecuting(jobId);
                _leafResults.Clear();
                completionSource = new TaskCompletionSource<TestRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                _trackedJobId = jobId;
                _activeRunOwner = this;
                _runCompletionSource = completionSource;
                runTask = completionSource.Task;
                TestRunStatus.MarkStarted(mode);
                nativeControl?.MarkExecuting();
                nativeInvoked = true;
                string nativeGuid = ExecuteForTests != null ? ExecuteForTests(settings) : _testRunnerApi.Execute(settings);
                nativeControl?.BindGuid(nativeGuid);
            }
            catch (Exception error)
            {
                if (!nativeInvoked)
                    nativeControl?.RetireQueued();
                if (completionSource != null && _runCompletionSource == completionSource)
                {
                    CheckpointObservedResults(_trackedJobId);
                    // Without GUID control, keep the callback owner if Execute threw after
                    // dispatch. The caller's failed task does not prove the native run ended.
                    if (nativeInvoked && jobId != null && nativeControl == null)
                        PreserveNativeOwnership(jobId);
                    else
                    {
                        _trackedJobId = null;
                        if (_activeRunOwner == this)
                            _activeRunOwner = null;
                    }
                    _runCompletionSource = null;
                    _leafResults.Clear();
                }
                if (appliedNoThrottling)
                {
                    TestRunnerNoThrottle.RestoreAfterRun();
                }
                if (completionSource != null)
                    TestRunStatus.MarkFinished();
                if (!nativeInvoked)
                    TestJobManager.FailUninvokedExecution(jobId, error.Message);

                if (!_disposed)
                    _operationLock.Release();
                throw;
            }

            try
            {
                return await runTask.ConfigureAwait(true);
            }
            finally
            {
                if (!_disposed)
                    _operationLock.Release();
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _lifetimeCancellation.Cancel();
            if (_activeRunOwner == this)
            {
                if (_trackedJobId != null)
                    RetireJob(_trackedJobId, "Unity test service disposed before the run completed.");
                _activeRunOwner = null;
            }
            ReleaseApi();

            // WaitAsync removes canceled waiters asynchronously. Disposing a held semaphore
            // here can orphan them; no WaitHandle is used, so it can be collected after they unwind.
            if (_operationLock.CurrentCount > 0)
                _operationLock.Dispose();
            _lifetimeCancellation.Dispose();
            _discoveryLifetime.Dispose();
        }

        internal static void CheckpointBeforeReload() => CheckpointObservedResults(TestJobManager.CurrentJobId);

        internal static void CheckpointObservedResults(string jobId)
        {
            var owner = _activeRunOwner;
            if (jobId != null && owner != null && owner._trackedJobId == jobId)
                TestJobManager.CheckpointObservedResults(jobId, owner._leafResults);
        }

        private void ReleaseApi()
        {
            AssemblyReloadEvents.beforeAssemblyReload -= ReleaseApi;
            EditorApplication.quitting -= ReleaseApi;
            if (_apiReleased)
                return;
            _apiReleased = true;
            EditorApplication.projectChanged -= InvalidateDiscovery;
            EditorApplication.playModeStateChanged -= OnDiscoveryPlayModeChanged;
            CompilationPipeline.compilationStarted -= OnDiscoveryCompilation;
            InvalidateDiscovery();
            _discoveryLifetime.Cancel();

            // Releasing the managed callback API is not proof that Unity stopped. Keep an
            // independent owner marker even when native observer binding is unavailable.
            if (_activeRunOwner == this && _trackedJobId != null && !TestJobManager.IsKnownUnstarted(_trackedJobId))
                PreserveNativeOwnership(_trackedJobId);
            try
            {
                if (_testRunnerApi != null)
                    _testRunnerApi.UnregisterCallbacks(this);
            }
            catch
            {
                // Ignore cleanup errors
            }

            if (_testRunnerApi != null)
            {
                ScriptableObject.DestroyImmediate(_testRunnerApi);
            }
        }

        #region TestRunnerApi callbacks

        public void RunStarted(ITestAdaptor testsToRun)
        {
            if (!TestJobManager.ControlOwnsCallback(_trackedJobId))
                return;
            // RunStarted may be redelivered during recovery. Admission owns the initial reset.
            if (!IsTrackingCurrentJob)
            {
                return;
            }
            try
            {
                // Best-effort progress info for async polling (avoid heavy payloads).
                int? total = null;
                var resumed = TestJobManager.NeedsResumedMembership(_trackedJobId) ? new Dictionary<string, string>(StringComparer.Ordinal) : null;
                if (testsToRun != null)
                {
                    total = CountLeafTests(testsToRun, resumed);
                }
                TestJobManager.OnRunStarted(total, resumed);
            }
            catch
            {
                TestJobManager.OnRunStarted(null);
            }
        }

        public void RunFinished(ITestResultAdaptor result)
        {
            if (!TestJobManager.ControlOwnsCallback(_trackedJobId))
                return;
            if (_runCompletionSource == null && _trackedJobId == null)
            {
                return;
            }

            // Always create payload and clean up job state, even if _runCompletionSource is null.
            // This handles domain reload scenarios (e.g., PlayMode tests) where the TestRunnerService
            // is recreated and _runCompletionSource is lost, but TestJobManager state persists via
            // SessionState and the Test Runner still delivers the RunFinished callback.
            TestRunResult previous = null;
            bool prepared = false;
            void PrepareCheckpoint()
            {
                if (!prepared && IsTrackingCurrentJob)
                {
                    prepared = true;
                    previous = TestJobManager.SnapshotResultsForCapture(_trackedJobId);
                }
            }

            // Decide before writing the incoming artifact. Publishing a checkpoint
            // afterwards could collect a generation that is not yet referenced.
            bool defer = IsTrackingCurrentJob && TestJobManager.CanCaptureOnce(_trackedJobId, _leafResults.Count);
            if (!defer && IsTrackingCurrentJob && _leafResults.Count <= 10000)
            {
                // Retain prior domains before a save can collect their shards.
                // Reconcile live and final callbacks while references still exist.
                previous = TestJobManager.SnapshotResultsForCapture(_trackedJobId, includeLive: false);
                defer = true;
            }
            if (!defer)
                PrepareCheckpoint();
            var payload =
                _runCompletionSource != null || IsTrackingCurrentJob
                    ? TestRunResult.Create(
                        result,
                        _leafResults,
                        () => TestJobManager.ResultStore,
                        _trackedJobId,
                        TestJobManager.ModeForCapture(_trackedJobId),
                        TestJobManager.ReloadGenerationForCapture(_trackedJobId),
                        mergeLive: defer
                    )
                    : null;
            if (defer && payload?.Artifact == null)
                PrepareCheckpoint();
            CompleteRun(payload, null, previous);
        }

        public void OnError(string message)
        {
            if ((_runCompletionSource == null && _trackedJobId == null) || !TestJobManager.ControlOwnsCallback(_trackedJobId))
                return;
            // Build/prebuild failures use IErrorCallbacks instead of RunFinished.
            CompleteRun(null, new InvalidOperationException(message ?? "Unity test run failed."));
        }

        private void CompleteRun(TestRunResult payload, Exception error, TestRunResult previous = null)
        {
            // A late callback from a cleared job must not finish a newer job or restore
            // settings belonging to it. Callbacks do not contain an MCP job identifier.
            if (error != null)
                CheckpointObservedResults(_trackedJobId);
            bool ownsCurrentJob = IsTrackingCurrentJob;
            bool canCleanUp = ownsCurrentJob || !TestJobManager.HasRunningJob;
            if (ownsCurrentJob)
            {
                if (error == null)
                {
                    TestJobManager.OnRunFinished();
                    payload = TestJobManager.FinalizeCurrentJobFromRunFinished(payload, previous);
                }
                else
                {
                    TestJobManager.FinalizeCurrentJobFromRunError(error.Message);
                }
            }

            if (canCleanUp)
                TestRunStatus.MarkFinished(error == null ? payload?.Summary : null);

            // Complete recovery for a run admitted by an older package before the domain reload.
            // New runs retain the project's configured Enter Play Mode settings.
            if (canCleanUp && _trackedJobId != null && _runCompletionSource == null && PlayModeOptionsGuard.IsPending)
            {
                PlayModeOptionsGuard.Restore();
            }

            // Report result to awaiting caller if we have a completion source.
            var completion = _runCompletionSource;
            _runCompletionSource = null;
            if (SessionState.GetString(RetiredRunSessionKey, string.Empty) == _trackedJobId)
                SessionState.SetString(RetiredRunSessionKey, string.Empty);
            _trackedJobId = null;
            if (_activeRunOwner == this)
                _activeRunOwner = null;
            // The payload owns materialized result values, not Unity's adaptor trees.
            _leafResults.Clear();
            if (completion != null)
            {
                if (error == null)
                    completion.TrySetResult(payload);
                else
                    completion.TrySetException(error);
            }
        }

        public void TestStarted(ITestAdaptor test)
        {
            if (!TestJobManager.ControlOwnsCallback(_trackedJobId))
                return;
            if (!IsTrackingCurrentJob)
            {
                return;
            }
            try
            {
                // Prefer FullName for uniqueness; fall back to Name.
                string fullName = test?.FullName;
                if (string.IsNullOrWhiteSpace(fullName))
                {
                    fullName = test?.Name;
                }
                TestJobManager.OnTestStarted(fullName);
            }
            catch
            {
                // ignore
            }
        }

        public void TestFinished(ITestResultAdaptor result)
        {
            if (!TestJobManager.ControlOwnsCallback(_trackedJobId))
                return;
            if (result == null || (_runCompletionSource == null && !IsTrackingCurrentJob))
            {
                return;
            }

            if (!result.HasChildren && result.Test?.IsSuite != true)
            {
                _leafResults.Add(result);
                try
                {
                    string fullName = result.Test?.FullName;
                    if (string.IsNullOrWhiteSpace(fullName))
                    {
                        fullName = result.Test?.Name;
                    }

                    bool isFailure = false;
                    string message = null;
                    try
                    {
                        // NUnit outcomes are strings in the adaptor; keep it simple.
                        string outcome = result.ResultState;
                        if (!string.IsNullOrWhiteSpace(outcome))
                        {
                            var o = outcome.Trim().ToLowerInvariant();
                            isFailure = o.Contains("failed") || o.Contains("error");
                        }
                        message = result.Message;
                    }
                    catch
                    {
                        // ignore adaptor quirks
                    }

                    if (IsTrackingCurrentJob)
                    {
                        TestJobManager.OnLeafTestFinished(fullName, isFailure, message);
                    }
                }
                catch
                {
                    // ignore
                }
            }
        }

        #endregion

        private static int? CountLeafTests(ITestAdaptor node, Dictionary<string, string> resumed)
        {
            if (node == null)
                return null;
            double Now() => ProgressClockForTests?.Invoke() ?? (double)System.Diagnostics.Stopwatch.GetTimestamp() / System.Diagnostics.Stopwatch.Frequency;
            double started = Now();
            int visits = 0,
                steps = 0,
                depth = 0;
            int total = 0;
            int remainingIdChars = ProgressVisitLimit * 1024;
            int remainingAliasChars = ProgressVisitLimit * 1024;
            // Keep one enumerator per depth; never materialize an unbounded child sequence.
            var pending = new Stack<(IEnumerator<ITestAdaptor> Children, int Depth)>();
            try
            {
                while (true)
                {
                    // Steps also bound null children and empty suites. A single adaptor call
                    // cannot be preempted, so recheck elapsed time after reading it as well.
                    if (++steps > ProgressVisitLimit * 2 || Now() - started >= ProgressSecondsLimit)
                        return null;
                    if (node != null)
                    {
                        if (++visits > ProgressVisitLimit || depth > ProgressDepthLimit)
                            return null;
                        if (node.HasChildren)
                        {
                            var children = node.Children;
                            if (children == null)
                                return null;
                            pending.Push((children.GetEnumerator(), depth + 1));
                        }
                        else if (!node.IsSuite)
                        {
                            total++;
                            if (resumed != null)
                            {
                                // Preserve the count even if a particular adaptor cannot
                                // provide identity. An unavailable alias never erases an ID.
                                var id = TestRunTestResult.OptionalId(node);
                                if (!string.IsNullOrEmpty(id) && id.Length <= remainingIdChars)
                                {
                                    remainingIdChars -= id.Length;
                                    var alias = TestRunTestResult.OptionalAlias(node);
                                    if (alias != null && alias.Length > remainingAliasChars)
                                        alias = null;
                                    remainingAliasChars -= alias?.Length ?? 0;
                                    resumed.TryAdd(id, alias);
                                }
                            }
                        }
                        node = null;
                    }
                    if (Now() - started >= ProgressSecondsLimit)
                        return null;
                    if (pending.Count == 0)
                        return total;
                    var frame = pending.Peek();
                    if (frame.Children.MoveNext())
                    {
                        node = frame.Children.Current;
                        depth = frame.Depth;
                    }
                    else
                        pending.Pop().Children.Dispose();
                }
            }
            catch
            {
                // Progress is optional; an unavailable adaptor does not invalidate result capture.
                return null;
            }
            finally
            {
                while (pending.Count > 0)
                {
                    try
                    {
                        pending.Pop().Children?.Dispose();
                    }
                    catch { /* Progress cleanup must not escape the native callback. */ }
                }
            }
        }

        private static IEnumerable<Scene> DirtyScenes()
        {
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (scene.isDirty)
                    yield return scene;
            }
        }

        private bool PrepareDirtyScenes(string jobId, string policy, Action checkAdmission)
        {
            if (policy != null && policy != "preserve" && policy != "save")
                throw new ArgumentException("scene_save_policy must be save or preserve.");
            var dirty = DirtyScenes().ToArray();
            var rows = new JArray(
                dirty.Select(scene => new JObject
                {
                    ["handle"] = UnityJsonSerializer.SceneHandle(scene),
                    ["path"] = scene.path,
                    ["name"] = scene.name,
                    ["outcome"] = "untouched",
                })
            );
            var evidence = new JObject { ["policy"] = policy ?? "legacy", ["scenes"] = rows };
            bool saved = false;
            try
            {
                if (dirty.Length != 0 && policy == "preserve")
                    throw new InvalidOperationException("Open scenes have pending edits. Inspect scene_preparation and save them explicitly before retrying.");
                if (policy == "save" && dirty.Any(scene => string.IsNullOrEmpty(scene.path)))
                    throw new InvalidOperationException("Save untitled dirty scenes to a path before retrying. See scene_preparation.");
                for (int i = 0; i < dirty.Length; i++)
                {
                    checkAdmission();
                    var scene = dirty[i];
                    var row = rows[i];
                    if (!scene.IsValid() || !scene.isLoaded || scene.path != (string)row["path"])
                        throw new InvalidOperationException("The open scene set changed during test preparation. Inspect scene_preparation before retrying.");
                    if (!scene.isDirty)
                        continue;
                    if (string.IsNullOrEmpty(scene.path))
                    {
                        row["outcome"] = "skipped_untitled";
                        McpLog.Warn($"[TestRunnerService] Skipping unsaved scene '{scene.name}': save it manually before running tests.");
                        continue;
                    }
                    row["outcome"] = "save_unconfirmed";
                    bool success = SaveSceneForTests != null ? SaveSceneForTests(scene) : EditorSceneManager.SaveScene(scene);
                    if (!success)
                        throw new InvalidOperationException($"Failed to save dirty scene '{scene.path}' before test execution.");
                    row["outcome"] = "saved";
                    saved = true;
                }
            }
            finally
            {
                TestJobManager.RecordScenePreparation(jobId, evidence);
            }
            return saved;
        }

        #region Test list helpers

        private void OnDiscoveryPlayModeChanged(PlayModeStateChange state) => InvalidateDiscovery();

        private void OnDiscoveryCompilation(object context) => InvalidateDiscovery();

        internal void InvalidateDiscovery()
        {
            _discoveryRevision++;
            _discoverySnapshots.Clear();
        }

        private sealed class DiscoverySnapshot
        {
            internal const int MaxEntries = 8192;
            private readonly TestMode? _mode;
            private readonly string _filter;
            private long _characters;
            private Dictionary<(TestMode Mode, string Name), bool> _selectableNames = new();
            private long _nameCharacters;
            internal readonly string Token = Guid.NewGuid().ToString("N");
            internal List<Dictionary<string, string>> Rows = new();
            internal double Expires;

            internal DiscoverySnapshot(TestMode? mode, string filter)
            {
                _mode = mode;
                _filter = filter;
            }

            internal bool Matches(TestMode? mode, string filter) => _mode == mode && string.Equals(_filter, filter, StringComparison.OrdinalIgnoreCase);

            internal void Add(Dictionary<string, string> row)
            {
                foreach (var value in row.Values)
                    _characters += value.Length;
                if (Rows.Count >= MaxEntries || _characters > 1024 * 1024)
                    Rows = null;
                else
                    Rows.Add(row);
            }

            internal void NoteNativeName(TestMode mode, string name, bool selectable)
            {
                if (string.IsNullOrEmpty(name) || _selectableNames == null)
                    return;
                var key = (mode, name);
                if (_selectableNames.ContainsKey(key))
                    _selectableNames[key] = false;
                else if (_selectableNames.Count >= MaxEntries || (_nameCharacters += name.Length) > 1024 * 1024)
                    _selectableNames = null;
                else
                    _selectableNames.Add(key, selectable);
            }

            internal string Resolve(TestMode mode, string caseId)
            {
                var row = Rows.Find(item => item["case_id"] == caseId && item["mode"] == mode.ToString());
                if (row == null)
                    throw new TestCaseSelectionException(
                        "test_case_not_found",
                        "Read mcpforunity://tests again and use a case_id from the requested mode and its snapshot."
                    );
                var name = row["full_name"];
                if (_selectableNames == null)
                    throw new TestCaseSelectionException(
                        "test_case_selection_unavailable",
                        "Discovery exceeded the native name verification limit. Use an explicit name filter to run the matching set."
                    );
                if (
                    !_selectableNames.TryGetValue((mode, name), out bool selectable)
                    || !selectable
                    || !caseId.StartsWith("id:", StringComparison.Ordinal)
                    || name.StartsWith("!", StringComparison.Ordinal)
                )
                    throw new TestCaseSelectionException(
                        "test_case_ambiguous",
                        "Unity cannot target this case individually. Give it a unique full name or explicitly use test_names to run the matching set."
                    );
                return name;
            }

            internal TestDiscoveryPage Page(PaginationRequest request)
            {
                int start = Math.Min(Math.Max(request.Cursor, 0), Rows.Count);
                int count = Math.Min(request.PageSize, Rows.Count - start);
                var page = new TestDiscoveryPage
                {
                    Cursor = start,
                    PageSize = request.PageSize,
                    TotalCount = Rows.Count,
                    NextCursor = start + count < Rows.Count ? start + count : (int?)null,
                    Snapshot = Token,
                };
                for (int i = start; i < start + count; i++)
                    page.Items.Add(new Dictionary<string, string>(Rows[i]));
                return page;
            }
        }

        internal string ResolveCase(TestMode mode, TestFilterOptions options)
        {
            var snapshot = _discoverySnapshots.Find(item => item.Token == options.DiscoverySnapshot && EditorApplication.timeSinceStartup < item.Expires);
            if (snapshot == null)
                throw new TestCaseSelectionException(
                    "test_discovery_snapshot_invalid",
                    "Discovery changed or expired. Read mcpforunity://tests from the first page and use the new snapshot and case_id."
                );
            return snapshot.Resolve(mode, options.CaseId);
        }

        private async Task<ITestAdaptor> RetrieveTestRootAsync(TestMode mode, CancellationToken cancellationToken, TimeSpan remaining)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var completion = new TaskCompletionSource<ITestAdaptor>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = cancellationToken.Register(() => completion.TrySetCanceled());
            using var timeout = new Timer(
                _ => completion.TrySetException(new TimeoutException($"Timed out retrieving the {mode} test list.")),
                null,
                remaining,
                Timeout.InfiniteTimeSpan
            );
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                _retrieveTestList(mode, root => completion.TrySetResult(root));
                // Ensure the editor pumps at least one additional update in case the window is unfocused.
                EditorApplication.QueuePlayerLoopUpdate();
                return await completion.Task.ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                // Startup can throw after the timer won. Settle and observe the owned task
                // before rethrowing so no unawaited timeout fault remains.
                completion.TrySetException(ex);
                _ = completion.Task.Exception;
                if (ex is TimeoutException)
                    McpLog.Warn($"[TestRunnerService] Timeout waiting for test retrieval callback for {mode}");
                throw;
            }
        }

        private static async Task CollectPageAsync(
            ITestAdaptor root,
            TestMode mode,
            PaginationResponse<Dictionary<string, string>> page,
            string filter,
            CancellationToken lifetime,
            CancellationToken observation,
            DiscoverySnapshot candidate
        )
        {
            // Keep the three native identity spaces separate. Most leaves never
            // reach a returned page, so borrow the existing strings until then.
            var ids = new Dictionary<string, ITestAdaptor>(StringComparer.Ordinal);
            var uniqueNames = new HashSet<string>(StringComparer.Ordinal);
            var fallbackNames = new HashSet<string>(StringComparer.Ordinal);
            var path = new List<string>();
            var pending = new Stack<(IEnumerator<ITestAdaptor> Children, bool NamedSuite)>();
            ITestAdaptor node = root;
            var slice = System.Diagnostics.Stopwatch.StartNew();
            int steps = 0;
            string modeName = mode.ToString();
            try
            {
                while (node != null || pending.Count > 0)
                {
                    // Unity's synchronization context runs posted continuations on its next update.
                    // A single native adaptor getter or MoveNext cannot be preempted.
                    if (steps > 0 && (steps >= 256 || slice.ElapsedMilliseconds >= 4))
                    {
                        observation.ThrowIfCancellationRequested();
                        EditorApplication.QueuePlayerLoopUpdate();
                        await Task.Yield();
                        observation.ThrowIfCancellationRequested();
                        slice.Restart();
                        steps = 0;
                    }
                    lifetime.ThrowIfCancellationRequested();
                    steps++;
                    if (node == null)
                    {
                        var frame = pending.Peek();
                        if (!frame.Children.MoveNext())
                        {
                            pending.Pop().Children.Dispose();
                            if (frame.NamedSuite)
                                path.RemoveAt(path.Count - 1);
                            continue;
                        }
                        node = frame.Children.Current;
                        if (node == null)
                            continue;
                    }

                    var current = node;
                    node = null;
                    string name = current.Name;
                    if (current.IsSuite)
                    {
                        // A name matching a suite may include all its descendants.
                        if (candidate?.Rows != null)
                        {
                            candidate.NoteNativeName(mode, current.FullName, false);
                            if (current.IsTestAssembly)
                                candidate.NoteNativeName(mode, name, false);
                        }
                        var children = current.HasChildren ? current.Children : null;
                        if (children != null)
                        {
                            bool named = !string.IsNullOrEmpty(name);
                            if (named)
                                path.Add(name);
                            pending.Push((children.GetEnumerator(), named));
                        }
                        continue;
                    }

                    string fullName = current.FullName;
                    bool hasFullName = !string.IsNullOrEmpty(fullName);
                    if (string.IsNullOrEmpty(fullName))
                        fullName = name;
                    if (string.IsNullOrEmpty(fullName))
                        continue;
                    string id = current.Id;
                    string uniqueName = string.IsNullOrEmpty(id) ? current.UniqueName : null;
                    bool verifyId = candidate?.Rows != null && ids.Count < DiscoverySnapshot.MaxEntries;
                    bool first =
                        !string.IsNullOrEmpty(id) ? ids.TryAdd(id, verifyId ? current : null)
                        : !string.IsNullOrEmpty(uniqueName) ? uniqueNames.Add(uniqueName)
                        : fallbackNames.Add(fullName);
                    if (candidate?.Rows != null)
                    {
                        // Row deduplication cannot hide a different native target
                        // matching the name we will give to TestRunnerApi.
                        if (!first && !string.IsNullOrEmpty(id))
                        {
                            var original = ids[id];
                            if (ReferenceEquals(original, current))
                                continue;
                            candidate.NoteNativeName(mode, original?.FullName, false);
                        }
                        // UTF decorates generated child display names but its runtime
                        // FullNameFilter compares NUnit's underlying undecorated name.
                        const string marker = " GeneratedTestCase";
                        int start = fullName.LastIndexOf(marker, StringComparison.Ordinal);
                        int end = fullName.EndsWith(")", StringComparison.Ordinal) ? fullName.Length - 1 : fullName.Length;
                        bool decorated = start >= 0 && current.ChildIndex >= 0 && fullName.Substring(start, end - start) == marker + current.ChildIndex;
                        candidate.NoteNativeName(mode, fullName, first && verifyId && hasFullName && !decorated);
                        if (decorated)
                            candidate.NoteNativeName(mode, fullName.Remove(start, end - start), false);
                    }
                    if (!first)
                        continue;
                    if (
                        !string.IsNullOrEmpty(filter)
                        && (name ?? "").IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0
                        && fullName.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0
                    )
                        continue;
                    bool onPage = page.TotalCount++ >= page.Cursor && page.Items.Count < page.PageSize;
                    if (!onPage && candidate?.Rows == null)
                        continue;
                    bool namedLeaf = !string.IsNullOrEmpty(name);
                    if (namedLeaf)
                        path.Add(name);
                    var row = new Dictionary<string, string>
                    {
                        ["name"] = name ?? fullName,
                        ["full_name"] = fullName,
                        ["path"] = path.Count == 0 ? fullName : string.Join("/", path),
                        ["mode"] = modeName,
                        ["case_id"] =
                            !string.IsNullOrEmpty(id) ? "id:" + id
                            : !string.IsNullOrEmpty(uniqueName) ? "unique:" + uniqueName
                            : "name:" + fullName,
                    };
                    if (candidate?.Rows != null)
                        candidate.Add(row);
                    if (onPage)
                        page.Items.Add(candidate?.Rows != null ? new Dictionary<string, string>(row) : row);
                    if (namedLeaf)
                        path.RemoveAt(path.Count - 1);
                }
            }
            finally
            {
                while (pending.Count > 0)
                    pending.Pop().Children.Dispose();
            }
        }

        #endregion
    }

    /// <summary>
    /// Summary of a Unity test run.
    /// </summary>
    public sealed class TestRunResult
    {
        internal TestRunResult(TestRunSummary summary, IReadOnlyList<TestRunTestResult> results)
        {
            Summary = summary;
            Results = results;
        }

        public TestRunSummary Summary { get; }
        public IReadOnlyList<TestRunTestResult> Results { get; }
        internal Newtonsoft.Json.Linq.JObject Artifact { get; set; }
        internal string Availability { get; set; }
        internal bool ReconcileLiveOutcomes { get; set; }
        internal (int Passed, int Failed, int Skipped, int Inconclusive)? FinalDetailCounts { get; set; }

        public int Total => Summary.Total;
        public int Passed => Summary.Passed;
        public int Failed => Summary.Failed;
        public int Skipped => Summary.Skipped;
        public int Inconclusive => Summary.Inconclusive;

        public object ToSerializable(string mode, bool includeDetails = false, bool includeFailedTests = false)
        {
            // Determine which results to include
            IEnumerable<object> resultsToSerialize;
            if (includeDetails)
            {
                // Include all test results
                resultsToSerialize = Results.Select(r => r.ToSerializable());
            }
            else if (includeFailedTests)
            {
                // Include only failed and skipped tests
                resultsToSerialize = Results.Where(r => !string.Equals(r.State, "Passed", StringComparison.OrdinalIgnoreCase)).Select(r => r.ToSerializable());
            }
            else
            {
                // No individual test results
                resultsToSerialize = null;
            }

            return new
            {
                mode,
                summary = Summary.ToSerializable(),
                results = resultsToSerialize?.ToList(),
            };
        }

        internal static TestRunResult Create(
            ITestResultAdaptor summary,
            IReadOnlyList<ITestResultAdaptor> tests,
            Func<TestJobResultStore> storeFactory = null,
            string jobId = null,
            string mode = null,
            int identityGeneration = 0,
            bool mergeLive = false
        )
        {
            var authoritative =
                summary == null
                    ? null
                    : new TestRunSummary(
                        summary.PassCount + summary.FailCount + summary.SkipCount + summary.InconclusiveCount,
                        summary.PassCount,
                        summary.FailCount,
                        summary.SkipCount,
                        summary.Duration,
                        summary.ResultState ?? "Unknown",
                        summary.InconclusiveCount
                    );
            try
            {
                var store = storeFactory?.Invoke();
                bool hasFinalTree = summary?.HasChildren == true;
                var leaves = CaptureLeaves(hasFinalTree ? new[] { summary } : tests);
                bool reconcile = false;
                (int Passed, int Failed, int Skipped, int Inconclusive)? finalCounts = null;
                IEnumerable<TestRunTestResult> rows = null;
                TestRunTestResult Read(ITestResultAdaptor leaf) => TestRunTestResult.FromAdaptor(leaf, identityGeneration);
                if (summary == null)
                    rows = MergeCurrentDomain(leaves.Distinct(AdaptorIdentity.Instance).Select(Read));
                if (mergeLive)
                {
                    // The traversal already caps this list at 10,000 adaptor references.
                    // Never enumerate Unity's child sequences twice.
                    var final = leaves.ToList();
                    leaves = final;
                    // After a reload, a distinct final adaptor can lose the live
                    // structural alias even if its current-domain ID still matches.
                    if (identityGeneration == 0 && MatchesSuccessfulRun(authoritative, tests, final, out double duration))
                        authoritative = new TestRunSummary(final.Count, final.Count, 0, 0, Math.Max(authoritative.DurationSeconds, duration), "Passed");
                    else if (!SameLiveResults(authoritative, tests, final, out reconcile))
                    {
                        // Count the actual final evidence before a stronger
                        // live outcome replaces a replayed skip or failure.
                        // Reference identity is available only in this domain.
                        var byReference = new Dictionary<ITestResultAdaptor, TestRunTestResult>(AdaptorIdentity.Instance);
                        TestRunTestResult ReadFinal(ITestResultAdaptor leaf)
                        {
                            var row = Read(leaf);
                            byReference.Add(leaf, row);
                            return row;
                        }
                        var terminal = MergeCurrentDomain(final.Distinct(AdaptorIdentity.Instance).Select(ReadFinal));
                        finalCounts = TestJobManager.CountOutcomes(terminal);
                        // Fallback callbacks are not evidence for reducing
                        // the independently reported terminal summary.
                        if (
                            hasFinalTree
                            && terminal.Count != final.Count
                            && authoritative.Total == final.Count
                            && TestJobManager.CountOutcomes(final.Select(leaf => byReference[leaf]).ToArray())
                                == (authoritative.Passed, authoritative.Failed, authoritative.Skipped, authoritative.Inconclusive)
                        )
                        {
                            // A fully enumerated tree containing a repeated
                            // leaf cannot fill an otherwise missing slot.
                            var counts = finalCounts.Value;
                            authoritative = new TestRunSummary(
                                terminal.Count,
                                counts.Passed,
                                counts.Failed,
                                counts.Skipped,
                                authoritative.DurationSeconds,
                                authoritative.ResultState,
                                counts.Inconclusive
                            );
                        }
                        reconcile = tests.Count != 0;
                        // Preserve callback order in result pages, including a
                        // shared ID-less leaf preceding a replay with an ID.
                        rows = reconcile
                            ? MergeCurrentDomain(
                                tests
                                    .Concat(final)
                                    .Distinct(AdaptorIdentity.Instance)
                                    .Select(leaf => byReference.TryGetValue(leaf, out var row) ? row : Read(leaf))
                            )
                            : terminal;
                    }
                }
                rows ??= leaves.Select(Read);
                if (store != null && jobId != null && authoritative != null)
                {
                    var descriptor = store.SaveCapture(jobId, mode, authoritative, rows, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    return new TestRunResult(authoritative, store.Results(jobId, descriptor))
                    {
                        Artifact = descriptor,
                        Availability = "available",
                        ReconcileLiveOutcomes = reconcile,
                        FinalDetailCounts = finalCounts,
                    };
                }
                var materialized = rows.ToList();
                return new TestRunResult(
                    authoritative
                        ?? new TestRunSummary(
                            materialized.Count,
                            materialized.Count(t => t.State == "Passed"),
                            materialized.Count(t => t.State == "Failed"),
                            materialized.Count(t => t.State == "Skipped"),
                            materialized.Sum(t => t.DurationSeconds),
                            "Unknown",
                            materialized.Count(t => t.IsInconclusive)
                        ),
                    materialized
                );
            }
            catch (Exception error)
            {
                if (authoritative == null)
                    throw;
                string reason =
                    error is System.IO.PathTooLongException ? "path_too_long"
                    : error is System.IO.InvalidDataException && error.Message == "path_limit_exceeded" ? "path_limit_exceeded"
                    : error.Message == "traversal_limit" ? "traversal_limit"
                    : error.Message == "quota_exceeded" ? "quota_exceeded"
                    : "write_failed";
                return new TestRunResult(authoritative, Array.Empty<TestRunTestResult>()) { Availability = reason };
            }
        }

        // Collapse duplicates before applying the artifact quota and before
        // matching structural aliases against prior domains. Either callback
        // can be the only one still exposing the alias for a native ID.
        private static List<TestRunTestResult> MergeCurrentDomain(IEnumerable<TestRunTestResult> source)
        {
            var rows = new List<TestRunTestResult>();
            var ids = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var row in source)
            {
                if (row.TestId != null && !ids.TryAdd(row.TestId, rows.Count))
                {
                    int i = ids[row.TestId];
                    rows[i] = rows[i].MergeOutcome(row);
                    continue;
                }
                if (rows.Count >= 10000)
                    throw new System.IO.InvalidDataException("quota_exceeded");
                rows.Add(row);
            }
            return rows;
        }

#if UNITY_7000_0_OR_NEWER
        [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
        private sealed class AdaptorIdentity : IEqualityComparer<ITestResultAdaptor>
        {
            internal static readonly AdaptorIdentity Instance = new();

            public bool Equals(ITestResultAdaptor a, ITestResultAdaptor b) => ReferenceEquals(a, b);

            public int GetHashCode(ITestResultAdaptor value) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value);
        }

        private static bool SameLiveResults(
            TestRunSummary summary,
            IReadOnlyList<ITestResultAdaptor> observed,
            IReadOnlyList<ITestResultAdaptor> final,
            out bool reconcile
        )
        {
            reconcile = false;
            if (summary == null || observed.Count != final.Count)
                return false;
            // Only skip the duplicate checkpoint for the very same live objects.
            // Distinct legacy rows without IDs must remain distinct.
            var seen = new HashSet<ITestResultAdaptor>(AdaptorIdentity.Instance);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            int passed = 0,
                failed = 0,
                skipped = 0,
                inconclusive = 0;
            for (int i = 0; i < final.Count; i++)
            {
                if (!ReferenceEquals(observed[i], final[i]) || !seen.Add(final[i]))
                    return false;
                string id = TestRunTestResult.OptionalId(final[i].Test);
                if (!string.IsNullOrEmpty(id) && !ids.Add(id))
                    return false;
                string state = final[i].ResultState;
                if (TestRunTestResult.HasStatus(state, "Passed"))
                    passed++;
                else if (TestRunTestResult.HasStatus(state, "Failed"))
                    failed++;
                else if (TestRunTestResult.HasStatus(state, "Skipped"))
                    skipped++;
                else if (TestRunTestResult.HasStatus(state, "Inconclusive"))
                    inconclusive++;
            }
            // Reconcile contradictory counts without checkpointing a second copy
            // of the very same rows. An adaptor may not expose any stable ID.
            reconcile =
                summary.Total != final.Count
                || summary.Passed != passed
                || summary.Failed != failed
                || summary.Skipped != skipped
                || summary.Inconclusive != inconclusive;
            return true;
        }

        private static bool MatchesSuccessfulRun(
            TestRunSummary summary,
            IReadOnlyList<ITestResultAdaptor> observed,
            IReadOnlyList<ITestResultAdaptor> final,
            out double duration
        )
        {
            duration = 0;
            if (summary?.ResultState != "Passed" || summary.Total != final.Count || summary.Passed != final.Count || observed.Count != final.Count)
                return false;

            var ids = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < final.Count; i++)
            {
                var leaf = final[i];
                string id = TestRunTestResult.OptionalId(leaf.Test);
                if (leaf.ResultState != "Passed" || observed[i].ResultState != "Passed")
                    return false;
                if (string.IsNullOrEmpty(id) || id != TestRunTestResult.OptionalId(observed[i].Test) || !ids.Add(id))
                    return false;
                double seconds = leaf.Duration;
                if (seconds < 0 || double.IsNaN(seconds) || double.IsInfinity(seconds))
                    return false;
                duration += seconds;
            }
            return !double.IsInfinity(duration);
        }

        private static IEnumerable<ITestResultAdaptor> CaptureLeaves(IEnumerable<ITestResultAdaptor> initial)
        {
            // Managed visit/depth limits do not preempt work inside Unity/native getters.
            var stack = new Stack<(IEnumerator<ITestResultAdaptor> Nodes, int Depth)>();
            int visited = 0,
                leaves = 0;
            stack.Push((initial.GetEnumerator(), 0));
            try
            {
                while (stack.Count > 0)
                {
                    var frame = stack.Peek();
                    if (!frame.Nodes.MoveNext())
                    {
                        frame.Nodes.Dispose();
                        stack.Pop();
                        continue;
                    }
                    if (++visited > 50000 || frame.Depth > 128)
                        throw new System.IO.InvalidDataException("traversal_limit");
                    var node = frame.Nodes.Current;
                    if (node == null)
                        continue;
                    if (node.HasChildren)
                    {
                        var children = node.Children;
                        if (children != null)
                            stack.Push((children.GetEnumerator(), frame.Depth + 1));
                    }
                    else if (node.Test?.IsSuite != true)
                    {
                        if (++leaves > 10000)
                            throw new System.IO.InvalidDataException("quota_exceeded");
                        yield return node;
                    }
                }
            }
            finally
            {
                while (stack.Count > 0)
                    stack.Pop().Nodes.Dispose();
            }
        }
    }

    public sealed class TestRunSummary
    {
        private readonly int? _inconclusive;

        internal TestRunSummary(int total, int passed, int failed, int skipped, double durationSeconds, string resultState)
            : this(total, passed, failed, skipped, durationSeconds, resultState, 0) { }

        [Newtonsoft.Json.JsonConstructor]
        internal TestRunSummary(int total, int passed, int failed, int skipped, double durationSeconds, string resultState, int? inconclusive)
        {
            Total = total;
            Passed = passed;
            Failed = failed;
            Skipped = skipped;
            _inconclusive = inconclusive;
            DurationSeconds = durationSeconds;
            ResultState = resultState;
        }

        public int Total { get; }
        public int Passed { get; }
        public int Failed { get; }
        public int Skipped { get; }
        public int Inconclusive => _inconclusive.GetValueOrDefault();

        public bool ShouldSerializeInconclusive() => _inconclusive.HasValue;

        public double DurationSeconds { get; }
        public string ResultState { get; }

        internal object ToSerializable()
        {
            var value = new Newtonsoft.Json.Linq.JObject
            {
                ["total"] = Total,
                ["passed"] = Passed,
                ["failed"] = Failed,
                ["skipped"] = Skipped,
                ["durationSeconds"] = DurationSeconds,
                ["resultState"] = ResultState,
            };
            if (_inconclusive.HasValue)
                value["inconclusive"] = Inconclusive;
            return value;
        }
    }

#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    public sealed class TestRunTestResult
    {
        private static readonly IReadOnlyDictionary<string, int> EmptyFieldBytes = new Dictionary<string, int>();
        private readonly IReadOnlyList<string> _truncatedFields;
        private readonly IReadOnlyDictionary<string, int> _originalFieldBytes;

        internal TestRunTestResult(
            string name,
            string fullName,
            string state,
            double durationSeconds,
            string message,
            string stackTrace,
            string output,
            string testId = null,
            string reloadIdentity = null,
            int identityGeneration = 0,
            IReadOnlyList<string> truncatedFields = null,
            IReadOnlyDictionary<string, int> originalFieldBytes = null
        )
        {
            Name = name;
            FullName = fullName;
            State = state;
            DurationSeconds = durationSeconds;
            Message = message;
            StackTrace = stackTrace;
            Output = output;
            TestId = testId;
            ReloadIdentity = reloadIdentity;
            IdentityGeneration = identityGeneration;
            _truncatedFields = truncatedFields ?? Array.Empty<string>();
            _originalFieldBytes = originalFieldBytes ?? EmptyFieldBytes;
        }

        public string TestId { get; }
        internal string ReloadIdentity { get; }
        internal int IdentityGeneration { get; }
        internal bool IsInconclusive => HasStatus(State, "Inconclusive");
        internal bool IsFailure =>
            State?.IndexOf("fail", StringComparison.OrdinalIgnoreCase) >= 0 || State?.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0;
        public string Name { get; }
        public string FullName { get; }
        public string State { get; }
        public double DurationSeconds { get; }
        public string Message { get; }
        public string StackTrace { get; }
        public string Output { get; }

        internal TestRunTestResult MergeOutcome(TestRunTestResult later)
        {
            // Preserve failures and inconclusive outcomes on replay, but
            // keep the current ID and the most recent available alias.
            var chosen = later.IsFailure || !IsFailure && (!IsInconclusive || later.IsInconclusive) ? later : this;
            return chosen.WithIdentity(later.TestId, later.ReloadIdentity ?? ReloadIdentity, later.IdentityGeneration);
        }

        internal TestRunTestResult WithIdentity(string id, string alias, int generation) =>
            TestId == id && ReloadIdentity == alias && IdentityGeneration == generation
                ? this
                : new TestRunTestResult(
                    Name,
                    FullName,
                    State,
                    DurationSeconds,
                    Message,
                    StackTrace,
                    Output,
                    id,
                    alias,
                    generation,
                    _truncatedFields,
                    _originalFieldBytes
                );

        // NUnit serializes a status followed by an optional :Label and/or (FailureSite).
        internal static bool HasStatus(string state, string status) =>
            state != null
            && state.StartsWith(status, StringComparison.OrdinalIgnoreCase)
            && (state.Length == status.Length || state[status.Length] == ':' || state[status.Length] == '(');

        internal object ToSerializable()
        {
            return new
            {
                testId = TestId,
                reloadIdentity = ReloadIdentity,
                identityGeneration = IdentityGeneration,
                name = Name,
                fullName = FullName,
                state = State,
                durationSeconds = DurationSeconds,
                message = Message,
                stackTrace = StackTrace,
                output = Output,
                truncated_fields = _truncatedFields,
                original_field_bytes = _originalFieldBytes,
            };
        }

        internal static TestRunTestResult FromAdaptor(ITestResultAdaptor adaptor, int identityGeneration = 0)
        {
            if (adaptor == null)
            {
                return new TestRunTestResult(string.Empty, string.Empty, "Unknown", 0.0, string.Empty, string.Empty, string.Empty);
            }

            var test = adaptor.Test;
            return new TestRunTestResult(
                adaptor.Name,
                adaptor.FullName,
                adaptor.ResultState,
                adaptor.Duration,
                adaptor.Message,
                adaptor.StackTrace,
                adaptor.Output,
                Identity(OptionalId(test)),
                Identity(OptionalAlias(test)),
                identityGeneration
            );
        }

        internal static string OptionalId(ITestAdaptor test)
        {
            try
            {
                return test?.Id;
            }
            catch (Exception)
            {
                return null;
            }
        }

        internal static string OptionalAlias(ITestAdaptor test)
        {
            try
            {
                return test?.UniqueName;
            }
            catch (Exception)
            {
                return null;
            }
        }

        internal static string Identity(string value)
        {
            if (string.IsNullOrEmpty(value))
                return null;
            using var hash = SHA256.Create();
            return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "").ToLowerInvariant();
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEditorInternal;

namespace MCPForUnity.Editor.Services
{
    internal enum TestJobAdmission
    {
        NotCreated,
        Busy,
        Unknown,
    }

    internal enum TestJobStatus
    {
        Running,
        Succeeded,
        Failed,
        Cancelled,
        Inconclusive,
    }

    internal sealed class TestJobFailure
    {
        public string FullName { get; set; }
        public string Message { get; set; }
    }

    internal sealed class TestJob
    {
        public string JobId { get; set; }
        private TestJobStatus status;
        public TestJobStatus Status
        {
            get => status;
            set
            {
                status = value;
                if (value != TestJobStatus.Running)
                {
                    // RunFinished can still await native disposal. Membership
                    // ends with the callbacks, even if cancellation is pending.
                    ResumedIds = null;
                    ResumedCount = null;
                    if ((string)RunAdmission?["phase"] == "queued")
                        RunAdmission = null;
                }
            }
        }
        public string Mode { get; set; }
        public long StartedUnixMs { get; set; }
        public long? FinishedUnixMs { get; set; }
        public long LastUpdateUnixMs { get; set; }
        public bool ExecutionStarted { get; set; }
        public int? TotalTests { get; set; }
        public bool ResumedTotalIsLowerBound { get; set; }

        // Native IDs are only meaningful in the current generation.
        internal Dictionary<string, string> ResumedIds;
        internal int? ResumedCount;
        public int OmittedFailurePreviews { get; set; }
        public int CompletedTests { get; set; }
        public string CurrentTestFullName { get; set; }
        public long? CurrentTestStartedUnixMs { get; set; }
        public string LastFinishedTestFullName { get; set; }
        public long? LastFinishedUnixMs { get; set; }
        public List<TestJobFailure> FailuresSoFar { get; set; }
        public string Error { get; set; }
        public TestRunResult Result { get; set; }
        public long InitTimeoutMs { get; set; }
        internal bool CheckingSource;
        public TestRunSummary RetainedSummary { get; set; }
        public JObject ResultArtifact { get; set; }
        internal bool ExportMetadataPending;
        public string CompletionKind { get; set; }
        public bool AwaitingReloadResume { get; set; }
        public int ReloadGeneration { get; set; }
        public string ResultAvailability { get; set; }
        public JObject NativeControl { get; set; }
        public string RequestDigest { get; set; }
        public JObject RunAdmission { get; set; }
        internal NativeTestRunControl Control;
        internal VerificationConsoleWindow ConsoleWindow;
    }

    /// <summary>
    /// Tracks async test jobs started via MCP tools. This is not intended to capture manual Test Runner UI runs.
    /// </summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    [InitializeOnLoad]
    internal static class TestJobManager
    {
        // Keep this small to avoid ballooning payloads during polling.
        private const int FailureCap = 25;
        private const long StuckThresholdMs = 60_000;
        private const long DefaultInitializationTimeoutMs = 120_000; // Large-project startup; override per job via init_timeout.
        private const long MaxInitializationTimeoutMs = 3_600_000; // Explicit initialization policy, separate from execution.
        internal const long MaxRunTimeoutMs = 86_400_000;
        private const int MaxJobsToKeep = 10;
        private const long MinPersistIntervalMs = 1000; // Throttle persistence to reduce overhead

        // SessionState survives domain reloads within the same Unity Editor session.
        private const string SessionKeyJobs = "MCPForUnity.TestJobsV1";
        private const string SessionKeyCurrentJobId = "MCPForUnity.CurrentTestJobIdV1";
        private const string SessionKeyRetiredRequests = "MCPForUnity.TestJobRetiredThroughV1";
        private const string SessionKeyAdmissionWrite = "MCPForUnity.TestAdmissionWriteV1";

        private static readonly object LockObj = new();
        private static readonly Dictionary<string, TestJob> Jobs = new();
        private static string _currentJobId;
        private static long _lastPersistUnixMs;
        private static bool _controlMonitor;
        private static readonly HashSet<string> ResumingJobs = new();
        internal static Action<string, string> WriteHistory = SessionState.SetString;
        private static TestJobResultStore ResultStoreOverride = null;
        private static TestJobResultStore _resultStore;
        internal static TestJobResultStore ResultStore
        {
            get
            {
                if (ResultStoreOverride != null)
                    return ResultStoreOverride;
                if (_resultStore != null)
                    return _resultStore;
                const string key = "MCPForUnity.TestResultSessionV1";
                string id = SessionState.GetString(key, "");
                if (string.IsNullOrEmpty(id))
                {
                    id = Guid.NewGuid().ToString("N");
                    SessionState.SetString(key, id);
                }
                return _resultStore = new TestJobResultStore(Directory.GetParent(UnityEngine.Application.dataPath).FullName, id);
            }
        }

        static TestJobManager()
        {
            // Restore after domain reloads (e.g., compilation while a job is running).
            TryRestoreFromSessionState();
            AssemblyReloadEvents.beforeAssemblyReload += BeforeAssemblyReload;
            RestoreRunningJobCallbacks();
            if (_currentJobId != null && Jobs.TryGetValue(_currentJobId, out var restored) && (string)restored.RunAdmission?["phase"] == "queued")
            {
                string restoredId = _currentJobId;
                EditorApplication.delayCall += () =>
                {
                    if (CurrentJobId == restoredId)
                        ResumeQueuedJobsAfterReload();
                };
            }
        }

        private static void BeforeAssemblyReload()
        {
            ResumingJobs.Clear();
            TestRunnerService.CheckpointBeforeReload();
            foreach (var job in Jobs.Values.Where(j => j.Status == TestJobStatus.Running))
            {
                // The next generation can omit RunStarted or describe a smaller
                // subtree. Carry forward a minimum including unfinished callbacks.
                if (job.ResumedCount.HasValue)
                {
                    int outstanding = OutstandingAfterReload(job);
                    job.TotalTests = Math.Max(job.TotalTests.GetValueOrDefault(), job.CompletedTests + outstanding);
                }
                job.AwaitingReloadResume = true;
                job.ReloadGeneration++;
            }
            // Progress callbacks are normally throttled. Flush the last update before the
            // managed domain (and the original RunTestsAsync task) is discarded.
            PersistToSessionState(force: true);
            foreach (var job in Jobs.Values)
                job.Control?.Dispose();
        }

        private static void RestoreRunningJobCallbacks()
        {
            try
            {
                if (TestRunnerService.HasRetiredRun)
                {
                    // A timed-out caller is gone, but Unity can still deliver its terminal callback.
                    // Recreate the callback owner even though its manager record is already failed.
                    _ = MCPServiceLocator.Tests;
                }
                TestJob job;
                lock (LockObj)
                {
                    if (string.IsNullOrEmpty(_currentJobId) || !Jobs.TryGetValue(_currentJobId, out job) || job.Status != TestJobStatus.Running)
                    {
                        return;
                    }
                }

                if (IsKnownUnstarted(job.JobId))
                    return;

                // Polling a restored job never otherwise touches the lazy test service.
                // Re-register callbacks now, before the Test Runner resumes after reload.
                TestRunnerService.PreserveNativeOwnership(job.JobId);
                if (MCPServiceLocator.Tests is TestRunnerService service)
                {
                    service.ResumeJobAfterReload(job.JobId, job.Mode);
                }
            }
            catch (Exception ex)
            {
                McpLog.Warn($"[TestJobManager] Failed to restore test callbacks: {ex.Message}");
            }
        }

        public static string CurrentJobId
        {
            get
            {
                lock (LockObj)
                    return _currentJobId;
            }
        }

        public static bool HasRunningJob
        {
            get
            {
                lock (LockObj)
                {
                    return !string.IsNullOrEmpty(_currentJobId);
                }
            }
        }

        /// <summary>
        /// Force-clears any stuck or orphaned test job. Call this when tests get stuck due to
        /// assembly reloads or other interruptions.
        /// </summary>
        /// <returns>True if a job was cleared, false if no running job exists.</returns>
        public static bool ClearStuckJob()
        {
            bool cleared = false;
            string retiredJobId;
            lock (LockObj)
            {
                if (string.IsNullOrEmpty(_currentJobId))
                {
                    return false;
                }

                retiredJobId = _currentJobId;
                if (Jobs.TryGetValue(_currentJobId, out var job) && job.Status == TestJobStatus.Running)
                {
                    long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    job.Status = TestJobStatus.Failed;
                    job.Error = "Job cleared manually (stuck or orphaned)";
                    job.CompletionKind = job.ReloadGeneration > 0 ? "interrupted_by_reload" : "interrupted";
                    job.FinishedUnixMs = now;
                    job.LastUpdateUnixMs = now;
                    job.ConsoleWindow?.Stop("interrupted");
                    McpLog.Warn($"[TestJobManager] Manually cleared stuck job {_currentJobId}");
                    cleared = true;
                }

                _currentJobId = null;
            }
            TestRunnerService.RetireJob(retiredJobId, "Job cleared manually (stuck or orphaned)");
            PersistToSessionState(force: true);
            return cleared;
        }

        private sealed class PersistedState
        {
            public int version { get; set; } = 2;
            public string current_job_id { get; set; }
            public List<PersistedJob> jobs { get; set; }

            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            public JObject queued_filters { get; set; }
        }

        private sealed class PersistedJob
        {
            public string job_id { get; set; }
            public string status { get; set; }
            public string mode { get; set; }
            public long started_unix_ms { get; set; }
            public long? finished_unix_ms { get; set; }
            public long last_update_unix_ms { get; set; }
            public bool execution_started { get; set; }
            public int? total_tests { get; set; }

            [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
            public bool resumed_total_is_lower_bound { get; set; }
            public int completed_tests { get; set; }
            public string current_test_full_name { get; set; }
            public long? current_test_started_unix_ms { get; set; }
            public string last_finished_test_full_name { get; set; }
            public long? last_finished_unix_ms { get; set; }
            public List<TestJobFailure> failures_so_far { get; set; }
            public string error { get; set; }
            public long init_timeout_ms { get; set; }
            public TestRunSummary summary { get; set; }
            public JObject artifact { get; set; }
            public string completion_kind { get; set; }
            public bool awaiting_reload_resume { get; set; }
            public int reload_generation { get; set; }
            public string result_availability { get; set; }
            public int omitted_failure_previews { get; set; }
            public JObject native_control { get; set; }
            public string request_digest { get; set; }
            public JObject run_admission { get; set; }
        }

        private static TestJobStatus ParseStatus(string status)
        {
            if (string.IsNullOrWhiteSpace(status))
            {
                return TestJobStatus.Running;
            }

            string s = status.Trim().ToLowerInvariant();
            return s switch
            {
                "succeeded" => TestJobStatus.Succeeded,
                "failed" => TestJobStatus.Failed,
                "cancelled" => TestJobStatus.Cancelled,
                "inconclusive" => TestJobStatus.Inconclusive,
                _ => TestJobStatus.Running,
            };
        }

        private static bool Integer(JToken value, long maximum = long.MaxValue)
        {
            if (value?.Type != JTokenType.Integer)
                return false;
            try
            {
                long number = (long)value;
                return number >= 0 && number <= maximum;
            }
            catch (OverflowException)
            {
                return false;
            }
        }

        private static TestJobStatus RestoredStatus(PersistedJob job)
        {
            var status = ParseStatus(job.status);
            var summary = job.summary;
            if (status != TestJobStatus.Succeeded || summary == null)
                return status;
            var outcome = ClassifySummary(summary);
            if (outcome != TestJobStatus.Succeeded)
                return outcome;
            bool legacy = !summary.ShouldSerializeInconclusive();
            if (legacy && job.result_availability != null && job.result_availability != "available")
                return TestJobStatus.Inconclusive;
            if (
                job.total_tests > summary.Total
                || job.completed_tests > summary.Total
                || summary.Failed == 0 && (job.failures_so_far?.Count > 0 || job.omitted_failure_previews > 0)
            )
                return TestJobStatus.Inconclusive;
            if (job.artifact != null)
            {
                if ((int)job.artifact["count"] > summary.Total)
                    return TestJobStatus.Inconclusive;
                try
                {
                    // The hash-checked, size-limited manifest counts every non-passing row (including inconclusive).
                    // A restored job can be checked without reading any result shards.
                    var manifest = ResultStore.Manifest(job.job_id, job.artifact);
                    long expectedNonpassing = (long)summary.Skipped + summary.Failed + summary.Inconclusive;
                    if ((int)manifest["count"] > summary.Total || (int)manifest["failed_count"] > expectedNonpassing)
                        return TestJobStatus.Inconclusive;
                }
                catch (Exception)
                {
                    // Legacy summaries may infer passes. An unreadable artifact cannot confirm them.
                    if (legacy)
                        return TestJobStatus.Inconclusive;
                }
            }
            return status;
        }

        private static bool ValidSummary(JToken token)
        {
            if (token is not JObject value)
                return false;
            JToken Field(string name) => value.Properties().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))?.Value;
            foreach (string name in new[] { "total", "passed", "failed", "skipped" })
                if (!Integer(Field(name), int.MaxValue))
                    return false;
            if (Field("inconclusive") is JToken inconclusive && !Integer(inconclusive, int.MaxValue))
                return false;
            var duration = Field("durationSeconds");
            bool supportedDuration =
                duration?.Type == JTokenType.Integer
                || duration?.Type == JTokenType.Float
                || duration?.Type == JTokenType.String && ((string)duration == "NaN" || (string)duration == "Infinity" || (string)duration == "-Infinity");
            return supportedDuration && Field("resultState")?.Type == JTokenType.String && Encoding.UTF8.GetByteCount((string)Field("resultState")) <= 256;
        }

        // Keep the historical row and history limits. Only one active, uninvoked
        // job may attach a larger selection to the same atomic SessionState value.
        private const int RowBytes = 4096;
        private const int HistoryBytes = 48 * 1024;
        private const int SelectionBytes = 1024 * 1024;
        private const int SelectionCount = 16384;
        private static readonly string[] SelectorFields = { "TestNames", "GroupNames", "CategoryNames", "AssemblyNames" };

        private static string SelectionDigest(string id, string mode, JObject filters, out int size)
        {
            int count = 0;
            foreach (string field in SelectorFields)
            {
                if (filters[field] is not JArray names)
                    continue;
                count += names.Count;
                if (count > SelectionCount || names.Any(name => name.Type != JTokenType.String || Encoding.UTF8.GetByteCount((string)name) > RowBytes))
                    throw new InvalidDataException("Test selection exceeds its limits.");
            }
            string json = filters.ToString(Formatting.None);
            size = Encoding.UTF8.GetByteCount(json);
            if (count == 0 || size > SelectionBytes)
                throw new InvalidDataException("Test selection exceeds its byte limit.");
            using var hash = System.Security.Cryptography.SHA256.Create();
            return Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(id + "\n" + mode + "\n" + json)));
        }

        private static PersistedState ReadHistory(string json)
        {
            int historySize = Encoding.UTF8.GetByteCount(json);
            if (historySize > HistoryBytes + SelectionBytes)
                throw new InvalidDataException("history byte limit");
            using var reader = new JsonTextReader(new StringReader(json)) { MaxDepth = 32, DateParseHandling = DateParseHandling.None };
            var envelope = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            if (reader.Read() || envelope["version"] != null && (!Integer(envelope["version"], 2) || (int)envelope["version"] < 1))
                throw new InvalidDataException("unsupported history schema");
            if (envelope["jobs"] is not JArray rows || rows.Count > MaxJobsToKeep)
                throw new InvalidDataException("history count limit");
            var state = new PersistedState
            {
                current_job_id = envelope["current_job_id"]?.Type == JTokenType.String ? (string)envelope["current_job_id"] : null,
                jobs = new List<PersistedJob>(),
            };
            var payload = envelope["queued_filters"];
            var selection = payload as JObject;
            if (historySize > HistoryBytes && (payload == null || historySize > HistoryBytes + Encoding.UTF8.GetByteCount(payload.ToString(Formatting.None))))
                throw new InvalidDataException("history byte limit");
            foreach (var token in rows)
            {
                if (token is not JObject source)
                    continue;
                try
                {
                    var row = (JObject)source.DeepClone();
                    string id = row["job_id"]?.Type == JTokenType.String ? (string)row["job_id"] : null;
                    string status = row["status"]?.Type == JTokenType.String ? ((string)row["status"]).Trim().ToLowerInvariant() : null;
                    if (
                        string.IsNullOrWhiteSpace(id)
                        || Encoding.UTF8.GetByteCount(id) > 256
                        || status != "running" && status != "failed" && status != "succeeded" && status != "cancelled" && status != "inconclusive"
                        || !Integer(row["started_unix_ms"])
                        || !Integer(row["last_update_unix_ms"])
                        || !Integer(row["completed_tests"], int.MaxValue)
                    )
                        continue;
                    bool corrupt = false;
                    if (row["execution_started"] != null && row["execution_started"].Type != JTokenType.Boolean)
                    {
                        row["execution_started"] = false;
                        corrupt = true;
                    }
                    if (row["summary"] != null && row["summary"].Type != JTokenType.Null && !ValidSummary(row["summary"]))
                    {
                        row["summary"] = null;
                        corrupt = true;
                    }
                    if (row["artifact"] != null && row["artifact"].Type != JTokenType.Null && !TestJobResultStore.ValidDescriptor(row["artifact"], id))
                    {
                        row["artifact"] = null;
                        corrupt = true;
                    }
                    if (
                        row["native_control"] != null
                        && row["native_control"].Type != JTokenType.Null
                        && !NativeTestRunControl.ValidState(row["native_control"], id)
                    )
                    {
                        // A corrupt optional flag is not proof of native termination.
                        // Keep the authoritative outcome, but retain an unknown owner barrier.
                        row["native_control"] = NativeTestRunControl.CorruptState(id);
                        corrupt = true;
                    }
                    var phase = (row["run_admission"] as JObject)?["phase"];
                    bool linked =
                        phase?.Type == JTokenType.String
                        && (string)phase == "queued_selection"
                        && ((JObject)row["run_admission"]).Count == 2
                        && row["run_admission"]["digest"]?.Type == JTokenType.String
                        && ((string)row["run_admission"]["digest"]).Length == 44;
                    bool conflicts = id == state.current_job_id && envelope.ContainsKey("queued_filters") && !linked;
                    if (
                        conflicts
                        || (!linked && row["run_admission"] != null && row["run_admission"].Type != JTokenType.Null && !ValidRunAdmission(row["run_admission"]))
                    )
                    {
                        // An invalid admission record can never authorize a replay.
                        row["run_admission"] = new JObject { ["phase"] = "invalid" };
                        corrupt = true;
                    }
                    if (corrupt)
                        row["result_availability"] = "corrupt";
                    else if (
                        (string)row["completion_kind"] == "completed"
                        && row["artifact"] is JObject
                        && row["summary"] is JObject
                        && (string)row["result_availability"] is "corrupt" or "missing" or "evicted"
                    )
                        // Earlier versions persisted transient read errors. The stored descriptor
                        // is checked anew on every page, summary and export.
                        row["result_availability"] = "available";
                    if (Encoding.UTF8.GetByteCount(row.ToString(Formatting.None)) > RowBytes)
                    {
                        row["artifact"] = null;
                        row["failures_so_far"] = new JArray();
                        row["error"] = null;
                        row["current_test_full_name"] = null;
                        row["last_finished_test_full_name"] = null;
                        row["result_availability"] = "corrupt";
                    }
                    if (Encoding.UTF8.GetByteCount(row.ToString(Formatting.None)) > RowBytes)
                        continue;
                    var job = row.ToObject<PersistedJob>(JsonSerializer.Create());
                    if (linked)
                    {
                        // Missing or changed lists must not become an unfiltered run.
                        var link = job.run_admission;
                        job.run_admission = new JObject { ["phase"] = "invalid" };
                        if (!corrupt && id == state.current_job_id && status == "running" && selection != null)
                        {
                            try
                            {
                                if ((string)link["digest"] == SelectionDigest(id, job.mode, selection, out _))
                                {
                                    envelope["queued_filters"] = null;
                                    var restored = new JObject { ["phase"] = "queued", ["filters"] = selection };
                                    if (ValidRunAdmission(restored))
                                        job.run_admission = restored;
                                }
                            }
                            catch (InvalidDataException) { }
                            selection = null;
                        }
                        if ((string)job.run_admission["phase"] != "queued")
                            job.result_availability = "corrupt";
                    }
                    state.jobs.Add(job);
                }
                catch (Exception error)
                    when (error is JsonException || error is ArgumentException || error is OverflowException || error is InvalidCastException) { }
            }
            return state;
        }

        private static void TryRestoreFromSessionState()
        {
            try
            {
                string json = SessionState.GetString(SessionKeyJobs, string.Empty);
                if (string.IsNullOrWhiteSpace(json))
                {
                    var legacy = SessionState.GetString(SessionKeyCurrentJobId, string.Empty);
                    _currentJobId = string.IsNullOrWhiteSpace(legacy) ? null : legacy;
                    return;
                }

                var state = ReadHistory(json);
                if (state?.jobs == null)
                {
                    return;
                }

                lock (LockObj)
                {
                    Jobs.Clear();
                    foreach (var pj in state.jobs)
                    {
                        if (pj == null || string.IsNullOrWhiteSpace(pj.job_id))
                        {
                            continue;
                        }

                        var status = RestoredStatus(pj);
                        if (pj.artifact != null && status != ParseStatus(pj.status))
                        {
                            pj.artifact["status"] = status.ToString().ToLowerInvariant();
                            pj.artifact["export_revision"] = 2;
                        }
                        Jobs[pj.job_id] = new TestJob
                        {
                            JobId = pj.job_id,
                            Status = status,
                            Mode = pj.mode,
                            StartedUnixMs = pj.started_unix_ms,
                            FinishedUnixMs = pj.finished_unix_ms,
                            LastUpdateUnixMs = pj.last_update_unix_ms,
                            ExecutionStarted = pj.execution_started,
                            TotalTests = pj.total_tests,
                            ResumedTotalIsLowerBound = pj.resumed_total_is_lower_bound,
                            OmittedFailurePreviews = Math.Max(0, pj.omitted_failure_previews),
                            CompletedTests = pj.completed_tests,
                            CurrentTestFullName = pj.current_test_full_name,
                            CurrentTestStartedUnixMs = pj.current_test_started_unix_ms,
                            LastFinishedTestFullName = pj.last_finished_test_full_name,
                            LastFinishedUnixMs = pj.last_finished_unix_ms,
                            FailuresSoFar = pj.failures_so_far ?? new List<TestJobFailure>(),
                            Error = pj.error,
                            InitTimeoutMs = pj.init_timeout_ms,
                            RetainedSummary = pj.summary,
                            ResultArtifact = pj.artifact,
                            CompletionKind = pj.completion_kind,
                            AwaitingReloadResume = pj.awaiting_reload_resume,
                            ReloadGeneration = Math.Max(pj.reload_generation, pj.awaiting_reload_resume ? 1 : 0),
                            ResultAvailability = pj.result_availability ?? "legacy_unavailable",
                            NativeControl = pj.native_control,
                            RunAdmission = pj.run_admission,
                            RequestDigest = pj.request_digest,
                            Result = null,
                        };
                    }

                    foreach (var restored in Jobs.Values)
                    {
                        if (restored.NativeControl != null && (bool?)restored.NativeControl["settled"] != true)
                        {
                            restored.Control = NativeTestRunControl.Restore(restored.JobId, restored.NativeControl);
                            if (restored.Control != null)
                                BindControl(restored);
                        }
                    }

                    _currentJobId = string.IsNullOrWhiteSpace(state.current_job_id) ? null : state.current_job_id;
                    if (!string.IsNullOrEmpty(_currentJobId) && !Jobs.ContainsKey(_currentJobId))
                    {
                        _currentJobId = null;
                    }

                    // Missing native control, old progress, and an idle managed status cannot
                    // prove that Unity stopped. Keep the original job for callback recovery.
                    // Its original caller deadline still applies when observed through GetJob.
                }
            }
            catch (Exception)
            {
                // Restoration is best-effort; never block editor load.
                McpLog.Warn("[TestJobManager] Stored job history could not be restored.");
            }
        }

        private static string Preview(string text) => text == null ? null : TestJobResultStore.BoundedText(text, 256, out _);

        private static bool PersistToSessionState(bool force = false) => PersistToSessionStateCore(force, null);

        private static bool PersistToSessionStateCore(bool force, Func<bool> beforeWrite)
        {
            OperationActivity.Invalidate();
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            // Throttle non-critical updates to reduce overhead during large test runs
            if (!force && (now - _lastPersistUnixMs) < MinPersistIntervalMs)
            {
                return true;
            }

            try
            {
                PersistedState snapshot;
                int selectionSize = 0;
                HashSet<string> expiredIds;
                lock (LockObj)
                {
                    // Bound completed results in memory as well as SessionState. An active
                    // run must survive even when it is older than the completed history.
                    expiredIds = Jobs
                        .Values.Where(j => j.Status != TestJobStatus.Running && (j.NativeControl == null || (bool?)j.NativeControl["released"] == true))
                        .OrderBy(j => j.LastUpdateUnixMs)
                        .Take(Jobs.Count - MaxJobsToKeep)
                        .Select(j => j.JobId)
                        .ToHashSet();
                    var jobs = Jobs
                        .Values.Where(j => !expiredIds.Contains(j.JobId))
                        .OrderByDescending(j => j.LastUpdateUnixMs)
                        .Select(j => new PersistedJob
                        {
                            job_id = j.JobId,
                            status = j.Status.ToString().ToLowerInvariant(),
                            mode = j.Mode,
                            started_unix_ms = j.StartedUnixMs,
                            finished_unix_ms = j.FinishedUnixMs,
                            last_update_unix_ms = j.LastUpdateUnixMs,
                            execution_started = HasExecutionStarted(j),
                            total_tests = j.TotalTests,
                            resumed_total_is_lower_bound = j.ResumedTotalIsLowerBound,
                            omitted_failure_previews = j.OmittedFailurePreviews,
                            completed_tests = j.CompletedTests,
                            current_test_full_name = Preview(j.CurrentTestFullName),
                            current_test_started_unix_ms = j.CurrentTestStartedUnixMs,
                            last_finished_test_full_name = Preview(j.LastFinishedTestFullName),
                            last_finished_unix_ms = j.LastFinishedUnixMs,
                            failures_so_far = (j.FailuresSoFar ?? new List<TestJobFailure>())
                                .Take(FailureCap)
                                .Select(f => new TestJobFailure { FullName = Preview(f.FullName), Message = Preview(f.Message) })
                                .ToList(),
                            error = Preview(j.Error),
                            init_timeout_ms = j.InitTimeoutMs,
                            summary = j.RetainedSummary,
                            artifact = j.ResultArtifact,
                            completion_kind = j.CompletionKind,
                            awaiting_reload_resume = j.AwaitingReloadResume,
                            reload_generation = j.ReloadGeneration,
                            result_availability = j.ResultAvailability,
                            native_control = j.NativeControl,
                            request_digest = j.RequestDigest,
                            run_admission = j.Status != TestJobStatus.Running ? null : j.RunAdmission,
                        })
                        .ToList();

                    snapshot = new PersistedState { current_job_id = _currentJobId, jobs = jobs };
                    foreach (var persisted in jobs)
                    {
                        int Size() => Encoding.UTF8.GetByteCount(PersistedJson.Serialize(persisted));
                        int size = Size();
                        if (size <= RowBytes)
                            continue;
                        if (
                            persisted.job_id == _currentJobId
                            && (string)persisted.run_admission?["phase"] == "queued"
                            && persisted.run_admission["filters"] is JObject filters
                        )
                        {
                            snapshot.queued_filters = filters;
                            persisted.run_admission = new JObject
                            {
                                ["phase"] = "queued_selection",
                                ["digest"] = SelectionDigest(persisted.job_id, persisted.mode, filters, out selectionSize),
                            };
                            size = Size();
                        }
                        while (size > RowBytes && persisted.failures_so_far.Count > 0)
                        {
                            persisted.failures_so_far.RemoveAt(persisted.failures_so_far.Count - 1);
                            if (persisted.omitted_failure_previews < int.MaxValue)
                                persisted.omitted_failure_previews++;
                            size = Size();
                        }
                        if (size > RowBytes)
                        {
                            persisted.current_test_full_name = null;
                            persisted.last_finished_test_full_name = null;
                            persisted.error = null;
                            if (Size() > RowBytes)
                                throw new InvalidDataException("Test job row exceeds its byte limit.");
                        }
                    }
                }

                string encoded = PersistedJson.Serialize(snapshot);
                if (Encoding.UTF8.GetByteCount(encoded) > HistoryBytes + selectionSize)
                    throw new InvalidDataException("Test job metadata exceeds its byte limit.");
                if (beforeWrite != null && !beforeWrite())
                    return false;
                string current = snapshot.current_job_id ?? string.Empty;
                SessionState.SetString(SessionKeyCurrentJobId, current);
                // Record a conservative floor before dropping any owned receipt, including across reload.
                long retired = RetiredRequestsThrough();
                foreach (string id in expiredIds)
                    if (Jobs[id].RequestDigest != null && MutationIdentity.TryGetIssuedUnixMs(id, out long issued))
                        retired = Math.Max(retired, issued);
                if (expiredIds.Count > 0)
                    SessionState.SetString(SessionKeyRetiredRequests, retired.ToString(System.Globalization.CultureInfo.InvariantCulture));
                WriteHistory(SessionKeyJobs, encoded);
                if (SessionState.GetString(SessionKeyJobs, "") != encoded || SessionState.GetString(SessionKeyCurrentJobId, "") != current)
                    return false;
                try
                {
                    (ResultStoreOverride ?? _resultStore)?.ConfirmPublished(snapshot.jobs.Where(j => j.artifact != null).Select(j => j.artifact));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    McpLog.Warn("[TestJobManager] Preserved older test evidence after cleanup failed.");
                }
                lock (LockObj)
                    foreach (string id in expiredIds)
                    {
                        Jobs.Remove(id);
                        SessionState.EraseString(ScenePreparationKey(id));
                    }
                _lastPersistUnixMs = now;
                return true;
            }
            catch (Exception)
            {
                McpLog.Warn("[TestJobManager] Failed to persist bounded job metadata.");
                return false;
            }
        }

        internal static void AppendActivity(List<OperationActivityRow> rows)
        {
            lock (LockObj)
                foreach (var job in Jobs.Values)
                    rows.Add(OperationActivity.TestRow(job));
        }

        internal static bool PersistResultArtifactMetadata() => PersistToSessionState(force: true);

        private static void BindControl(TestJob job)
        {
            job.NativeControl = job.Control.State;
            job.Control.Persist = () => PersistToSessionState(force: true);
            if (!_controlMonitor)
            {
                _controlMonitor = true;
                EditorApplication.update += OnNativeControlEditorUpdate;
            }
        }

        internal static NativeTestRunControl EnsureNativeControl(string id, long timeoutMs = 0)
        {
            if (id == null || !Jobs.TryGetValue(id, out var job))
                return null;
            if (job.Control != null)
                return job.Control;
            job.Control = NativeTestRunControl.Create(id, timeoutMs);
            if (job.Control != null)
            {
                job.NativeControl = job.Control.State;
                if (!PersistToSessionState(force: true))
                {
                    job.Control.Dispose();
                    job.Control = null;
                    job.NativeControl = null;
                    throw new InvalidOperationException("Test job native control could not be persisted before execution.");
                }
                BindControl(job);
            }
            return job.Control;
        }

        internal static NativeTestRunControl ControlFor(string id) => id != null && Jobs.TryGetValue(id, out var job) ? job.Control : null;

        internal static long InitializationRemainingMs(string id, out long timeout)
        {
            timeout = DefaultInitializationTimeoutMs;
            if (id == null || !Jobs.TryGetValue(id, out var job))
                return timeout;
            if (job.InitTimeoutMs > 0)
                timeout = job.InitTimeoutMs;
            return timeout - Math.Max(0L, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - job.StartedUnixMs);
        }

        internal static void CheckInitializationDeadline(string id)
        {
            // Direct service callers and older integrations may have no queued admission.
            if (id != null && Jobs.TryGetValue(id, out var job) && job.RunAdmission != null && InitializationRemainingMs(id, out _) <= 0)
                throw new InvalidOperationException("Test job failed to initialize (tests did not start within timeout)");
        }

        internal static void FailUninvokedExecution(string id, string message)
        {
            if (id == null || id != CurrentJobId || !Jobs.TryGetValue(id, out var job) || (string)job.RunAdmission?["phase"] != "executing")
                return;
            // A reload can discard the task finalizer. Persist the known failure before an
            // executing record can be mistaken for a live runner awaiting a terminal callback.
            if (job.Control?.Requested == true)
            {
                if (job.Control.Released)
                    TickNativeControls();
                return;
            }
            FinalizeCurrentJobFromRunError(message);
        }

        internal static void CheckingSource(string id, bool checking)
        {
            if (id != null && Jobs.TryGetValue(id, out var job))
                job.CheckingSource = checking;
        }

        internal static bool IsKnownUnstarted(string id)
        {
            if (id == null || !Jobs.TryGetValue(id, out var job) || !string.IsNullOrEmpty(SessionState.GetString(SessionKeyAdmissionWrite, "")))
                return false;
            if (!ValidRunAdmission(job.RunAdmission) || (string)job.RunAdmission["phase"] != "queued")
                return false;
            return job.NativeControl == null
                || (bool?)job.NativeControl["native_invoked"] == false
                    && (bool?)job.NativeControl["observation_lost"] != true
                    && job.NativeControl["native_guid"]?.Type != JTokenType.String;
        }

        internal static bool ControlOwnsCallback(string id) => ControlFor(id)?.AcceptsCallback() ?? true;

        internal static bool NativeAdmissionBlocked => Jobs.Values.Any(job => job.Control != null && !job.Control.Released);
        internal static bool NativeRecoveryRequired =>
            Jobs.Values.Any(job => job.Control != null && !job.Control.Released && (string)job.Control.State["termination"] == "unknown");

        internal static Transport.NativeRecoveryDetails NativeRecoveryDetails =>
            Jobs
                .Values.Select(job => job.Control?.RecoveryDetails())
                .Where(details => details != null)
                .OrderBy(details =>
                    details.Mode == "restart_required" ? 0
                    : details.Mode == "unknown" ? 1
                    : 2
                )
                .FirstOrDefault();

        internal static bool OtherNativeAdmissionBlocked(string admittedJobId) =>
            Jobs.Values.Any(job =>
                job.Control != null
                && !job.Control.Released
                && (job.JobId != admittedJobId || job.Control.NativeGuid != null || (bool?)job.Control.State["native_invoked"] == true)
            );

        internal static void RetireQueuedControl(string id)
        {
            var control = ControlFor(id);
            if (control != null && control.NativeGuid == null)
                control.RetireQueued();
        }

        internal static object CancelJob(string id)
        {
            if (!Jobs.TryGetValue(id, out var job))
            {
                if (!NativeTestRunControl.Available)
                    throw new NotSupportedException("unsupported_native_test_control");
                throw new ArgumentException("Test job not found.");
            }
            bool uninvoked =
                job.Control == null && job.NativeControl == null
                || job.Control != null
                    && job.Control.NativeGuid == null
                    && (bool?)job.Control.State["native_invoked"] == false
                    && (bool?)job.Control.State["observation_lost"] != true;
            if (job.Status == TestJobStatus.Running && (string)job.RunAdmission?["phase"] == "queued" && uninvoked)
            {
                job.Status = TestJobStatus.Cancelled;
                job.CompletionKind = "cancelled";
                job.FinishedUnixMs = job.LastUpdateUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (_currentJobId == id)
                    _currentJobId = null;
                bool persisted = PersistAdmissionTransition(id);
                TestRunnerService.RetireJob(id, "Test job cancelled before native execution.");
                if (!persisted && !PersistAdmissionTransition(id, retryUninvokedWrite: true))
                    throw new InvalidOperationException("Test job cancellation could not be confirmed.");
                return new
                {
                    job_id = id,
                    status = "cancelled",
                    native_control = job.NativeControl,
                };
            }
            if (!NativeTestRunControl.Available)
                throw new NotSupportedException("unsupported_native_test_control");
            if (job.Control == null)
                throw new NotSupportedException("unsupported_native_test_control: job has no captured native control ownership");
            if (!job.Control.Released)
                job.Control.Request("user");
            TickNativeControls();
            return new
            {
                job_id = id,
                status = job.Status.ToString().ToLowerInvariant(),
                native_control = job.NativeControl,
            };
        }

        private static void OnNativeControlEditorUpdate()
        {
            foreach (var job in Jobs.Values.ToArray())
                if (job.Control != null && !job.Control.Released)
                    job.Control.NoteEditorUpdate();
            TickNativeControlsCore(fromEditorUpdate: true);
        }

        private static void TickNativeControls() => TickNativeControlsCore(fromEditorUpdate: false);

        private static void TickNativeControlsCore(bool fromEditorUpdate)
        {
            bool releasedNativeRun = false;
            foreach (var job in Jobs.Values.ToArray())
            {
                var control = job.Control;
                if (control == null || (bool?)control.State["settled"] == true)
                    continue;
                if (!control.Released)
                {
                    if (fromEditorUpdate)
                        control.TickFromEditorUpdate();
                    else
                        control.Tick();
                }
                if (!control.Released)
                    continue;
                // Capture leaves before cancellation classification clears CurrentJobId and
                // ConfirmNativeTermination releases the owning service's result adaptors.
                TestRunnerService.CheckpointObservedResults(job.JobId);
                var summary = job.RetainedSummary ?? job.Result?.Summary;
                if ((control.Requested || IsCancelledSummary(summary)) && job.Status == TestJobStatus.Running)
                {
                    bool stoppedBeforeStart = control.NativeGuid == null;
                    if (stoppedBeforeStart)
                        TestRunnerService.RetireJob(job.JobId, "Test job stopped before native execution.");
                    // The API bool acknowledges an intent, not the authoritative outcome.
                    // A retained callback summary survives reload even when Result is evicted.
                    bool partial = summary?.ResultState == "Partial";
                    if (partial)
                        summary = null;
                    bool cancelledResult = IsCancelledSummary(summary);
                    if (stoppedBeforeStart || cancelledResult || control.CancelAccepted && summary == null)
                    {
                        bool deadline = (string)control.State["reason"] == "deadline";
                        job.Status = deadline ? TestJobStatus.Failed : TestJobStatus.Cancelled;
                        job.CompletionKind = deadline ? "deadline_exceeded" : "cancelled";
                        job.Error = deadline ? "Native test job deadline exceeded." : null;
                        if (summary == null && !partial)
                            job.ResultAvailability = "unavailable";
                    }
                    else
                    {
                        job.Status = summary == null ? TestJobStatus.Failed : ClassifyObserved(job, summary);
                        job.CompletionKind =
                            summary != null ? "completed"
                            : job.ReloadGeneration > 0 ? "interrupted_by_reload"
                            : "interrupted";
                    }
                    job.FinishedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    job.LastUpdateUnixMs = job.FinishedUnixMs.Value;
                    if (_currentJobId == job.JobId)
                        _currentJobId = null;
                    TestRunStatus.MarkFinished();
                    PersistToSessionState(force: true);
                }
                releasedNativeRun |= control.NativeGuid != null;
                TestRunnerService.ConfirmNativeTermination(job.JobId);
                control.State["settled"] = true;
                job.ConsoleWindow?.Stop("settled");
                PersistToSessionState(force: true);
                control.Dispose();
            }
            if (!NativeAdmissionBlocked && _controlMonitor)
            {
                EditorApplication.update -= OnNativeControlEditorUpdate;
                _controlMonitor = false;
                TestRunnerNoThrottle.OnControlMonitorStopped(releasedNativeRun);
            }
        }

        private static long RetiredRequestsThrough() =>
            long.TryParse(SessionState.GetString(SessionKeyRetiredRequests, "0"), out long value) ? value : long.MaxValue;

        public static string StartJob(
            TestMode mode,
            TestFilterOptions filterOptions = null,
            long initTimeoutMs = 0,
            long runTimeoutMs = 0,
            string consoleWindowId = null
        ) => StartJob(out _, mode, filterOptions, initTimeoutMs, runTimeoutMs, consoleWindowId);

        internal static string StartJob(
            out TestJobAdmission admission,
            TestMode mode,
            TestFilterOptions filterOptions,
            long initTimeoutMs,
            long runTimeoutMs,
            string consoleWindowId,
            string requestedId = null,
            string requestSession = null
        )
        {
            admission = TestJobAdmission.NotCreated;
            if (runTimeoutMs < 0 || runTimeoutMs > MaxRunTimeoutMs)
                throw new ArgumentException("runTimeoutMs must be 1..86400000 when supplied.");
            if (runTimeoutMs > 0 && !NativeTestRunControl.Available)
                throw new NotSupportedException("unsupported_native_test_control");
            // Cap allocation before materializing the JSON request and its identity.
            if (filterOptions != null)
            {
                int count = 0;
                long bytes = 0;
                foreach (var names in new[] { filterOptions.TestNames, filterOptions.GroupNames, filterOptions.CategoryNames, filterOptions.AssemblyNames })
                {
                    if (names == null)
                        continue;
                    if (names.Length > SelectionCount - count)
                        throw new InvalidOperationException("Test job admission exceeds bounded metadata limits.");
                    count += names.Length;
                    foreach (string name in names)
                    {
                        int size = name == null ? 0 : Encoding.UTF8.GetByteCount(name);
                        bytes += size;
                        if (size > RowBytes || bytes > SelectionBytes)
                            throw new InvalidOperationException("Test job admission exceeds bounded metadata limits.");
                    }
                }
            }
            string digest = null;
            JToken frozenFilters = filterOptions == null ? JValue.CreateNull() : JObject.FromObject(filterOptions, JsonSerializer.Create());
            if (requestedId != null)
            {
                if (
                    requestSession != CompilationJobTracker.Ledger.SessionId
                    || !CompilationLedger.ValidId(requestedId)
                    || !MutationIdentity.TryGetIssuedUnixMs(requestedId, out long issued)
                )
                    throw new ArgumentException("Invalid test request identity or Editor session.");
                var identity = new JObject
                {
                    ["mode"] = mode.ToString(),
                    ["filters"] = frozenFilters,
                    ["init"] = Math.Min(Math.Max(initTimeoutMs, 0), MaxInitializationTimeoutMs),
                    ["timeout"] = runTimeoutMs,
                    ["console"] = consoleWindowId,
                };
                using var hasher = System.Security.Cryptography.SHA256.Create();
                digest = Convert.ToBase64String(hasher.ComputeHash(Encoding.UTF8.GetBytes(identity.ToString(Formatting.None))));
                // Detach the immutable snapshot so admission need not clone the entire list.
                identity["filters"] = null;
                if (Jobs.TryGetValue(requestedId, out var retained))
                {
                    if (retained.RequestDigest != digest)
                        throw new ArgumentException("test_request_conflict");
                    return requestedId;
                }
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (issued <= RetiredRequestsThrough() || now - issued > MaxRunTimeoutMs || issued > now + MutationIdentity.FutureSkewMs)
                    throw new ArgumentException("test_request_expired");
            }
            if (NativeAdmissionBlocked)
            {
                admission = TestJobAdmission.Busy;
                throw new InvalidOperationException("A Unity test run or native cleanup is already in progress.");
            }
            TestRunnerService.ThrowIfRetiredRunPending();
            // Non-positive values mean "use default". Keep initialization separate from the run deadline.
            if (initTimeoutMs < 0)
                initTimeoutMs = 0;
            if (initTimeoutMs > MaxInitializationTimeoutMs)
                initTimeoutMs = MaxInitializationTimeoutMs;

            string jobId = requestedId ?? Guid.NewGuid().ToString("N");
            long started = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string modeStr = mode.ToString();

            var job = new TestJob
            {
                JobId = jobId,
                RequestDigest = digest,
                Status = TestJobStatus.Running,
                Mode = modeStr,
                StartedUnixMs = started,
                FinishedUnixMs = null,
                LastUpdateUnixMs = started,
                TotalTests = null,
                CompletedTests = 0,
                CurrentTestFullName = null,
                CurrentTestStartedUnixMs = null,
                LastFinishedTestFullName = null,
                LastFinishedUnixMs = null,
                FailuresSoFar = new List<TestJobFailure>(),
                Error = null,
                Result = null,
                InitTimeoutMs = initTimeoutMs,
                RunAdmission = new JObject { ["phase"] = "queued", ["filters"] = frozenFilters },
            };

            var runner = MCPServiceLocator.Tests;
            RequireSupportedPolicy(runner, filterOptions);
            // Single lock scope for check-and-set to avoid TOCTOU race
            lock (LockObj)
            {
                if (!string.IsNullOrEmpty(_currentJobId))
                {
                    admission = TestJobAdmission.Busy;
                    throw new InvalidOperationException("A Unity test run is already in progress.");
                }
                // Failures after registration are uncertain unless rollback finishes before persistence or native execution.
                admission = TestJobAdmission.Unknown;
                Jobs[jobId] = job;
                _currentJobId = jobId;
            }
            if (runTimeoutMs > 0 || runner is TestRunnerService)
            {
                job.Control = NativeTestRunControl.Create(jobId, runTimeoutMs);
                if (job.Control == null && runTimeoutMs > 0)
                {
                    Jobs.Remove(jobId);
                    _currentJobId = null;
                    admission = TestJobAdmission.NotCreated;
                    throw new NotSupportedException("unsupported_native_test_control");
                }
                job.NativeControl = job.Control?.State;
            }
            // A deterministic serialization or size rejection has not made the
            // initial admission uncertain, so it must not leave the write marker set.
            bool validated = false;
            bool published = PersistToSessionStateCore(true, () =>
            {
                validated = true;
                return BeginAdmissionWrite(jobId, false);
            });
            if (!published || !FinishAdmissionWrite())
            {
                job.Control?.Dispose();
                Jobs.Remove(jobId);
                _currentJobId = null;
                if (!validated || PersistAdmissionTransition(jobId, retryUninvokedWrite: true))
                    admission = TestJobAdmission.NotCreated;
                throw new InvalidOperationException(
                    validated ? "Test job admission could not be persisted." : "Test job admission exceeds bounded metadata limits."
                );
            }
            if (job.Control != null)
                BindControl(job);

            // This domain already owns the original waiter; only a later domain may resume it.
            ResumingJobs.Add(jobId);
            job.ConsoleWindow = VerificationConsoleWindow.Claim(consoleWindowId, jobId, runTimeoutMs);
            // Kick the run (must be called on main thread; our command handlers already run there).
            Task<TestRunResult> task;
            try
            {
                task = runner.RunTestsAsync(mode, FiltersFor(job.RunAdmission));
            }
            catch (Exception ex)
            {
                // A synchronous startup failure has no task continuation to release the job.
                job.ConsoleWindow?.Stop("dispatch_failed");
                FinalizeFromTask(jobId, Task.FromException<TestRunResult>(ex));
                throw;
            }

            AttachFinalizer(jobId, task);

            return jobId;
        }

        private static bool PersistAdmissionTransition(string id, bool retryUninvokedWrite = false)
        {
            // Unlike initial admission, transitions must fence the old queued
            // entry even if encoding its replacement fails.
            return BeginAdmissionWrite(id, retryUninvokedWrite) && PersistToSessionState(force: true) && FinishAdmissionWrite();
        }

        private static bool BeginAdmissionWrite(string id, bool retryUninvokedWrite)
        {
            try
            {
                string pending = SessionState.GetString(SessionKeyAdmissionWrite, "");
                if (pending != "" && (!retryUninvokedWrite || pending != id))
                    return false;
                SessionState.SetString(SessionKeyAdmissionWrite, id);
                return SessionState.GetString(SessionKeyAdmissionWrite, "") == id;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool FinishAdmissionWrite()
        {
            try
            {
                SessionState.SetString(SessionKeyAdmissionWrite, "");
                return SessionState.GetString(SessionKeyAdmissionWrite, "") == "";
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool ValidRunAdmission(JToken token)
        {
            if (token is not JObject admission || admission.Count != 2 || admission["phase"]?.Type != JTokenType.String)
                return false;
            string phase = (string)admission["phase"];
            if (phase != "queued" && phase != "executing")
                return false;
            var filters = admission["filters"];
            if (filters?.Type == JTokenType.Null)
                return true;
            if (filters is not JObject options)
                return false;
            int standardFields = options.Count;
            if (options.ContainsKey("CaseId") || options.ContainsKey("DiscoverySnapshot"))
            {
                if (
                    options["CaseId"]?.Type != JTokenType.String
                    || string.IsNullOrWhiteSpace((string)options["CaseId"])
                    || options["DiscoverySnapshot"]?.Type != JTokenType.String
                    || !Guid.TryParseExact((string)options["DiscoverySnapshot"], "N", out _)
                )
                    return false;
                standardFields -= 2;
            }
            if (options["SceneSavePolicy"] is JToken scenePolicy)
            {
                if (scenePolicy.Type != JTokenType.String || (string)scenePolicy != "save" && (string)scenePolicy != "preserve")
                    return false;
                standardFields--;
            }
            if (standardFields != 4 && standardFields != 6)
                return false;
            if (standardFields == 6)
            {
                if (options["RequireSourceFreshness"]?.Type != JTokenType.Boolean)
                    return false;
                var source = options["SourceToken"];
                bool validSource = source?.Type == JTokenType.String && System.Text.RegularExpressions.Regex.IsMatch((string)source, "\\A[a-f0-9]{64}\\z");
                if ((bool)options["RequireSourceFreshness"] ? !validSource : source?.Type != JTokenType.Null && !validSource)
                    return false;
            }
            foreach (string key in SelectorFields)
            {
                var value = options[key];
                if (value?.Type == JTokenType.Null)
                    continue;
                if (value is not JArray array || array.Any(item => item.Type != JTokenType.String && item.Type != JTokenType.Null))
                    return false;
            }
            return true;
        }

        private static TestFilterOptions FiltersFor(JObject admission) =>
            admission["filters"].Type == JTokenType.Null ? null : admission["filters"].ToObject<TestFilterOptions>(JsonSerializer.Create());

        private static void RequireSupportedPolicy(ITestRunnerService runner, TestFilterOptions options)
        {
            if (options?.CaseId != null && runner is not TestRunnerService)
                throw new InvalidOperationException("The installed test runner cannot resolve discovery case identities.");
            if (options?.SceneSavePolicy != null && runner is not ITestSceneSavePolicy)
                throw new InvalidOperationException("The installed test runner does not support explicit scene save policies.");
        }

        internal static void MarkRunExecuting(string id)
        {
            if (id == null)
                return;
            if (!Jobs.TryGetValue(id, out var job) || job.Status != TestJobStatus.Running)
                throw new InvalidOperationException("Test job admission is no longer queued.");
            // Jobs created by older clients or test integrations have no admission record.
            if (job.RunAdmission == null)
                return;
            if ((string)job.RunAdmission["phase"] != "queued")
                throw new InvalidOperationException("Test job admission is no longer queued.");
            CheckInitializationDeadline(id);
            job.RunAdmission["phase"] = "executing";
            // The local ExecutionSettings now own the filters. An executing job must never replay them.
            job.RunAdmission["filters"] = JValue.CreateNull();
            if (!PersistAdmissionTransition(id))
            {
                var error = new InvalidOperationException("Test job execution fence could not be persisted.");
                job.Control?.RetireQueued();
                FinalizeFromTask(id, Task.FromException<TestRunResult>(error));
                // Only a verified terminal replacement can clear this job's failed-write marker.
                PersistAdmissionTransition(id, retryUninvokedWrite: true);
                throw error;
            }
            // Serializing and verifying the execution fence can itself consume the remaining budget.
            CheckInitializationDeadline(id);
        }

        private static void ResumeQueuedJobsAfterReload()
        {
            EditorApplication.update -= ResumeQueuedJobsAfterReload;
            string id = CurrentJobId;
            if (id == null || !Jobs.TryGetValue(id, out var job) || job.Status != TestJobStatus.Running || (string)job.RunAdmission?["phase"] != "queued")
                return;
            if (!string.IsNullOrEmpty(SessionState.GetString(SessionKeyAdmissionWrite, "")))
                return;
            if (!ValidRunAdmission(job.RunAdmission) || !Enum.TryParse(job.Mode, out TestMode mode) || !Enum.IsDefined(typeof(TestMode), mode))
                return;
            if (job.NativeControl != null && job.Control == null)
                return;
            if (
                job.Control != null
                && (
                    (bool?)job.Control.State["native_invoked"] != false
                    || (bool?)job.Control.State["observation_lost"] == true
                    || job.Control.Released
                    || job.Control.Requested
                )
            )
                return;
            if (ResumingJobs.Contains(id))
                return;
            if (InitializationRemainingMs(id, out _) <= 0)
            {
                TestRunnerService.RetireJob(id, "Test job failed to initialize (tests did not start within timeout)");
                FinalizeFromTask(
                    id,
                    Task.FromException<TestRunResult>(new TimeoutException("Test job failed to initialize (tests did not start within timeout)"))
                );
                return;
            }
            if (EditorStateCache.GetActualIsCompiling() || EditorApplication.isUpdating || EditorStateCache.IsDomainReloadPending)
            {
                EditorApplication.update += ResumeQueuedJobsAfterReload;
                return;
            }
            if (!ResumingJobs.Add(id))
                return;
            try
            {
                var runner = MCPServiceLocator.Tests;
                var options = FiltersFor(job.RunAdmission);
                RequireSupportedPolicy(runner, options);
                var task = runner.RunTestsAsync(mode, options);
                AttachFinalizer(id, task);
            }
            catch (Exception ex)
            {
                FinalizeFromTask(id, Task.FromException<TestRunResult>(ex));
            }
        }

        private static void AttachFinalizer(string jobId, Task<TestRunResult> task)
        {
            task.ContinueWith(
                t =>
                    EditorApplication.delayCall += () =>
                    {
                        try
                        {
                            FinalizeFromTask(jobId, t);
                        }
                        catch (Exception ex)
                        {
                            McpLog.Error($"[TestJobManager] Finalize failed: {ex.Message}\n{ex.StackTrace}");
                        }
                    },
                TaskScheduler.Default
            );
        }

        public static TestRunResult FinalizeCurrentJobFromRunFinished(TestRunResult resultPayload, TestRunResult previous = null)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            lock (LockObj)
            {
                if (string.IsNullOrEmpty(_currentJobId) || !Jobs.TryGetValue(_currentJobId, out var job))
                    return resultPayload;
                job.LastUpdateUnixMs = now;
                job.FinishedUnixMs = now;
                bool interrupted = resultPayload == null;
                bool cancelled = IsCancelledSummary(resultPayload?.Summary);
                bool checkpointUnavailable = false;
                var incoming = resultPayload;
                if (resultPayload != null)
                {
                    try
                    {
                        previous ??= RestoreResult(job);
                        if (previous != null || job.ReloadGeneration > 0 || resultPayload.ReconcileLiveOutcomes)
                        {
                            var priorRows = SnapshotForMerge(previous?.Results);
                            var incomingRows = SnapshotForMerge(resultPayload.Results);
                            var rows = MergeResults(priorRows, incomingRows, job);
                            int total = Math.Max(rows.Count, Math.Max(resultPayload.Total, previous?.Total ?? 0));
                            var (passed, failed, skipped, inconclusive) = CountOutcomes(rows);
                            int unrepresented = total - passed - failed - skipped - inconclusive;
                            // A childless final suite can reuse the live callbacks while
                            // reporting a new outcome. Equal row counts do not prove agreement.
                            if (
                                unrepresented > 0
                                || (previous?.Total ?? 0) > priorRows.Count
                                || resultPayload.Total > incomingRows.Count
                                || Math.Max(resultPayload.Failed, previous?.Failed ?? 0) > failed
                                || Math.Max(resultPayload.Inconclusive, previous?.Inconclusive ?? 0) > inconclusive
                                || Math.Max(resultPayload.Skipped, previous?.Skipped ?? 0) > skipped
                            )
                            {
                                // Count only the portion of each summary that has no matching detail in its own callback.
                                // Merged rows already account for replayed leaves, even when the replay changed outcomes.
                                var priorCounts = CountOutcomes(priorRows);
                                var incomingCounts = resultPayload.FinalDetailCounts ?? CountOutcomes(incomingRows);
                                var detailed = (Failed: failed, Skipped: skipped, Inconclusive: inconclusive);
                                int progressFailure = failed == 0 && (job.FailuresSoFar?.Count > 0 || job.OmittedFailurePreviews > 0) ? 1 : 0;
                                failed += TakeUnrepresented(
                                    Math.Max(progressFailure, (previous?.Failed ?? 0) - priorCounts.Failed),
                                    resultPayload.Failed - incomingCounts.Failed
                                );
                                skipped += TakeUnrepresented((previous?.Skipped ?? 0) - priorCounts.Skipped, resultPayload.Skipped - incomingCounts.Skipped);
                                inconclusive += TakeUnrepresented(
                                    (previous?.Inconclusive ?? 0) - priorCounts.Inconclusive,
                                    resultPayload.Inconclusive - incomingCounts.Inconclusive
                                );
                                passed += TakeUnrepresented((previous?.Passed ?? 0) - priorCounts.Passed, resultPayload.Passed - incomingCounts.Passed);

                                // A full checkpoint can leave zero free slots for a later summary without rows.
                                // Retain non-pass evidence without inventing another leaf or counting a known replay twice.
                                int Missing(int prior, int current, int represented) => Math.Max(0, Math.Max(prior, current) - represented);
                                int missingFailures = Missing(
                                    (previous?.Failed ?? 0) - Math.Max(0, priorCounts.Failed - detailed.Failed),
                                    resultPayload.Failed - Math.Max(0, incomingCounts.Failed - detailed.Failed),
                                    failed
                                );
                                Replace(ref passed, ref failed, ref missingFailures);
                                Replace(ref skipped, ref failed, ref missingFailures);
                                Replace(ref inconclusive, ref failed, ref missingFailures);
                                int missingInconclusive = Missing(
                                    (previous?.Inconclusive ?? 0) - Math.Max(0, priorCounts.Inconclusive - detailed.Inconclusive),
                                    resultPayload.Inconclusive - Math.Max(0, incomingCounts.Inconclusive - detailed.Inconclusive),
                                    inconclusive
                                );
                                Replace(ref passed, ref inconclusive, ref missingInconclusive);
                                Replace(ref skipped, ref inconclusive, ref missingInconclusive);
                                int missingSkipped = Missing(
                                    (previous?.Skipped ?? 0) - Math.Max(0, priorCounts.Skipped - detailed.Skipped),
                                    resultPayload.Skipped - Math.Max(0, incomingCounts.Skipped - detailed.Skipped),
                                    skipped
                                );
                                Replace(ref passed, ref skipped, ref missingSkipped);

                                static void Replace(ref int source, ref int target, ref int deficit)
                                {
                                    int count = Math.Min(source, deficit);
                                    source -= count;
                                    target += count;
                                    deficit -= count;
                                }
                            }

                            int TakeUnrepresented(int prior, int current)
                            {
                                int count = Math.Min(unrepresented, Math.Max(0, Math.Max(prior, current)));
                                unrepresented -= count;
                                return count;
                            }

                            int expected = job.TotalTests.GetValueOrDefault();
                            bool completeRows = rows.Count >= expected;
                            interrupted =
                                !cancelled
                                && (
                                    total < expected
                                    || (job.TotalTests.HasValue && !job.ResumedTotalIsLowerBound && total > expected)
                                    || resultPayload.Total < expected && !completeRows
                                    || job.ResumedCount.HasValue && (job.ResumedIds == null || job.ResumedIds.Count != 0)
                                );
                            var summary = new TestRunSummary(
                                total,
                                passed,
                                failed,
                                skipped,
                                Math.Max(rows.Sum(r => r.DurationSeconds), resultPayload.Summary.DurationSeconds),
                                cancelled ? resultPayload.Summary.ResultState
                                    : interrupted ? "Partial"
                                    : failed > 0 ? "Failed"
                                    : resultPayload.Summary.ResultState,
                                inconclusive
                            );
                            string captureFailure = resultPayload.Availability == "available" ? null : resultPayload.Availability;
                            resultPayload = new TestRunResult(summary, rows)
                            {
                                // Keep the capture limit/error visible. Retained pages are still useful,
                                // but a short checkpoint is not a newly complete detail artifact.
                                Availability = captureFailure,
                                Artifact = captureFailure == null ? null : job.ResultArtifact,
                            };
                        }
                        else if (!cancelled && job.TotalTests is int initialTotal)
                        {
                            interrupted = resultPayload.Total < initialTotal || !job.ResumedTotalIsLowerBound && resultPayload.Total > initialTotal;
                            if (interrupted)
                            {
                                // Native disposal can settle after this callback or after a reload.
                                // Preserve the partial verdict separately from the captured leaf bytes.
                                var partial = new TestRunSummary(
                                    resultPayload.Total,
                                    resultPayload.Passed,
                                    resultPayload.Failed,
                                    resultPayload.Skipped,
                                    resultPayload.Summary.DurationSeconds,
                                    "Partial",
                                    resultPayload.Inconclusive
                                );
                                resultPayload = new TestRunResult(partial, resultPayload.Results)
                                {
                                    Availability = resultPayload.Availability,
                                    Artifact = resultPayload.Artifact,
                                };
                            }
                        }
                    }
                    catch (Exception)
                    {
                        // Missing/expired checkpoint evidence cannot establish a complete resumed run.
                        // It also cannot override an authoritative native cancellation or discard
                        // the incoming callback's independently captured result artifact.
                        checkpointUnavailable = true;
                        if (cancelled)
                            resultPayload = incoming;
                        else
                        {
                            interrupted = true;
                            job.ResultAvailability = "partial_checkpoint_unavailable";
                            resultPayload = null;
                        }
                    }
                }
                job.Status = interrupted ? TestJobStatus.Failed : ClassifyObserved(job, resultPayload?.Summary);
                job.Error = interrupted ? "Test execution ended without a complete result." : null;
                if (resultPayload != null)
                {
                    job.Result = resultPayload;
                    RetainResult(job, resultPayload);
                    if (checkpointUnavailable)
                        job.ResultAvailability = "partial_checkpoint_unavailable";
                    job.TotalTests = Math.Max(job.TotalTests.GetValueOrDefault(), resultPayload.Total);
                    job.CompletedTests = resultPayload.Total;
                    if (interrupted && job.ResultArtifact != null && job.ResultAvailability == "available")
                        job.ResultAvailability = "partial";
                }
                if (interrupted)
                    job.CompletionKind = job.ReloadGeneration > 0 ? "interrupted_by_reload" : "interrupted";
                job.CurrentTestFullName = null;
                job.CurrentTestStartedUnixMs = null;
                if (job.Control?.Requested == true && !job.Control.Released)
                {
                    job.Status = TestJobStatus.Running;
                    job.FinishedUnixMs = null;
                    job.CompletionKind = "cancellation_pending";
                }
                else
                    _currentJobId = null;
            }
            PersistToSessionState(force: true);
            return resultPayload;
        }

        internal static void FinalizeCurrentJobFromRunError(string message)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            lock (LockObj)
            {
                if (string.IsNullOrEmpty(_currentJobId) || !Jobs.TryGetValue(_currentJobId, out var job))
                {
                    return;
                }
                job.Status = TestJobStatus.Failed;
                job.Error = message;
                job.CompletionKind = job.ReloadGeneration > 0 ? "interrupted_by_reload" : "interrupted";
                job.LastUpdateUnixMs = now;
                job.FinishedUnixMs = now;
                job.CurrentTestFullName = null;
                job.CurrentTestStartedUnixMs = null;
                _currentJobId = null;
            }
            PersistToSessionState(force: true);
        }

        internal static bool NeedsResumedMembership(string jobId) =>
            jobId != null
            && Jobs.TryGetValue(jobId, out var job)
            && job.ReloadGeneration > 0
            && (job.ResumedTotalIsLowerBound || !job.TotalTests.HasValue && job.CompletedTests > 0);

        private static int OutstandingAfterReload(TestJob job)
        {
            if (job.ResumedIds == null)
                return job.ResumedCount.Value;
            int outstanding = job.ResumedIds.Count;
            if (outstanding == 0 || job.CompletedTests == 0)
                return outstanding;
            // A resumed suite can include a completed leaf from an older generation.
            // Match only unambiguous structural aliases, as in MergeResults. Do
            // not consume the live ID: its callback is still required in this run.
            try
            {
                var aliases = job.ResumedIds.Values.Where(a => a != null).ToHashSet();
                if (aliases.Count == 0)
                    return outstanding;
                var rows = RestoreResult(job)?.Results;
                if (rows == null)
                    return outstanding;
                return outstanding
                    - rows.Where(r => r.ReloadIdentity != null && aliases.Contains(r.ReloadIdentity))
                        .GroupBy(r => r.ReloadIdentity)
                        .Count(g => g.Count() == 1 && g.First().IdentityGeneration != job.ReloadGeneration && g.First().TestId != null);
            }
            catch (Exception)
            {
                // A missing or unreadable checkpoint cannot establish overlap.
                return outstanding;
            }
        }

        public static void OnRunStarted(int? totalTests, Dictionary<string, string> resumedIds = null)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            lock (LockObj)
            {
                if (string.IsNullOrEmpty(_currentJobId) || !Jobs.TryGetValue(_currentJobId, out var job))
                {
                    return;
                }

                job.LastUpdateUnixMs = now;
                // Expected run size and evidence survive resumed/repeated RunStarted.
                // The waiting flag describes liveness only, never membership or reload history.
                job.ExecutionStarted = true;
                // After reload Unity may describe only the remaining subtree. Without a
                // pre-reload count this is a minimum, not a ceiling on the merged run.
                if (totalTests.HasValue && !job.TotalTests.HasValue && job.ReloadGeneration > 0 && job.CompletedTests > 0)
                    job.ResumedTotalIsLowerBound = true;
                if (totalTests.HasValue)
                {
                    job.TotalTests = Math.Max(job.TotalTests.GetValueOrDefault(), totalTests.Value);
                    if (job.ResumedTotalIsLowerBound && totalTests.Value >= job.ResumedCount.GetValueOrDefault())
                    {
                        job.ResumedCount = totalTests;
                        job.ResumedIds = null;
                        if (resumedIds?.Count == totalTests.Value)
                        {
                            var unique = resumedIds
                                .Values.Where(v => !string.IsNullOrEmpty(v))
                                .GroupBy(v => v)
                                .Where(g => g.Count() == 1)
                                .Select(g => g.Key)
                                .ToHashSet();
                            job.ResumedIds = resumedIds.ToDictionary(
                                p => TestRunTestResult.Identity(p.Key),
                                p => unique.Contains(p.Value) ? TestRunTestResult.Identity(p.Value) : null
                            );
                        }
                    }
                }
                job.AwaitingReloadResume = false;
            }
            PersistToSessionState(force: true);
        }

        public static void OnTestStarted(string testFullName)
        {
            if (string.IsNullOrWhiteSpace(testFullName))
            {
                return;
            }

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            lock (LockObj)
            {
                if (string.IsNullOrEmpty(_currentJobId) || !Jobs.TryGetValue(_currentJobId, out var job))
                {
                    return;
                }

                job.LastUpdateUnixMs = now;
                job.AwaitingReloadResume = false;
                job.ExecutionStarted = true;
                job.CurrentTestFullName = testFullName;
                job.CurrentTestStartedUnixMs = now;
            }
            PersistToSessionState();
        }

        public static void OnLeafTestFinished(string testFullName, bool isFailure, string message)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            lock (LockObj)
            {
                if (string.IsNullOrEmpty(_currentJobId) || !Jobs.TryGetValue(_currentJobId, out var job))
                {
                    return;
                }

                job.LastUpdateUnixMs = now;
                job.AwaitingReloadResume = false;
                job.ExecutionStarted = true;
                job.CompletedTests = Math.Max(0, job.CompletedTests + 1);
                job.LastFinishedTestFullName = testFullName;
                job.LastFinishedUnixMs = now;

                if (isFailure)
                {
                    job.FailuresSoFar ??= new List<TestJobFailure>();
                    if (job.FailuresSoFar.Count < FailureCap)
                    {
                        job.FailuresSoFar.Add(
                            new TestJobFailure
                            {
                                FullName = Preview(testFullName),
                                Message = string.IsNullOrWhiteSpace(message) ? "Test failed" : Preview(message),
                            }
                        );
                    }
                    else if (job.OmittedFailurePreviews < int.MaxValue)
                        job.OmittedFailurePreviews++;
                }
            }
            PersistToSessionState();
        }

        public static void OnRunFinished()
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            lock (LockObj)
            {
                if (string.IsNullOrEmpty(_currentJobId) || !Jobs.TryGetValue(_currentJobId, out var job))
                {
                    return;
                }

                job.LastUpdateUnixMs = now;
                job.CurrentTestFullName = null;
            }
            PersistToSessionState(force: true);
        }

        internal static object ReadConsoleWindow(string jobId, string windowId)
        {
            if (jobId != null && Jobs.TryGetValue(jobId, out var job) && job.ConsoleWindow != null)
                return job.ConsoleWindow.Read(windowId, jobId);
            return Tools.ConsoleTailCursor.Failure("verification_console_window_unavailable");
        }

        internal static TestJob GetCompletedJobForExport(string jobId)
        {
            if (string.IsNullOrWhiteSpace(jobId))
                return null;

            // Export observes completed results; polling's initialization timeout must not
            // retire an active or pending run as a side effect of a read-only request.
            lock (LockObj)
            {
                if (
                    !Jobs.TryGetValue(jobId, out var job)
                    || (job.Status != TestJobStatus.Succeeded && job.Status != TestJobStatus.Failed && job.Status != TestJobStatus.Inconclusive)
                    || job.CompletionKind != "completed"
                    || job.ResultArtifact == null
                    || job.RetainedSummary == null
                    || (job.ResultAvailability != "available" && job.ResultAvailability != "legacy_unavailable")
                )
                    return null;
                return job;
            }
        }

        internal static TestJob GetJob(string jobId)
        {
            if (string.IsNullOrWhiteSpace(jobId))
            {
                return null;
            }

            TestJob jobToReturn = null;
            bool shouldPersist = false;
            bool retiredCurrentJob = false;
            lock (LockObj)
            {
                if (!Jobs.TryGetValue(jobId, out var job))
                {
                    return null;
                }

                // A bounded RunStarted count may be unknown even though execution is live.
                // Only jobs without execution evidence remain subject to the startup deadline.
                if (job.Status == TestJobStatus.Running && !HasExecutionStarted(job) && job.Control?.Requested != true)
                {
                    long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    if (
                        !EditorStateCache.GetActualIsCompiling()
                        && !EditorApplication.isUpdating
                        && InitializationRemainingMs(jobId, out long initTimeout) <= 0
                    )
                    {
                        McpLog.Warn($"[TestJobManager] Job {jobId} failed to initialize within {initTimeout}ms, auto-failing");
                        job.Status = TestJobStatus.Failed;
                        job.Error = job.CheckingSource
                            ? $"Test job failed to initialize during source freshness verification (initialization timeout {initTimeout}ms)"
                            : "Test job failed to initialize (tests did not start within timeout)";
                        job.CompletionKind = "interrupted";
                        job.FinishedUnixMs = now;
                        job.LastUpdateUnixMs = now;
                        if (_currentJobId == jobId)
                        {
                            _currentJobId = null;
                            retiredCurrentJob = true;
                            // Keep TestRunStatus in sync: when initialization times out, neither
                            // RunStarted nor RunFinished fires, so the running flag would otherwise leak.
                            // Only clear it if this job is still the active one — a newer job may have taken over.
                            TestRunStatus.MarkFinished();
                        }
                        shouldPersist = true;
                    }
                }

                jobToReturn = job;
            }

            if (retiredCurrentJob)
                TestRunnerService.RetireJob(jobId, jobToReturn.Error);
            if (shouldPersist)
            {
                PersistToSessionState(force: true);
            }
            return jobToReturn;
        }

        internal static object ToSerializable(TestJob job, bool includeDetails, bool includeFailedTests)
        {
            if (job == null)
            {
                return null;
            }

            object resultPayload = null;
            string availability = job.ResultAvailability;
            if (job.Status != TestJobStatus.Running)
            {
                try
                {
                    var result = RestoreResult(job);
                    if (result != null)
                        resultPayload = result.ToSerializable(job.Mode, includeDetails, includeFailedTests);
                }
                catch (Exception error)
                {
                    availability = error is FileNotFoundException ? (error.Message == "evicted" ? "evicted" : "missing") : "corrupt";
                    if (job.RetainedSummary != null)
                        resultPayload = new
                        {
                            mode = job.Mode,
                            summary = job.RetainedSummary.ToSerializable(),
                            results = (object)null,
                        };
                }
            }

            var recovery = job.Control?.RecoveryDetails();
            bool focused = InternalEditorUtility.isApplicationActive;
            bool background = UnityEngine.Application.runInBackground;
            bool compiling = EditorStateCache.GetActualIsCompiling();
            bool importing = EditorApplication.isUpdating;
            bool stuck = IsStuck(job);
            return new
            {
                job_id = job.JobId,
                status = job.Status.ToString().ToLowerInvariant(),
                mode = job.Mode,
                started_unix_ms = job.StartedUnixMs,
                finished_unix_ms = job.FinishedUnixMs,
                last_update_unix_ms = job.LastUpdateUnixMs,
                progress = new
                {
                    completed = job.CompletedTests,
                    total = job.TotalTests,
                    current_test_full_name = job.CurrentTestFullName,
                    current_test_started_unix_ms = job.CurrentTestStartedUnixMs,
                    last_finished_test_full_name = job.LastFinishedTestFullName,
                    last_finished_unix_ms = job.LastFinishedUnixMs,
                    stuck_suspected = stuck,
                    editor_is_focused = focused,
                    run_in_background = background,
                    blocked_reason = job.Status == TestJobStatus.Running ? RunningBlockedReason(stuck, focused, background, compiling, importing) : null,
                    failures_so_far = BuildFailuresPayload(job.FailuresSoFar),
                    failures_capped = job.OmittedFailurePreviews > 0 || job.FailuresSoFar?.Count >= FailureCap,
                },
                error = job.Error,
                scene_preparation = ReadScenePreparation(job.JobId),
                result = resultPayload,
                native_control = job.NativeControl,
                recovery,
                recovery_action = recovery?.Action,
                native_cleanup_diagnostics = job.Control?.Diagnostics(),
                no_throttle_diagnostics = TestRunnerNoThrottle.Diagnostics(),
                result_truncated_count = (int?)job.ResultArtifact?["truncated_result_count"] ?? 0,
                completion_kind = job.CompletionKind,
                result_availability = availability ?? (job.Result == null ? "legacy_unavailable" : "available"),
                diagnostics = BuildDiagnostics(
                    job,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    UnityEngine.Application.unityVersion,
                    UnityEngine.Application.platform.ToString(),
                    UnityEngine.SystemInfo.graphicsDeviceType.ToString(),
                    focused,
                    compiling,
                    importing
                ),
            };
        }

        // Per-scene evidence survives Play Mode reload without consuming the small
        // admission record that fences queued native work. It expires with the job.
        private static string ScenePreparationKey(string id) => "MCPForUnity.TestScenePreparation." + id;

        internal static void RecordScenePreparation(string id, JObject evidence)
        {
            if (id != null)
                SessionState.SetString(ScenePreparationKey(id), evidence.ToString(Formatting.None));
        }

        private static JObject ReadScenePreparation(string id)
        {
            string value = SessionState.GetString(ScenePreparationKey(id), "");
            return string.IsNullOrEmpty(value) ? null : JObject.Parse(value);
        }

        internal static void CheckpointObservedResults(string jobId, IReadOnlyList<UnityEditor.TestTools.TestRunner.Api.ITestResultAdaptor> leaves)
        {
            if (
                jobId == null
                || !Jobs.TryGetValue(jobId, out var job)
                || job.CompletionKind == "completed"
                || IsCancelledSummary(job.RetainedSummary ?? job.Result?.Summary)
                || leaves.Count == 0
            )
                return;
            try
            {
                var previous = SnapshotForMerge(RestoreResult(job)?.Results);
                var captured = TestRunResult.Create(null, leaves, identityGeneration: job.ReloadGeneration).Results;
                var rows = MergeResults(previous, SnapshotForMerge(captured), job);
                var (passed, failed, skipped, inconclusive) = CountOutcomes(rows);
                var summary = new TestRunSummary(rows.Count, passed, failed, skipped, rows.Sum(r => r.DurationSeconds), "Partial", inconclusive);
                var partial = new TestRunResult(summary, rows);
                var artifact = ResultStore.Save(job.JobId, job.Mode, partial, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                job.Result = new TestRunResult(summary, ResultStore.Results(job.JobId, artifact));
                job.RetainedSummary = summary;
                job.ResultArtifact = artifact;
                job.ResultAvailability = "partial";
                job.CompletedTests = rows.Count;
            }
            catch (Exception)
            {
                job.ResultAvailability = "partial_checkpoint_unavailable";
            }
        }

        // StoredResults opens and verifies shards on each enumeration. Reuse the
        // same rows for alias matching, outcome precedence and summary counts.
        // Keep this snapshot local to the merge. History and pages stay lazy.
        private static IReadOnlyList<TestRunTestResult> SnapshotForMerge(IReadOnlyList<TestRunTestResult> rows)
        {
            if (rows == null)
                return Array.Empty<TestRunTestResult>();
            if (rows is TestRunTestResult[] || rows is List<TestRunTestResult>)
                return rows;
            return rows.ToArray();
        }

        internal static (int Passed, int Failed, int Skipped, int Inconclusive) CountOutcomes(IReadOnlyList<TestRunTestResult> rows)
        {
            int passed = 0,
                failed = 0,
                skipped = 0,
                inconclusive = 0;
            foreach (var row in rows)
            {
                if (TestRunTestResult.HasStatus(row.State, "Passed"))
                    passed++;
                else if (TestRunTestResult.HasStatus(row.State, "Skipped"))
                    skipped++;
                else if (row.IsInconclusive)
                    inconclusive++;
                else if (row.IsFailure)
                    failed++;
            }
            return (passed, failed, skipped, inconclusive);
        }

        private static List<TestRunTestResult> MergeResults(IReadOnlyList<TestRunTestResult> previous, IReadOnlyList<TestRunTestResult> captured, TestJob job)
        {
            // Id is scoped to the managed generation. Unity's UniqueName is structural
            // (ancestor path and generated-case index); use it across reload only when
            // unambiguous in both sets. Never infer identity from the display FullName.
            var rows = new List<TestRunTestResult>();
            var identities = new Dictionary<(int Generation, string Id), int>();
            var priorAliases = new Dictionary<string, int>(StringComparer.Ordinal);
            int seen = 0;
            var newAliases = captured
                .Where(r => r.ReloadIdentity != null)
                .GroupBy(r => r.ReloadIdentity)
                .Where(g => g.Count() == 1 || g.First().TestId != null && g.Select(r => r.TestId).Distinct().Count() == 1)
                .Select(g => g.Key)
                .ToHashSet();
            foreach (var row in previous.Concat(captured))
            {
                // A replay can settle its current ID even if an older failure
                // wins the result merge. Observe membership before choosing a row.
                if (job.ResumedIds != null && row.TestId != null && row.IdentityGeneration == job.ReloadGeneration)
                    job.ResumedIds.Remove(row.TestId);
                bool priorRow = seen++ < previous.Count;
                var key = (row.IdentityGeneration, row.TestId);
                int index = -1;
                bool found = row.TestId != null && identities.TryGetValue(key, out index);
                if (
                    !found
                    && row.ReloadIdentity != null
                    && newAliases.Contains(row.ReloadIdentity)
                    && !priorRow
                    && priorAliases.TryGetValue(row.ReloadIdentity, out int aliasIndex)
                    && aliasIndex >= 0
                    && rows[aliasIndex].IdentityGeneration != row.IdentityGeneration
                )
                {
                    index = aliasIndex;
                    found = true;
                }
                if (priorRow && row.ReloadIdentity != null)
                {
                    // A structural alias can outlive an unavailable generation-local ID.
                    if (!priorAliases.TryAdd(row.ReloadIdentity, found ? index : rows.Count))
                        priorAliases[row.ReloadIdentity] = -1;
                }
                if (found)
                {
                    rows[index] = rows[index].MergeOutcome(row);
                    if (row.TestId != null)
                        identities[key] = index;
                }
                else
                {
                    if (rows.Count >= 10000)
                        throw new InvalidDataException("quota_exceeded");
                    if (row.TestId != null)
                        identities[key] = rows.Count;
                    rows.Add(row);
                }
            }
            return rows;
        }

        private static void RetainResult(TestJob job, TestRunResult result)
        {
            if (result == null)
            {
                job.CompletionKind = job.ReloadGeneration > 0 ? "interrupted_by_reload" : "interrupted";
                return;
            }
            var previousArtifact = job.ResultArtifact;
            job.CompletionKind = IsCancelledSummary(result.Summary) ? "cancelled" : "completed";
            job.RetainedSummary = result.Summary;
            job.ResultArtifact = result.Artifact;
            job.ResultAvailability = result.Availability;
            if (result.Artifact == null && result.Availability == null)
            {
                try
                {
                    job.ResultArtifact = ResultStore.Save(job.JobId, job.Mode, result, job.FinishedUnixMs ?? job.LastUpdateUnixMs);
                    job.ResultAvailability = "available";
                    job.Result = new TestRunResult(result.Summary, ResultStore.Results(job.JobId, job.ResultArtifact))
                    {
                        Artifact = job.ResultArtifact,
                        Availability = "available",
                    };
                }
                catch (Exception error)
                {
                    job.ResultArtifact = previousArtifact;
                    job.ResultAvailability =
                        error is PathTooLongException ? "path_too_long"
                        : error is InvalidDataException && error.Message == "path_limit_exceeded" ? "path_limit_exceeded"
                        : error.Message == "quota_exceeded" ? "quota_exceeded"
                        : "write_failed";
                }
            }
            if (job.ResultArtifact != null)
            {
                job.ResultArtifact["status"] = job.Status.ToString().ToLowerInvariant();
                job.ResultArtifact["started_unix_ms"] = job.StartedUnixMs;
                job.ResultArtifact["finished_unix_ms"] = job.FinishedUnixMs;
            }
        }

        private static TestRunResult RestoreResult(TestJob job)
        {
            if (job.ResultArtifact != null)
                ResultStore.Manifest(job.JobId, job.ResultArtifact);
            if (job.Result != null)
                return job.Result;
            if (job.RetainedSummary == null)
                return null;
            if (job.ResultArtifact == null)
                return new TestRunResult(job.RetainedSummary, Array.Empty<TestRunTestResult>());
            return new TestRunResult(job.RetainedSummary, ResultStore.Results(job.JobId, job.ResultArtifact));
        }

        internal static bool CanCaptureOnce(string jobId, int count) =>
            count > 0
            && count <= 10000
            && Jobs.TryGetValue(jobId, out var job)
            && job.CompletedTests == count
            && job.TotalTests.GetValueOrDefault(count) == count
            && job.Result == null
            && job.ResultArtifact == null
            && job.RetainedSummary == null
            && job.ResultAvailability == null
            && job.Control?.Requested != true
            && job.OmittedFailurePreviews == 0;

        internal static TestRunResult SnapshotResultsForCapture(string jobId, bool includeLive = true)
        {
            if (includeLive)
                TestRunnerService.CheckpointObservedResults(jobId);
            if (jobId == null || !Jobs.TryGetValue(jobId, out var job))
                return null;
            try
            {
                var previous = RestoreResult(job);
                return previous == null ? null : new TestRunResult(previous.Summary, previous.Results.ToArray());
            }
            catch (Exception)
            {
                job.ResultAvailability = "partial_checkpoint_unavailable";
                return null;
            }
        }

        internal static int ReloadGenerationForCapture(string jobId) => jobId != null && Jobs.TryGetValue(jobId, out var job) ? job.ReloadGeneration : 0;

        internal static string ModeForCapture(string jobId)
        {
            // RunFinished must not call GetJob: polling can expire initialization.
            lock (LockObj)
                return jobId != null && Jobs.TryGetValue(jobId, out var job) ? job.Mode : null;
        }

        internal static bool HasResultPages(TestJob job) =>
            job.Status != TestJobStatus.Running
            && job.ResultArtifact != null
            && (
                job.CompletionKind == "completed"
                || IsCancelledSummary(job.RetainedSummary ?? job.Result?.Summary)
                || job.RetainedSummary?.ResultState == "Partial"
            );

        // Older session records do not have the explicit witness. Their observed progress
        // still establishes initialization; admission or an idle Editor alone never does.
        private static bool HasExecutionStarted(TestJob job) =>
            job.ExecutionStarted
            || job.TotalTests.HasValue
            || job.CompletedTests > 0
            || job.CurrentTestStartedUnixMs.HasValue
            || job.LastFinishedUnixMs.HasValue;

        internal static object Page(TestJob job, int size, string cursor, bool failedOnly)
        {
            if (!HasResultPages(job))
                throw new InvalidOperationException("Test result details are unavailable.");
            return ResultStore.ReadPage(job.JobId, job.ResultArtifact, size, cursor, failedOnly);
        }

        // Pure observation core: tests can model a Linux/Vulkan environment without
        // switching the active editor's graphics API or launching another editor.
        internal static object BuildDiagnostics(
            TestJob job,
            long nowUnixMs,
            string unityVersion,
            string platform,
            string graphicsApi,
            bool focused,
            bool compiling,
            bool importing
        )
        {
            bool initFailed =
                job.Status == TestJobStatus.Failed
                && job.Result == null
                && (job.Error?.StartsWith("Test job failed to initialize", StringComparison.Ordinal) ?? false);
            // The timeout finalizer updates LastUpdateUnixMs when it records failure;
            // that bookkeeping is not evidence that initialization made progress.
            long lastProgress = !initFailed && job.LastUpdateUnixMs > 0 ? job.LastUpdateUnixMs : job.StartedUnixMs;
            long progressAge = Math.Max(0, nowUnixMs - lastProgress);
            bool suspected = job.Status == TestJobStatus.Running && progressAge > StuckThresholdMs;
            var causes = new List<string>();
            var actions = new List<string>();
            if (suspected)
            {
                causes.Add(string.IsNullOrEmpty(job.CurrentTestFullName) ? "test_initialization_or_reload_pending" : "long_running_test_or_editor_stall");
                actions.Add(
                    "Inspect Test Runner and Editor.log. No progress alone cannot distinguish a long test, a native dialog, or a blocked editor thread; the job remains running."
                );
            }
            if (initFailed)
            {
                causes.Add("test_runner_initialization_timeout");
                actions.Add(
                    "Inspect Editor.log and Test Runner startup. For PlayMode/domain reload delays, retry with a larger init_timeout (maximum 3600000 ms)."
                );
            }
            if (suspected || initFailed)
            {
                if (compiling)
                    causes.Add("editor_compiling");
                if (importing)
                    causes.Add("editor_importing_assets");
                if (!focused)
                    causes.Add("background_editor_throttling_possible");
                if (
                    string.Equals(platform, "LinuxEditor", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(graphicsApi, "Vulkan", StringComparison.OrdinalIgnoreCase)
                )
                {
                    causes.Add("linux_vulkan_backend_candidate");
                    actions.Add(
                        "Linux/Vulkan is an environment candidate, not a confirmed cause. In a separate reproduction session, compare another supported graphics backend using the same Unity version and test; preserve logs. Do not switch or terminate this editor automatically."
                    );
                }
            }
            return new
            {
                unity_version = unityVersion,
                platform,
                graphics_api = graphicsApi,
                last_progress_age_ms = progressAge,
                initialization_timeout_ms = job.InitTimeoutMs > 0 ? job.InitTimeoutMs : DefaultInitializationTimeoutMs,
                initialization_failed = initFailed,
                stall_suspected = suspected,
                possible_causes = causes.ToArray(),
                recommended_actions = actions.ToArray(),
            };
        }

        // Sample these values once per reply. A background window may also be
        // compiling or importing. Changing focus cannot finish either operation.
        internal static string RunningBlockedReason(bool stuck, bool focused, bool background, bool compiling, bool importing)
        {
            if (compiling)
                return "compiling";
            if (importing)
                return "asset_import";
            if (!stuck)
                return null;
            if (!focused && !background)
                return "editor_unfocused";
            return "test_duration_threshold_exceeded";
        }

        private static bool IsStuck(TestJob job)
        {
            if (job == null || job.Status != TestJobStatus.Running)
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(job.CurrentTestFullName) || !job.CurrentTestStartedUnixMs.HasValue)
            {
                return false;
            }

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            return (now - job.CurrentTestStartedUnixMs.Value) > StuckThresholdMs;
        }

        private static object[] BuildFailuresPayload(List<TestJobFailure> failures)
        {
            if (failures == null || failures.Count == 0)
            {
                return Array.Empty<object>();
            }

            var list = new object[failures.Count];
            for (int i = 0; i < failures.Count; i++)
            {
                var f = failures[i];
                list[i] = new { full_name = f?.FullName, message = f?.Message };
            }
            return list;
        }

        private static void FinalizeFromTask(string jobId, Task<TestRunResult> task)
        {
            ResumingJobs.Remove(jobId);
            lock (LockObj)
            {
                if (!Jobs.TryGetValue(jobId, out var existing))
                {
                    if (_currentJobId == jobId)
                        _currentJobId = null;
                    return;
                }

                // The control owns cancellation classification, even when the source check
                // returns after release but before the next Editor update settles it.
                if (existing.Control?.Requested == true && (bool?)existing.Control.State["settled"] != true)
                    return;
                // If RunFinished already finalized the job, do nothing.
                if (existing.Status != TestJobStatus.Running)
                {
                    if (_currentJobId == jobId)
                        _currentJobId = null;
                    return;
                }

                existing.LastUpdateUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                existing.FinishedUnixMs = existing.LastUpdateUnixMs;

                if (task.IsFaulted)
                {
                    existing.Status = TestJobStatus.Failed;
                    existing.Error = task.Exception?.GetBaseException()?.Message ?? "Unknown test job failure";
                    existing.Result = null;
                }
                else if (task.IsCanceled)
                {
                    existing.Status = TestJobStatus.Failed;
                    existing.Error = "Test job canceled";
                    existing.Result = null;
                }
                else
                {
                    var result = task.Result;
                    existing.Status = ClassifyObserved(existing, result?.Summary);
                    existing.Error = null;
                    existing.Result = result;
                    RetainResult(existing, result);
                }

                if (_currentJobId == jobId)
                {
                    _currentJobId = null;
                }
            }
            PersistToSessionState(force: true);
        }

        // A suite setup or teardown failure does not increment the failed leaf count.
        private static TestJobStatus ClassifyObserved(TestJob job, TestRunSummary summary)
        {
            var status = ClassifySummary(summary);
            return status == TestJobStatus.Succeeded && (job.FailuresSoFar?.Count > 0 || job.OmittedFailurePreviews > 0) ? TestJobStatus.Inconclusive : status;
        }

        internal static TestJobStatus ClassifySummary(TestRunSummary summary) =>
            IsCancelledSummary(summary) ? TestJobStatus.Cancelled
            : summary?.Failed > 0 || TestRunTestResult.HasStatus(summary?.ResultState, "Failed") ? TestJobStatus.Failed
            : summary?.Inconclusive > 0 || TestRunTestResult.HasStatus(summary?.ResultState, "Inconclusive") ? TestJobStatus.Inconclusive
            : TestJobStatus.Succeeded;

        private static bool IsCancelledSummary(TestRunSummary summary)
        {
            string state = summary?.ResultState;
            // UTF forwards NUnit's ResultState.ToString(), including an optional failure site.
            return string.Equals(state, "Canceled", StringComparison.OrdinalIgnoreCase)
                || string.Equals(state, "Cancelled", StringComparison.OrdinalIgnoreCase)
                || string.Equals(state, "Failed:Cancelled", StringComparison.OrdinalIgnoreCase)
                || state != null && state.StartsWith("Failed:Cancelled(", StringComparison.OrdinalIgnoreCase) && state.EndsWith(")", StringComparison.Ordinal);
        }
    }
}

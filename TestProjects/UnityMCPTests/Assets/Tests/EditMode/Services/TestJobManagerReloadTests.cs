using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using MCPForUnity.Editor.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;
using UnityEngine.TestTools;
using NUnitInternal = NUnit.Framework.Internal;
using RunState = UnityEditor.TestTools.TestRunner.Api.RunState;
using TestMode = UnityEditor.TestTools.TestRunner.Api.TestMode;
using TestStatus = UnityEditor.TestTools.TestRunner.Api.TestStatus;

namespace MCPForUnityTests.Editor.Services
{
    /// <summary>
    /// Exercises reload recovery without starting a nested Unity test run. The synthetic
    /// callbacks have the same result tree contract as TestRunnerApi.RunFinished.
    /// </summary>
    public class TestJobManagerReloadTests
    {
        [TestCase(false, false, false, true, false, "compiling")]
        [TestCase(true, false, false, true, true, "compiling")]
        [TestCase(true, false, false, false, true, "asset_import")]
        [TestCase(true, true, true, false, true, "asset_import")]
        [TestCase(true, false, true, false, false, "test_duration_threshold_exceeded")]
        [TestCase(true, true, false, false, false, "test_duration_threshold_exceeded")]
        [TestCase(true, false, false, false, false, "editor_unfocused")]
        [TestCase(false, false, false, false, false, null)]
        public void RunningStatusPrioritizesEditorWork(bool stuck, bool focused, bool background, bool compiling, bool importing, string expected)
        {
            Assert.AreEqual(expected, TestJobManager.RunningBlockedReason(stuck, focused, background, compiling, importing));
        }

        private const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
        private const string JobsKey = "MCPForUnity.TestJobsV1";
        private const string CurrentKey = "MCPForUnity.CurrentTestJobIdV1";
        private const string GuardPrefix = "MCPForUnity.PlayModeOptions.";
        private const string MarkerPath = "Library/MCPPlayModeOptionsBackup.txt";
        private Dictionary<string, TestJob> _jobs;
        private Dictionary<string, TestJob> _originalJobs;
        private string _originalCurrent;
        private string _originalSessionJobs;
        private string _originalSessionCurrent;
        private object _originalService;
        private object _originalLastPersist;
        private Dictionary<FieldInfo, object> _originalStatus;
        private bool _originalOptionsEnabled;
        private EnterPlayModeOptions _originalOptions;
        private bool _guardPending;
        private bool _guardEnabled;
        private int _guardOptions;
        private byte[] _marker;
        private object _originalResultStore;
        private string _resultRoot;

        private static FieldInfo ManagerField(string name) => typeof(TestJobManager).GetField(name, PrivateStatic);

        private static FieldInfo ServiceField => typeof(MCPServiceLocator).GetField("_testRunnerService", PrivateStatic);

        private static void InvokeManager(string name, params object[] args) => typeof(TestJobManager).GetMethod(name, PrivateStatic).Invoke(null, args);

        private bool _oldControlDisabled;
        private object _originalActiveOwner;
        private string _originalRetired;
        private const string RetiredKey = "MCPForUnity.TestRunner.RetiredRunJobId";

        [SetUp]
        public void SetUp()
        {
            _originalActiveOwner = typeof(TestRunnerService).GetField("_activeRunOwner", PrivateStatic).GetValue(null);
            _originalRetired = SessionState.GetString(RetiredKey, "");
            typeof(TestRunnerService).GetField("_activeRunOwner", PrivateStatic).SetValue(null, null);
            SessionState.SetString(RetiredKey, "");
            _oldControlDisabled = NativeTestRunControl.DisableForTests;
            NativeTestRunControl.DisableForTests = true;
            _jobs = (Dictionary<string, TestJob>)ManagerField("Jobs").GetValue(null);
            _originalJobs = new Dictionary<string, TestJob>(_jobs);
            _originalCurrent = TestJobManager.CurrentJobId;
            _originalSessionJobs = SessionState.GetString(JobsKey, string.Empty);
            _originalSessionCurrent = SessionState.GetString(CurrentKey, string.Empty);
            _originalLastPersist = ManagerField("_lastPersistUnixMs").GetValue(null);
            _originalService = ServiceField.GetValue(null);
            _originalStatus = typeof(TestRunStatus).GetFields(PrivateStatic).Where(f => !f.IsInitOnly).ToDictionary(f => f, f => f.GetValue(null));
            _originalOptionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            _originalOptions = EditorSettings.enterPlayModeOptions;
            _guardPending = SessionState.GetBool(GuardPrefix + "PendingRestore", false);
            _guardEnabled = SessionState.GetBool(GuardPrefix + "OriginalEnabled", false);
            _guardOptions = SessionState.GetInt(GuardPrefix + "OriginalOptions", 0);
            _marker = File.Exists(MarkerPath) ? File.ReadAllBytes(MarkerPath) : null;
            _originalResultStore = ManagerField("ResultStoreOverride").GetValue(null);
            _resultRoot = Path.Combine(Path.GetTempPath(), "mcp-reload-results-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_resultRoot);
            ManagerField("ResultStoreOverride").SetValue(null, TestJobResultStoreTests.NewStore(_resultRoot));
            _jobs.Clear();
            ManagerField("_currentJobId").SetValue(null, null);
            ServiceField.SetValue(null, null);
            TestRunStatus.MarkFinished();
            PlayModeOptionsGuard.Clear();
        }

        [Test]
        [Parallelizable(ParallelScope.None)]
        public void QueuedAdmissionAndJobHistorySurviveProjectJsonSettings()
        {
            // An uncontended run can reach Execute synchronously. Hold the new service's
            // admission lock until teardown cancels the waiter, without starting a nested run.
            var service = new TestRunnerService();
            ServiceField.SetValue(null, service);
            var gate = (SemaphoreSlim)typeof(TestRunnerService).GetField("_operationLock", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(service);
            Assert.IsTrue(gate.Wait(0));
            string id = null;
            var previous = JsonConvert.DefaultSettings;
            try
            {
                JsonConvert.DefaultSettings = () =>
                    new JsonSerializerSettings
                    {
                        DefaultValueHandling = DefaultValueHandling.Ignore,
                        NullValueHandling = NullValueHandling.Ignore,
                        TypeNameHandling = TypeNameHandling.All,
                        PreserveReferencesHandling = PreserveReferencesHandling.Objects,
                    };
                id = TestJobManager.StartJob(TestMode.EditMode, new TestFilterOptions { TestNames = new[] { "Fixture.Test" } });
                Assert.IsFalse(TestRunnerService.HasOwnedNativeRun);
                _jobs.Clear();
                ManagerField("_currentJobId").SetValue(null, null);
                InvokeManager("TryRestoreFromSessionState");
                Assert.AreEqual(id, TestJobManager.CurrentJobId);
                Assert.AreEqual(0, _jobs[id].CompletedTests);
                JObject admission = _jobs[id].RunAdmission;
                Assert.AreEqual("queued", (string)admission["phase"]);
                Assert.AreEqual("Fixture.Test", (string)admission["filters"]["TestNames"][0]);
                Assert.AreEqual(JTokenType.Null, admission["filters"]["GroupNames"].Type);
            }
            finally
            {
                JsonConvert.DefaultSettings = previous;
                if (id != null)
                    ((HashSet<string>)ManagerField("ResumingJobs").GetValue(null)).Remove(id);
            }
        }

        [TearDown]
        public void TearDown()
        {
            NativeTestRunControl.DisableForTests = _oldControlDisabled;
            ManagerField("ResultStoreOverride").SetValue(null, _originalResultStore);
            if (Directory.Exists(_resultRoot))
                Directory.Delete(_resultRoot, true);
            // Do not reset the whole service locator: the outer Editor test run may own it.
            (ServiceField.GetValue(null) as IDisposable)?.Dispose();
            ServiceField.SetValue(null, _originalService);
            typeof(TestRunnerService).GetField("_activeRunOwner", PrivateStatic).SetValue(null, _originalActiveOwner);
            SessionState.SetString(RetiredKey, _originalRetired);
            _jobs.Clear();
            foreach (var entry in _originalJobs)
                _jobs.Add(entry.Key, entry.Value);
            ManagerField("_currentJobId").SetValue(null, _originalCurrent);
            ManagerField("_lastPersistUnixMs").SetValue(null, _originalLastPersist);
            SessionState.SetString(JobsKey, _originalSessionJobs);
            SessionState.SetString(CurrentKey, _originalSessionCurrent);
            foreach (var entry in _originalStatus)
                entry.Key.SetValue(null, entry.Value);
            EditorSettings.enterPlayModeOptions = _originalOptions;
            EditorSettings.enterPlayModeOptionsEnabled = _originalOptionsEnabled;
            SessionState.SetBool(GuardPrefix + "PendingRestore", _guardPending);
            SessionState.SetBool(GuardPrefix + "OriginalEnabled", _guardEnabled);
            SessionState.SetInt(GuardPrefix + "OriginalOptions", _guardOptions);
            if (_marker == null)
            {
                if (File.Exists(MarkerPath))
                    File.Delete(MarkerPath);
            }
            else
                File.WriteAllBytes(MarkerPath, _marker);
        }

        private TestJob AddJob(string id = "1234567890abcdef1234567890abcdef")
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var job = new TestJob
            {
                JobId = id,
                Mode = "EditMode",
                Status = TestJobStatus.Running,
                StartedUnixMs = now,
                LastUpdateUnixMs = now,
                FailuresSoFar = new List<TestJobFailure>(),
            };
            _jobs[id] = job;
            ManagerField("_currentJobId").SetValue(null, id);
            return job;
        }

        private TestRunnerService RestoreCallbacks()
        {
            InvokeManager("RestoreRunningJobCallbacks");
            return ServiceField.GetValue(null) as TestRunnerService;
        }

        [TestCase(false)]
        [TestCase(true)]
        public void BusyManifestDoesNotPoisonLaterPagesOrExport(bool locked)
        {
            var job = AddJob(Guid.NewGuid().ToString("N"));
            job.TotalTests = 1;
            var runner = RestoreCallbacks();
            var leaf = new ResultStub("Pass", "Passed", new string('a', 12000));
            runner.TestFinished(leaf);
            runner.RunFinished(ResultStub.Suite(leaf));
            var req = new JObject { ["job_id"] = job.JobId };
            var manifest = Directory.GetFiles(_resultRoot, "manifest.json", SearchOption.AllDirectories).Single();
            if (locked)
                using (File.Open(manifest, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    MCPForUnity.Editor.Tools.GetTestJob.HandleCommand(req);
                }
            req["page_size"] = 2;
            req["includeDetails"] = true;
            var page = JObject.FromObject(MCPForUnity.Editor.Tools.GetTestJob.HandleCommand(req));
            var export = JObject.FromObject(MCPForUnity.Editor.Tools.ExportTestJob.HandleCommand(new JObject { ["job_id"] = job.JobId, ["format"] = "json" }));
            Assert.IsTrue((bool)page["success"], page.ToString());
            Assert.AreEqual("available", job.ResultAvailability);
            var history = JObject.Parse(SessionState.GetString(JobsKey, ""));
            history["jobs"][0]["result_availability"] = "corrupt";
            SessionState.SetString(JobsKey, history.ToString());
            _jobs.Clear();
            InvokeManager("TryRestoreFromSessionState");
            var reopened = JObject.FromObject(MCPForUnity.Editor.Tools.GetTestJob.HandleCommand(req));
            Assert.AreEqual("available", (string)reopened["data"]["result_availability"], reopened.ToString());
            var restored = JObject.FromObject(
                MCPForUnity.Editor.Tools.ExportTestJob.HandleCommand(new JObject { ["job_id"] = job.JobId, ["format"] = "json" })
            );
            Assert.IsTrue((bool)restored["success"], restored.ToString());
            Assert.IsTrue((bool)export["success"], export.ToString());
        }

        [TestCase(1)]
        [TestCase(128)]
        public void CompletedHistoryUsesStoredRowsAcrossReload(int amount)
        {
            var job = AddJob(Guid.NewGuid().ToString("N"));
            job.TotalTests = amount;
            var runner = RestoreCallbacks();
            var results = Enumerable.Range(0, amount).Select(i => new ResultStub("Fixture.Pass" + i, "Passed", new string('a', 12000))).ToArray();
            foreach (var r in results)
                runner.TestFinished(r);
            runner.RunFinished(ResultStub.Suite(results));
            Assert.AreEqual("StoredResults", job.Result.Results.GetType().Name);
            Assert.AreEqual(amount, job.Result.Results.Count);
            Assert.AreEqual(12000, job.Result.Results[0].Message.Length);
            _jobs.Clear();
            ManagerField("ResultStoreOverride").SetValue(null, TestJobResultStoreTests.NewStore(_resultRoot));
            InvokeManager("TryRestoreFromSessionState");
            var after = _jobs[job.JobId];
            var page = JObject.FromObject(
                MCPForUnity.Editor.Tools.GetTestJob.HandleCommand(
                    new JObject
                    {
                        ["job_id"] = job.JobId,
                        ["page_size"] = 2,
                        ["includeDetails"] = true,
                    }
                )
            );
            Assert.IsTrue((bool)page["success"], page.ToString());
            Assert.AreEqual("available", after.ResultAvailability);
        }

        private sealed class CountedRows : IReadOnlyList<TestRunTestResult>
        {
            private readonly IReadOnlyList<TestRunTestResult> source;

            public CountedRows(IReadOnlyList<TestRunTestResult> source) => this.source = source;

            public int Passes { get; private set; }
            public int Count => source.Count;
            public TestRunTestResult this[int index] => source[index];

            public IEnumerator<TestRunTestResult> GetEnumerator()
            {
                Passes++;
                return source.GetEnumerator();
            }

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        [TestCase(false)]
        [TestCase(true)]
        public void MergeReadsStoredInputsOnceAndKeepsSummaryOnlyFailures(bool summaryOnlyFailure)
        {
            const int count = 256;
            var job = AddJob();
            job.ReloadGeneration = 1;
            var store = TestJobManager.ResultStore;
            var passed = new TestRunSummary(count, count, 0, 0, 1, "Passed");
            CountedRows Save(int generation)
            {
                string body = new string('a', 4096);
                var rows = Enumerable
                    .Range(0, count)
                    .Select(i =>
                    {
                        string name = "Fixture." + generation + "." + i;
                        return new TestRunTestResult(name, name, "Passed", 0.1, body, null, null, i.ToString(), name, generation);
                    })
                    .ToArray();
                var descriptor = store.Save(job.JobId, job.Mode, new TestRunResult(passed, rows), job.LastUpdateUnixMs);
                return new CountedRows(store.Results(job.JobId, descriptor));
            }

            var prior = Save(0);
            var current = Save(1);
            var summary = summaryOnlyFailure ? new TestRunSummary(2 * count + 1, 2 * count, 1, 0, 2, "Failed") : passed;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var merged = TestJobManager.FinalizeCurrentJobFromRunFinished(new TestRunResult(summary, current), new TestRunResult(passed, prior));
            watch.Stop();
            Debug.Log($"Stored merge: summaryOnly={summaryOnlyFailure} ms={watch.Elapsed.TotalMilliseconds:F1} passes={prior.Passes}+{current.Passes}");
            Assert.AreEqual(2 * count, merged.Passed);
            Assert.AreEqual(summaryOnlyFailure ? 1 : 0, merged.Failed);
            Assert.AreEqual(2 * count, merged.Results.Count);
            var reloaded = ((TestJobResultStore)TestJobResultStoreTests.NewStore(_resultRoot)).Results(job.JobId, job.ResultArtifact).ToArray();
            Assert.AreEqual(2 * count, reloaded.Length);
            Assert.AreEqual("Fixture.0.0", reloaded.First().FullName);
            Assert.AreEqual("Fixture.1.255", reloaded.Last().FullName);
            Assert.AreEqual(1, prior.Passes);
            Assert.AreEqual(1, current.Passes);
        }

        [Test]
        public void IntermediateGenerationsDoNotDisplaceTenPublishedJobs()
        {
            var first = "";
            string second = null;
            for (int i = 1; i <= 10; i++)
            {
                var job = AddJob(Guid.NewGuid().ToString("N"));
                if (i == 1)
                    first = job.JobId;
                if (i == 2)
                    second = job.JobId;
                job.TotalTests = 1;
                var service = RestoreCallbacks();
                var leaf = new ResultStub("Fixture.Pass" + i, "Passed", new string('t', 12000));
                service.TestFinished(leaf);
                service.RunFinished(ResultStub.Suite(leaf));
                Assert.AreEqual("StoredResults", job.Result.Results.GetType().Name);
                Assert.AreEqual(12000, job.Result.Results[0].Message.Length);
                var resp = JObject.FromObject(
                    MCPForUnity.Editor.Tools.GetTestJob.HandleCommand(
                        new JObject
                        {
                            ["job_id"] = first,
                            ["page_size"] = 2,
                            ["includeDetails"] = true,
                        }
                    )
                );
                var ex = JObject.FromObject(MCPForUnity.Editor.Tools.ExportTestJob.HandleCommand(new JObject { ["job_id"] = first, ["format"] = "json" }));
                Assert.IsTrue((bool)resp["success"] && (bool)ex["success"], "At job " + i);
                System.Threading.Thread.Sleep(12);
            }
            _jobs.Clear();
            ManagerField("ResultStoreOverride").SetValue(null, TestJobResultStoreTests.NewStore(_resultRoot));
            InvokeManager("TryRestoreFromSessionState");
            var reload = JObject.FromObject(
                MCPForUnity.Editor.Tools.GetTestJob.HandleCommand(
                    new JObject
                    {
                        ["job_id"] = first,
                        ["page_size"] = 2,
                        ["includeDetails"] = true,
                    }
                )
            );
            Assert.IsTrue((bool)reload["success"], reload.ToString());
            var eleventh = AddJob(Guid.NewGuid().ToString("N"));
            eleventh.TotalTests = 1;
            var callbacks = RestoreCallbacks();
            var last = new ResultStub("Fixture.Eleventh", "Passed");
            callbacks.TestFinished(last);
            callbacks.RunFinished(ResultStub.Suite(last));
            foreach (var id in new[] { first, second, eleventh.JobId })
            {
                var page = JObject.FromObject(
                    MCPForUnity.Editor.Tools.GetTestJob.HandleCommand(
                        new JObject
                        {
                            ["job_id"] = id,
                            ["includeDetails"] = true,
                            ["page_size"] = 2,
                        }
                    )
                );
                var export = JObject.FromObject(MCPForUnity.Editor.Tools.ExportTestJob.HandleCommand(new JObject { ["job_id"] = id, ["format"] = "json" }));
                Assert.AreEqual(id != first, (bool)page["success"], page.ToString());
                Assert.AreEqual(id != first, (bool)export["success"], export.ToString());
            }
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void UnknownProgressTotalDoesNotExpireInitializedExecution(bool reload, bool leafStarted)
        {
            var job = AddJob();
            job.InitTimeoutMs = 1000;
            var service = RestoreCallbacks();
            ITestAdaptor tree = new TestStub("Leaf", false, "leaf", "leaf");
            for (int index = 0; index < 512; index++)
                tree = new TestStub("Nested", true, "nested", "nested") { Children = new[] { tree } };
            service.RunStarted(tree);
            Assert.IsNull(job.TotalTests, "The depth budget must leave an unknown progress total.");
            var completed = new ResultStub("Fixture.LongRunning", "Passed");
            if (leafStarted)
                service.TestStarted(completed.Test);
            job.StartedUnixMs -= 5000;
            if (reload)
            {
                service = ReloadOwner(service);
                job = _jobs[job.JobId];
            }
            Assert.IsFalse(EditorStateCache.GetActualIsCompiling());
            Assert.IsFalse(EditorApplication.isUpdating);
            var polled = TestJobManager.GetJob(job.JobId);
            Assert.AreEqual(TestJobStatus.Running, polled.Status, "Initialization evidence is independent of a known test count.");
            Assert.AreEqual(job.JobId, TestJobManager.CurrentJobId);
            Assert.IsTrue(TestRunnerService.HasOwnedNativeRun);
            Assert.IsNull(job.TotalTests);
            service.TestFinished(completed);
            service.RunFinished(ResultStub.Suite(completed));
            Assert.AreEqual(TestJobStatus.Succeeded, job.Status);
            Assert.AreEqual(1, job.Result.Results.Count);
            Assert.AreEqual("Fixture.LongRunning", job.Result.Results[0].FullName);
        }

        [TestCase("missing")]
        [TestCase("expired")]
        [TestCase("corrupt")]
        public void UnavailablePriorCheckpointCannotDiscardAuthoritativeCancelledCallback(string unavailable)
        {
            var job = AddJob();
            job.TotalTests = 2;
            var service = RestoreCallbacks();
            service.TestFinished(new ResultStub("Fixture.Prior", "Passed"));
            service = ReloadOwner(service);
            job = _jobs[job.JobId];
            string oldGeneration = (string)job.ResultArtifact["generation"];
            string manifest = Path.Combine(_resultRoot, "Library", "MCPForUnity", "TestJobResults", oldGeneration, "manifest.json");
            if (unavailable == "missing")
                File.Delete(manifest);
            else if (unavailable == "corrupt")
                File.WriteAllText(manifest, "{broken}");
            else
            {
                var value = JObject.Parse(File.ReadAllText(manifest));
                long expired = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 86400001;
                value["completed_unix_ms"] = expired;
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(value.ToString(Newtonsoft.Json.Formatting.None));
                File.WriteAllBytes(manifest, bytes);
                job.ResultArtifact["completed_unix_ms"] = expired;
                job.ResultArtifact["sha256"] = TestJobResultStore.Hash(bytes);
            }
            if (unavailable == "corrupt")
                Assert.Throws<InvalidDataException>(() => TestJobManager.ResultStore.Manifest(job.JobId, job.ResultArtifact));
            else
                Assert.Throws<FileNotFoundException>(() => TestJobManager.ResultStore.Manifest(job.JobId, job.ResultArtifact));
            string cancelledState = NUnit.Framework.Interfaces.ResultState.Cancelled.ToString();
            var terminal = new ResultStub("Suite", cancelledState, null, new ResultStub("Fixture.Terminal", "Passed")) { IsSuite = true };
            service.RunFinished(terminal);
            Assert.AreEqual(TestJobStatus.Cancelled, job.Status);
            Assert.AreEqual(cancelledState, job.RetainedSummary.ResultState);
            Assert.AreEqual("cancelled", job.CompletionKind);
            Assert.AreEqual("partial_checkpoint_unavailable", job.ResultAvailability);
            Assert.IsNotNull(job.ResultArtifact, "Incoming captured leaves remain usable despite unavailable prior details.");
            Assert.AreNotEqual(oldGeneration, (string)job.ResultArtifact["generation"]);
            _jobs.Clear();
            InvokeManager("TryRestoreFromSessionState");
            var response = JObject.FromObject(
                MCPForUnity.Editor.Tools.GetTestJob.HandleCommand(
                    new JObject
                    {
                        ["job_id"] = job.JobId,
                        ["includeDetails"] = true,
                        ["page_size"] = 1,
                    }
                )
            );
            Assert.IsTrue((bool)response["success"], response.ToString());
            Assert.AreEqual("cancelled", (string)response["data"]["status"]);
            Assert.AreEqual("partial_checkpoint_unavailable", (string)response["data"]["result_availability"]);
            Assert.AreEqual("Fixture.Terminal", (string)response["data"]["result_page"]["items"][0]["fullName"]);
        }

        [TestCase("depth")]
        [TestCase("visits")]
        [TestCase("elapsed")]
        [TestCase("adaptor_error")]
        public void RunStartedProgressBudgetExhaustionKeepsRunObservable(string budget)
        {
            var job = AddJob();
            job.AwaitingReloadResume = true;
            var service = RestoreCallbacks();
            int visits = 0;
            double clock = 0;
            var clockField = typeof(TestRunnerService).GetField("ProgressClockForTests", PrivateStatic);
            object oldClock = clockField?.GetValue(null);
            clockField?.SetValue(null, (Func<double>)(() => clock));
            var leaf = new TestStub("Leaf", false, "leaf", "leaf") { Visit = () => visits++ };
            var root = new TestStub("Root", true, "root", "root");
            bool disposed = false;
            IEnumerable<ITestAdaptor> ManyChildren()
            {
                try
                {
                    for (int i = 0; i < 30000; i++)
                        yield return leaf;
                }
                finally
                {
                    disposed = true;
                }
            }
            root.Children = new[] { leaf };
            if (budget == "depth")
            {
                // A finite 512-level baseline is safe even before the recursive counter is fixed.
                ITestAdaptor node = leaf;
                for (int i = 0; i < 512; i++)
                    node = new TestStub("Nested", true, "nested", "nested") { Children = new[] { node }, Visit = () => visits++ };
                root.Children = new[] { node };
            }
            else if (budget == "visits")
                root.Children = ManyChildren();
            else if (budget == "elapsed")
                root.Visit = () => clock = 1;
            else
                leaf.Visit = () => throw new InvalidOperationException("Adaptor no longer available.");
            try
            {
                service.RunStarted(root);
                Assert.IsNull(job.TotalTests, "A partial count must never be published as a known total.");
                Assert.IsFalse(job.AwaitingReloadResume);
                Assert.AreEqual(TestJobStatus.Running, job.Status);
                Assert.LessOrEqual(visits, 10000, "The callback must stop traversing before an entire large/deep tree is consumed.");
                if (budget == "visits")
                    Assert.IsTrue(disposed, "Budget exhaustion must dispose retained enumerators.");
                var completed = new ResultStub("Fixture.Completed", "Passed");
                service.TestStarted(completed.Test);
                service.TestFinished(completed);
                service.RunFinished(ResultStub.Suite(completed));
                Assert.AreEqual(TestJobStatus.Succeeded, job.Status);
                Assert.AreEqual(1, job.RetainedSummary.Passed);
                Assert.AreEqual(1, job.Result.Results.Count, "Progress counting must not truncate the independent terminal result capture.");
            }
            finally
            {
                clockField?.SetValue(null, oldClock);
            }
        }

        [Test]
        public void RunStartedCountsOnlyLeavesWithinBudgetAndKeepsResultCapture()
        {
            var job = AddJob();
            var service = RestoreCallbacks();
            var first = new ResultStub("Fixture.First", "Passed");
            var second = new ResultStub("Fixture.Second", "Passed");
            var root = new TestStub("Root", true, "root", "root")
            {
                Children = new[] { new TestStub("EmptySuite", true, "empty", "empty"), first.Test, second.Test },
            };
            service.RunStarted(root);
            Assert.AreEqual(2, job.TotalTests);
            service.TestFinished(first);
            service.TestFinished(second);
            service.RunFinished(ResultStub.Suite(first, second));
            Assert.AreEqual(TestJobStatus.Succeeded, job.Status);
            Assert.AreEqual(2, job.RetainedSummary.Passed);
            Assert.AreEqual(2, job.Result.Results.Count);
        }

        [Test]
        public void RestoreRunningJob_RecreatesLazyServiceOnce_WithoutRestartingRun()
        {
            var job = AddJob();
            job.CompletedTests = 3;
            job.TotalTests = 8;
            InvokeManager("PersistToSessionState", true);
            _jobs.Clear();
            ManagerField("_currentJobId").SetValue(null, null);
            InvokeManager("TryRestoreFromSessionState");

            var service = RestoreCallbacks();
            Assert.NotNull(service);
            Assert.AreSame(service, RestoreCallbacks(), "Repeated recovery must not register a second service.");
            Assert.IsTrue(TestRunStatus.IsRunning);
            Assert.AreEqual(TestMode.EditMode, TestRunStatus.Mode);
            Assert.AreEqual(3, _jobs[job.JobId].CompletedTests, "Recovery must not reset progress or execute tests again.");
            Assert.AreEqual(8, _jobs[job.JobId].TotalTests);
        }

        [Test]
        public void RestoreCallbacks_WithoutRunningJob_DoesNotCreateService()
        {
            Assert.IsNull(RestoreCallbacks());
            Assert.IsFalse(TestRunStatus.IsRunning);
        }

        [TestCase("legacy")]
        [TestCase("executing")]
        [TestCase("invalid")]
        [TestCase("array")]
        public void ControlLessOldRunRetainsOwnershipAcrossReloadUntilItsTerminalCallback(string admission)
        {
            var job = AddJob();
            job.StartedUnixMs = job.LastUpdateUnixMs = DateTimeOffset.UtcNow.AddMinutes(-6).ToUnixTimeMilliseconds();
            job.TotalTests = 2;
            job.CompletedTests = 1;
            if (admission != "legacy")
                job.RunAdmission = new JObject { ["phase"] = "executing", ["filters"] = JValue.CreateNull() };
            InvokeManager("PersistToSessionState", true);
            if (admission == "invalid" || admission == "array")
            {
                var history = JObject.Parse(SessionState.GetString(JobsKey, ""));
                history["jobs"][0]["run_admission"] = new JObject { ["phase"] = admission == "array" ? new JArray() : new JValue("unrecognized") };
                SessionState.SetString(JobsKey, history.ToString());
            }
            _jobs.Clear();
            ManagerField("_currentJobId").SetValue(null, null);
            InvokeManager("TryRestoreFromSessionState");

            Assert.AreEqual(job.JobId, TestJobManager.CurrentJobId, "Elapsed time is not proof that the original native run terminated.");
            var restored = TestJobManager.GetJob(job.JobId);
            Assert.AreEqual(TestJobStatus.Running, restored.Status);
            Assert.IsNull(restored.Control, "This regression must cover an unsupported or unavailable native observer.");
            Assert.AreEqual(1, restored.CompletedTests);
            var service = RestoreCallbacks();
            Assert.IsNotNull(service);
            Assert.IsTrue(TestRunnerService.HasOwnedNativeRun);
            Assert.Throws<InvalidOperationException>(() => TestJobManager.StartJob(TestMode.EditMode));
            Assert.Throws<NotSupportedException>(() => TestJobManager.CancelJob(job.JobId));
            Assert.AreEqual(TestJobStatus.Running, TestJobManager.GetJob(job.JobId).Status);
            Assert.IsTrue(service.RunTestsAsync(TestMode.EditMode).IsFaulted, "The recovered service must not enter Execute again.");
            Assert.AreSame(service, RestoreCallbacks());

            service.OnError("owned terminal callback");
            Assert.IsFalse(TestJobManager.HasRunningJob);
            Assert.IsFalse(TestRunnerService.HasOwnedNativeRun);
            Assert.AreEqual("owned terminal callback", TestJobManager.GetJob(job.JobId).Error);
        }

        [Test]
        public void ControlLessReloadKeepsOriginalInitializationDeadlineAndQuarantinesTimedOutOwner()
        {
            var job = AddJob();
            job.StartedUnixMs = job.LastUpdateUnixMs = DateTimeOffset.UtcNow.AddMinutes(-6).ToUnixTimeMilliseconds();
            job.InitTimeoutMs = 120000;
            job.RunAdmission = new JObject { ["phase"] = "executing", ["filters"] = JValue.CreateNull() };
            InvokeManager("PersistToSessionState", true);
            _jobs.Clear();
            InvokeManager("TryRestoreFromSessionState");
            var service = RestoreCallbacks();
            Assert.IsNotNull(service);
            Assert.AreEqual(job.StartedUnixMs, _jobs[job.JobId].StartedUnixMs);
            Assert.AreEqual(job.InitTimeoutMs, _jobs[job.JobId].InitTimeoutMs);

            Assert.AreEqual(TestJobStatus.Failed, TestJobManager.GetJob(job.JobId).Status);
            Assert.IsTrue(TestRunnerService.HasRetiredRun, "A caller timeout must not release unknown native ownership.");
            Assert.Throws<InvalidOperationException>(() => TestJobManager.StartJob(TestMode.EditMode));
            service.OnError("late native termination");
            Assert.IsFalse(TestRunnerService.HasRetiredRun);
            StringAssert.Contains("failed to initialize", TestJobManager.GetJob(job.JobId).Error);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ApiReleasePreservesOnlyPotentiallyInvokedOwner(bool queued)
        {
            var job = AddJob();
            job.RunAdmission = new JObject { ["phase"] = queued ? "queued" : "executing", ["filters"] = JValue.CreateNull() };
            var service = new TestRunnerService();
            ServiceField.SetValue(null, service);
            service.ResumeJobAfterReload(job.JobId, job.Mode);
            typeof(TestRunnerService).GetMethod("ReleaseApi", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(service, null);
            Assert.AreEqual(!queued, TestRunnerService.HasRetiredRun);
            Assert.AreEqual(job.JobId, TestJobManager.CurrentJobId);
        }

        [Test]
        public void RecoveryDoesNotReplaceAnIndependentRetiredOwnerOrAssignItsCallbackToCurrentJob()
        {
            var job = AddJob();
            SessionState.SetString(RetiredKey, "independent-retired-owner");
            var service = RestoreCallbacks();
            Assert.AreEqual("independent-retired-owner", SessionState.GetString(RetiredKey, ""));
            service.OnError("independent owner's terminal callback");
            Assert.AreEqual(job.JobId, TestJobManager.CurrentJobId);
            Assert.AreEqual(TestJobStatus.Running, job.Status);
            Assert.IsNull(job.Error);
            Assert.AreSame(service, RestoreCallbacks());
            Assert.AreEqual(job.JobId, SessionState.GetString(RetiredKey, ""));
        }

        [Test]
        public void ReloadInterruptionRetainsCompletedLeavesWithoutReportingTestAssertionFailure()
        {
            var job = AddJob();
            job.TotalTests = 82;
            var service = RestoreCallbacks();
            service.TestFinished(new ResultStub("Fixture.Completed", "Passed"));
            InvokeManager("BeforeAssemblyReload");
            _jobs.Clear();
            InvokeManager("TryRestoreFromSessionState");
            service.OnError("Native test execution stopped.");
            var restored = _jobs[job.JobId];
            Assert.AreEqual("interrupted_by_reload", restored.CompletionKind);
            Assert.AreEqual(1, restored.CompletedTests);
            Assert.AreEqual(82, restored.TotalTests);
            Assert.AreEqual("partial", restored.ResultAvailability);
            Assert.AreEqual(1, restored.RetainedSummary.Passed);
            Assert.AreEqual(0, restored.RetainedSummary.Failed);
            Assert.NotNull(restored.ResultArtifact);
            var response = JObject.FromObject(
                MCPForUnity.Editor.Tools.GetTestJob.HandleCommand(
                    new JObject
                    {
                        ["job_id"] = job.JobId,
                        ["page_size"] = 10,
                        ["includeDetails"] = true,
                    }
                )
            );
            Assert.IsTrue((bool)response["success"], response.ToString());
            Assert.AreEqual("interrupted_by_reload", (string)response["data"]["completion_kind"]);
            Assert.AreEqual(82, (int)response["data"]["progress"]["total"]);
            Assert.AreEqual(1, ((JArray)response["data"]["result_page"]["items"]).Count);
        }

        [Test]
        public void ExpectedReloadResumePreservesProgressAndAllowsNormalCompletion()
        {
            var job = AddJob();
            job.TotalTests = 2;
            var service = RestoreCallbacks();
            service.TestFinished(new ResultStub("Fixture.Before", "Passed"));
            InvokeManager("BeforeAssemblyReload");
            TestJobManager.OnRunStarted(1); // A resumed runner can report only remaining tests.
            Assert.AreEqual(2, job.TotalTests);
            Assert.AreEqual(1, job.CompletedTests);
            service.TestFinished(new ResultStub("Fixture.After", "Passed"));
            service.RunFinished(ResultStub.Suite(new ResultStub("Fixture.Before", "Passed"), new ResultStub("Fixture.After", "Passed")));
            Assert.AreEqual(TestJobStatus.Succeeded, job.Status);
            Assert.AreEqual("completed", job.CompletionKind);
            Assert.AreEqual(2, job.CompletedTests);
        }

        [Test]
        public void ResumingUnknownTotalDoesNotShrinkTheRunToItsLastLeaf()
        {
            var job = AddJob();
            var service = RestoreCallbacks();
            var first = new ResultStub("Fixture.First", "Passed");
            var last = new ResultStub("Fixture.Last", "Passed");
            TestJobManager.OnRunStarted(null);
            service.TestFinished(first);
            service = ReloadOwner(service);
            service.RunStarted(last.Test);
            service.TestFinished(last);
            service.RunFinished(ResultStub.Suite(first, last));

            var restored = _jobs[job.JobId];
            Assert.AreEqual(TestJobStatus.Succeeded, restored.Status, restored.Error);
            Assert.AreEqual(2, restored.Result.Summary.Total);
            Assert.AreEqual(2, restored.Result.Results.Count);
        }

        [TestCase(true, true, false)]
        [TestCase(true, false, false)]
        [TestCase(false, true, false)]
        [TestCase(false, false, false)]
        [TestCase(false, true, true)]
        [TestCase(true, true, true)]
        public void EarlierLeavesCannotFillAShortResumedSubtree(bool complete, bool fullTree, bool secondReload)
        {
            var job = AddJob();
            var service = RestoreCallbacks();
            TestJobManager.OnRunStarted(null);
            var a = new ResultStub("Fixture.A", "Passed");
            var b = new ResultStub("Fixture.B", "Passed");
            service.TestFinished(a);
            service.TestFinished(b);
            service = ReloadOwner(service);
            var c = new ResultStub("Fixture.C", "Passed");
            var d = new ResultStub("Fixture.D", "Passed") { TestId = new string('d', 257) };
            service.RunStarted(new TestStub("Remaining", true, "suite", "suite") { Children = new[] { c.Test, d.Test } });
            service.TestFinished(c);
            if (secondReload)
                service = ReloadOwner(service);
            if (complete)
                service.TestFinished(d);
            service.RunFinished(
                fullTree ? (complete ? ResultStub.Suite(a, b, c, d) : ResultStub.Suite(a, b, c)) : (complete ? ResultStub.Suite(c, d) : ResultStub.Suite(c))
            );
            var restored = _jobs[job.JobId];
            Assert.AreEqual(complete ? TestJobStatus.Succeeded : TestJobStatus.Failed, restored.Status);
            Assert.AreEqual(complete ? "completed" : "interrupted_by_reload", restored.CompletionKind);
        }

        [TestCase("Failed")]
        [TestCase("Inconclusive")]
        public void CompletedReplayStillCountsWhenTheEarlierOutcomeWins(string earlier)
        {
            var job = AddJob();
            var service = RestoreCallbacks();
            TestJobManager.OnRunStarted(null);
            service.TestFinished(new ResultStub("Fixture.A", earlier));
            service = ReloadOwner(service);
            var replay = new ResultStub("Fixture.A", "Passed") { TestId = "after-reload" };
            service.RunStarted(replay.Test);
            service.TestFinished(replay);
            service.RunFinished(ResultStub.Suite(replay));
            Assert.AreEqual("completed", _jobs[job.JobId].CompletionKind);
            Assert.AreEqual(earlier, _jobs[job.JobId].Result.Results.Single().State);
        }

        [TestCase(false, true, false)]
        [TestCase(true, true, false)]
        [TestCase(false, false, false)]
        [TestCase(false, true, true)]
        [TestCase(false, false, true)]
        public void ReloadBeforeReplayDoesNotDoubleCountPreviouslyCompletedLeaves(bool replayBeforeReload, bool complete, bool longNames)
        {
            var job = AddJob();
            var service = RestoreCallbacks();
            TestJobManager.OnRunStarted(null);
            string alias = longNames ? new string('a', 1025) : "Fixture.A";
            service.TestFinished(new ResultStub("Fixture.A", "Passed") { StableIdentity = alias });
            service = ReloadOwner(service);
            var a = new ResultStub("Fixture.A", "Passed") { TestId = longNames ? new string('r', 1025) : "resumed-a", StableIdentity = alias };
            var b = new ResultStub("Fixture.B", "Passed") { TestId = "resumed-b" };
            service.RunStarted(new TestStub("All", true, "suite", "suite") { Children = new[] { a.Test, b.Test } });
            if (replayBeforeReload)
                service.TestFinished(a);
            service = ReloadOwner(service);
            service.TestFinished(a);
            if (complete)
                service.TestFinished(b);
            service.RunFinished(complete ? ResultStub.Suite(a, b) : ResultStub.Suite(a));

            var restored = _jobs[job.JobId];
            Assert.AreEqual(complete ? "completed" : "interrupted_by_reload", restored.CompletionKind);
            if (complete)
                Assert.AreEqual(2, restored.Result.Results.Count);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void UnavailableResumeAliasDoesNotEraseKnownMembership(bool complete)
        {
            var job = AddJob();
            var service = RestoreCallbacks();
            TestJobManager.OnRunStarted(null);
            var a = new ResultStub("Fixture.A", "Passed");
            var b = new ResultStub("Fixture.B", "Passed");
            service.TestFinished(a);
            service = ReloadOwner(service);
            b.ThrowOnUniqueName = true;
            var resumed = (TestStub)b.Test;
            service.RunStarted(new TestStub("All", true, "suite", "suite") { Children = new[] { a.Test, resumed } });
            service.TestFinished(a);
            if (complete)
                service.TestFinished(b);
            service.RunFinished(complete ? ResultStub.Suite(a, b) : ResultStub.Suite(a));

            var restored = _jobs[job.JobId];
            Assert.AreEqual(complete ? "completed" : "interrupted_by_reload", restored.CompletionKind);
            Assert.IsNull(restored.ResumedCount);
            Assert.IsNull(restored.ResumedIds);
        }

        [Test]
        public void ResumedMembershipBelongsToTheCurrentGeneration()
        {
            var job = AddJob();
            var service = RestoreCallbacks();
            TestJobManager.OnRunStarted(null);
            service.TestFinished(new ResultStub("Fixture.A", "Passed"));
            service = ReloadOwner(service);
            var b = new ResultStub("Fixture.B", "Passed");
            var c = new ResultStub("Fixture.C", "Passed");
            service.RunStarted(new TestStub("Remaining", true, "suite", "suite") { Children = new[] { b.Test, c.Test } });
            service.TestFinished(b);
            service = ReloadOwner(service);
            service.RunStarted(c.Test);
            service.TestFinished(c);
            service.RunFinished(ResultStub.Suite(c));
            Assert.AreEqual(TestJobStatus.Succeeded, _jobs[job.JobId].Status);
            Assert.AreEqual(3, _jobs[job.JobId].Result.Results.Count);
        }

        [Test]
        public void ReloadKeepsTheFailurePreviewOmissionAcrossCheckpoints()
        {
            var job = AddJob();
            for (int i = 0; i < 25; i++)
                TestJobManager.OnLeafTestFinished("Fixture." + i + new string('a', 240), true, new string('m', 256));

            int omitted = 0;
            for (int i = 0; i < 2; i++)
            {
                InvokeManager("PersistToSessionState", true);
                var saved = JObject.Parse(SessionState.GetString(JobsKey, ""))["jobs"][0];
                int count = (int)saved["omitted_failure_previews"];
                Assert.Greater(count, 0);
                if (i > 0)
                    Assert.AreEqual(omitted, count);
                omitted = count;
                _jobs.Clear();
                InvokeManager("TryRestoreFromSessionState");
                var progress = JObject.FromObject(TestJobManager.ToSerializable(_jobs[job.JobId], false, false))["progress"];
                Assert.IsTrue((bool)progress["failures_capped"]);
                Assert.AreEqual(25, progress["failures_so_far"].Count() + omitted);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        [TestCase(true, "Failed")]
        [TestCase(true, "Skipped")]
        [TestCase(true, "Passed", true)]
        [TestCase(false, "Passed", true)]
        [TestCase(true, "Failed", true)]
        [TestCase(true, "Skipped", true)]
        public void ResultIdentityFailureKeepsTheAvailableIdentity(bool missingId, string state = "Passed", bool reload = false)
        {
            var job = AddJob();
            job.TotalTests = 1;
            var runner = RestoreCallbacks();
            if (reload)
            {
                runner = ReloadOwner(runner);
                job = _jobs[job.JobId];
            }
            var leaf = new ResultStub("Fixture.Pass", state) { ThrowOnUniqueName = !missingId, ThrowOnId = missingId };
            runner.TestFinished(leaf);
            runner.RunFinished(ResultStub.Suite(leaf));
            Assert.AreEqual("available", job.ResultAvailability);
            var row = job.Result.Results.Single();
            Assert.AreEqual(missingId, row.TestId == null);
            Assert.AreEqual(!missingId, row.ReloadIdentity == null);
            _jobs.Clear();
            InvokeManager("TryRestoreFromSessionState");
            var page = JObject.FromObject(
                MCPForUnity.Editor.Tools.GetTestJob.HandleCommand(
                    new JObject
                    {
                        ["job_id"] = job.JobId,
                        ["page_size"] = 1,
                        ["includeDetails"] = true,
                    }
                )
            );
            Assert.AreEqual("Fixture.Pass", (string)page["data"]["result_page"]["items"][0]["fullName"]);
            var export = JObject.FromObject(MCPForUnity.Editor.Tools.ExportTestJob.HandleCommand(new JObject { ["job_id"] = job.JobId, ["format"] = "json" }));
            Assert.IsTrue((bool)export["success"], export.ToString());
            Assert.AreEqual(1, JObject.Parse((string)export["data"]["content"])["results"].Count());
        }

        [TestCase("Failed", false)]
        [TestCase("Inconclusive", false)]
        [TestCase("Skipped", false)]
        [TestCase("Passed", false)]
        [TestCase("Failed", true)]
        [TestCase("Inconclusive", true)]
        [TestCase("Skipped", true)]
        public void SummaryOnlyReplayCannotBeHiddenByPassedCheckpoints(string state, bool partial)
        {
            var job = AddJob();
            job.TotalTests = 2;
            var runner = RestoreCallbacks();
            runner.TestFinished(new ResultStub("A", "Passed"));
            runner.TestFinished(new ResultStub("B", "Passed"));
            var previous = TestJobManager.SnapshotResultsForCapture(job.JobId);
            int nonPass = partial ? 2 : 1;
            var summary = new TestRunSummary(
                2,
                state == "Passed" ? 2 : 2 - nonPass,
                state == "Failed" ? nonPass : 0,
                state == "Skipped" ? nonPass : 0,
                0.2,
                "Passed",
                state == "Inconclusive" ? nonPass : 0
            );
            var rows = partial ? new[] { TestRunTestResult.FromAdaptor(new ResultStub("A", state)) } : Array.Empty<TestRunTestResult>();
            var terminal = new TestRunResult(summary, rows) { Availability = "quota_exceeded" };
            TestJobManager.FinalizeCurrentJobFromRunFinished(terminal, previous);
            void CheckResult(TestJob actual)
            {
                Assert.AreEqual(2, actual.RetainedSummary.Total);
                Assert.AreEqual(summary.Passed, actual.RetainedSummary.Passed);
                Assert.AreEqual(summary.Failed, actual.RetainedSummary.Failed);
                Assert.AreEqual(summary.Inconclusive, actual.RetainedSummary.Inconclusive);
                Assert.AreEqual(summary.Skipped, actual.RetainedSummary.Skipped);
                Assert.AreEqual(TestJobManager.ClassifySummary(summary), actual.Status);
                Assert.AreEqual("quota_exceeded", actual.ResultAvailability);
            }
            CheckResult(job);
            _jobs.Clear();
            InvokeManager("TryRestoreFromSessionState");
            CheckResult(_jobs[job.JobId]);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void OneIdlessLiveLeafCannotFillTwoExpectedSlots(bool reload)
        {
            var job = AddJob();
            job.TotalTests = 2;
            var runner = RestoreCallbacks();
            if (reload)
                runner = ReloadOwner(runner);
            var a = new ResultStub("A", "Passed") { ThrowOnId = true };
            runner.TestFinished(a);
            runner.RunFinished(ResultStub.Suite(a));
            var completed = _jobs[job.JobId];
            Assert.AreEqual(TestJobStatus.Failed, completed.Status);
            Assert.AreEqual(1, completed.Result.Results.Count);
            Assert.AreEqual(1, completed.RetainedSummary.Total);
            Assert.AreNotEqual("completed", completed.CompletionKind);
        }

        [TestCase(false, false, 3)]
        [TestCase(true, false, 3)]
        [TestCase(false, true, 2)]
        [TestCase(true, true, 2)]
        [TestCase(true, false, 2, "Failed")]
        [TestCase(false, false, 2, "Inconclusive")]
        public void OverlappingIdlessCallbackIsRetainedOnce(bool reload, bool reorder, int expected, string state = "Passed")
        {
            var job = AddJob();
            job.TotalTests = expected;
            var service = RestoreCallbacks();
            if (reload)
                service = ReloadOwner(service);
            var a = new ResultStub("A", "Passed") { ThrowOnId = true };
            var b = new ResultStub("B", state);
            service.TestFinished(a);
            service.TestFinished(b);
            service.RunFinished(reorder ? ResultStub.Suite(b, a) : ResultStub.Suite(a));

            void Check(TestJob completed)
            {
                Assert.AreEqual(2, completed.RetainedSummary.Total);
                Assert.AreEqual(
                    expected == 2 ? "completed"
                        : reload ? "interrupted_by_reload"
                        : "interrupted",
                    completed.CompletionKind
                );
                Assert.AreEqual(
                    expected > 2 || state == "Failed" ? TestJobStatus.Failed
                        : state == "Passed" ? TestJobStatus.Succeeded
                        : TestJobStatus.Inconclusive,
                    completed.Status
                );
                var stored = (TestRunResult)typeof(TestJobManager).GetMethod("RestoreResult", PrivateStatic).Invoke(null, new object[] { completed });
                CollectionAssert.AreEquivalent(new[] { "A", "B" }, stored.Results.Select(x => x.FullName));
                Assert.AreEqual(state, stored.Results.Single(x => x.FullName == "B").State);
            }
            Check(_jobs[job.JobId]);
            _jobs.Clear();
            InvokeManager("TryRestoreFromSessionState");
            Check(_jobs[job.JobId]);
        }

        [TestCase("Passed")]
        [TestCase("Failed")]
        [TestCase("Inconclusive")]
        [TestCase("Skipped")]
        public void RepeatedLiveCallbacksCannotReplaceAChildlessSummary(string outcome)
        {
            var job = AddJob();
            job.TotalTests = 2;
            var service = RestoreCallbacks();
            service.TestFinished(new ResultStub("B", "Passed"));
            service = ReloadOwner(service);
            var a = new ResultStub("A", "Passed") { ThrowOnId = true };
            service.TestFinished(a);
            service.TestFinished(a);
            service.RunFinished(new ResultStub("Suite", "Passed") { IsSuite = true, SummaryOnlySecond = outcome });
            _jobs.Clear();
            InvokeManager("TryRestoreFromSessionState");
            var completed = _jobs[job.JobId];
            Assert.AreEqual(2, completed.RetainedSummary.Total);
            Assert.AreEqual(outcome == "Passed" ? 2 : 1, completed.RetainedSummary.Passed);
            Assert.AreEqual(outcome == "Failed" ? 1 : 0, completed.RetainedSummary.Failed);
            Assert.AreEqual(outcome == "Skipped" ? 1 : 0, completed.RetainedSummary.Skipped);
            Assert.AreEqual(outcome == "Inconclusive" ? 1 : 0, completed.RetainedSummary.Inconclusive);
        }

        [TestCase(true, false)]
        [TestCase(true, true)]
        [TestCase(false, false)]
        [TestCase(false, true)]
        public void FinalTreeCannotCountTheSameIdlessObjectTwice(bool repeated, bool live)
        {
            var job = AddJob();
            job.TotalTests = 2;
            var runner = RestoreCallbacks();
            var a = new ResultStub("A", "Passed") { ThrowOnId = true };
            if (live)
                runner.TestFinished(a);
            runner.RunFinished(ResultStub.Suite(a, repeated ? a : new ResultStub("A", "Passed") { ThrowOnId = true }));
            var completed = _jobs[job.JobId];
            Assert.AreEqual(repeated ? "interrupted" : "completed", completed.CompletionKind);
            Assert.AreEqual(repeated ? 1 : 2, completed.Result.Results.Count);
            Assert.AreEqual(completed.Result.Results.Count, completed.RetainedSummary.Total);
        }

        [TestCase("Skipped")]
        [TestCase("Inconclusive")]
        public void LiveFailureReplayDoesNotConsumeAPassingSibling(string outcome)
        {
            var job = AddJob();
            job.TotalTests = 2;
            var service = RestoreCallbacks();
            var sibling = new ResultStub("B", "Passed");
            service.TestFinished(new ResultStub("A", "Failed"));
            service.TestFinished(sibling);
            service.RunFinished(ResultStub.Suite(new ResultStub("A", outcome), sibling));

            void CheckSummary()
            {
                var summary = _jobs[job.JobId].RetainedSummary;
                Assert.AreEqual(1, summary.Failed);
                Assert.AreEqual(1, summary.Passed);
                Assert.AreEqual(0, summary.Skipped);
                Assert.AreEqual(0, summary.Inconclusive);
            }
            CheckSummary();
            _jobs.Clear();
            InvokeManager("TryRestoreFromSessionState");
            CheckSummary();
        }

        [TestCase(false)]
        [TestCase(true)]
        [TestCase(false, true)]
        public void FinalIdentityCanRecoverAnAliasMissingFromLiveCallbacks(bool shared, bool secondReload = false)
        {
            var job = AddJob();
            job.TotalTests = 3;
            var service = RestoreCallbacks();
            service.TestFinished(new ResultStub("A", "Failed") { TestId = "old" });
            service = ReloadOwner(service);
            service.TestFinished(new ResultStub("A", "Passed") { TestId = "new", ThrowOnUniqueName = true });
            var b = new ResultStub("B", "Passed");
            service.TestFinished(b);
            var replay = new ResultStub("A", "Passed") { TestId = "new" };
            if (secondReload)
            {
                service.TestFinished(replay);
                service = ReloadOwner(service);
                service.RunFinished(ResultStub.Suite(new ResultStub("B", "Passed")));
            }
            else
                service.RunFinished(ResultStub.Suite(replay, shared ? b : new ResultStub("B", "Passed")));
            var completed = _jobs[job.JobId];
            Assert.AreEqual("interrupted_by_reload", completed.CompletionKind);
            Assert.AreEqual(2, completed.Result.Results.Count);
            var row = completed.Result.Results.Single(x => x.FullName == "A");
            Assert.AreEqual("Failed", row.State);
            Assert.AreEqual(TestRunTestResult.Identity("new"), row.TestId);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void CheckpointCountsIdlessObjectsOncePerInstance(bool repeat)
        {
            var job = AddJob();
            job.TotalTests = 3;
            var service = RestoreCallbacks();
            var a = new ResultStub("A", "Passed") { ThrowOnId = true };
            service.TestFinished(a);
            service.TestFinished(repeat ? a : new ResultStub("A", "Passed") { ThrowOnId = true });
            service = ReloadOwner(service);
            var b = new ResultStub("B", "Passed");
            service.TestFinished(b);
            service.RunFinished(ResultStub.Suite(b));
            var completed = _jobs[job.JobId];
            Assert.AreEqual(repeat ? "interrupted_by_reload" : "completed", completed.CompletionKind);
            Assert.AreEqual(repeat ? 2 : 3, completed.Result.Results.Count);
        }

        [Test]
        public void CaptureQuotaAppliesToUniqueResultsWhenOnlyOneAdaptorIsShared()
        {
            const int count = 5001;
            var job = AddJob();
            job.TotalTests = count;
            var service = RestoreCallbacks();
            var final = new ResultStub[count];
            for (int i = 0; i < count; i++)
            {
                string name = "Case" + i;
                var live = new ResultStub(name, "Passed") { ThrowOnId = i == 0 };
                service.TestFinished(live);
                final[i] = i == 0 ? live : new ResultStub(name, i == count - 1 ? "Failed" : "Passed", "final");
            }
            service.RunFinished(ResultStub.Suite(final));
            var completed = _jobs[job.JobId];
            Assert.AreEqual("available", completed.ResultAvailability);
            Assert.AreEqual(count, completed.Result.Results.Count);
            Assert.AreEqual("Failed", completed.Result.Results.Last().State);
        }

        [TestCase(1)]
        [TestCase(2)]
        [TestCase(1, "Failed", false)]
        [TestCase(1, "Inconclusive", false)]
        [TestCase(1, "Failed", true)]
        [TestCase(2, "Inconclusive", true)]
        public void DistinctFinalAdaptorCannotDiscardTheOnlyLiveReloadAlias(int expected, string previous = "Passed", bool missing = false)
        {
            var job = AddJob();
            job.TotalTests = expected;
            var service = RestoreCallbacks();
            service.TestFinished(new ResultStub("A", previous) { TestId = "old", ThrowOnId = missing });
            service = ReloadOwner(service);
            service.TestFinished(new ResultStub("A", "Passed") { TestId = "new" });
            service.RunFinished(ResultStub.Suite(new ResultStub("A", "Passed") { TestId = "new", ThrowOnUniqueName = true }));
            var completed = _jobs[job.JobId];
            Assert.AreEqual(1, completed.Result.Results.Count);
            var row = completed.Result.Results.Single();
            Assert.AreEqual(previous, row.State);
            Assert.AreEqual(TestRunTestResult.Identity("new"), row.TestId);
            Assert.IsNotNull(row.ReloadIdentity);
            Assert.AreEqual(expected == 1 ? "completed" : "interrupted_by_reload", completed.CompletionKind);
        }

        [TestCase("Passed")]
        [TestCase("Inconclusive")]
        [TestCase("Skipped")]
        [TestCase("Failed")]
        [TestCase("Failed", true, false)]
        [TestCase("Inconclusive", true, false)]
        [TestCase("Skipped", true, true)]
        [TestCase("Failed", true, true)]
        public void FinalCountsOverridePassingCallbacksWithoutExtraLeaves(string final, bool missingId = false, bool reload = false)
        {
            var job = AddJob();
            job.TotalTests = 2;
            var runner = RestoreCallbacks();
            if (reload)
                runner = ReloadOwner(runner);
            runner.TestFinished(new ResultStub("A", "Passed") { ThrowOnId = missingId });
            runner.TestFinished(new ResultStub("B", "Passed"));
            runner.RunFinished(new ResultStub("Suite", "Passed") { IsSuite = true, SummaryOnlySecond = final });
            void Check()
            {
                var completed = _jobs[job.JobId];
                var summary = completed.RetainedSummary;
                Assert.AreEqual(2, summary.Total);
                Assert.AreEqual(final == "Passed" ? 2 : 1, summary.Passed);
                Assert.AreEqual(final == "Inconclusive" ? 1 : 0, summary.Inconclusive);
                Assert.AreEqual(final == "Skipped" ? 1 : 0, summary.Skipped);
                Assert.AreEqual(final == "Failed" ? 1 : 0, summary.Failed);
                Assert.AreEqual(
                    final == "Inconclusive" ? TestJobStatus.Inconclusive
                        : final == "Failed" ? TestJobStatus.Failed
                        : TestJobStatus.Succeeded,
                    completed.Status
                );
                var export = JObject.FromObject(
                    MCPForUnity.Editor.Tools.ExportTestJob.HandleCommand(new JObject { ["job_id"] = job.JobId, ["format"] = "junit" })
                );
                Assert.IsTrue((bool)export["success"], export.ToString());
                var xml = new System.Xml.XmlDocument();
                xml.LoadXml((string)export["data"]["content"]);
                var alerts = xml.SelectNodes("//failure|//error|//skipped");
                Assert.AreEqual(final == "Inconclusive" || final == "Failed" ? 1 : 0, alerts.Count);
            }
            Check();
            _jobs.Clear();
            InvokeManager("TryRestoreFromSessionState");
            Check();
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ARealSkipCannotMaskMissingInconclusiveEvidence(bool represented)
        {
            var job = AddJob();
            job.TotalTests = 2;
            var runner = RestoreCallbacks();
            runner.TestFinished(new ResultStub("A", "Skipped"));
            runner.TestFinished(new ResultStub("B", represented ? "Inconclusive" : "Passed"));
            runner.RunFinished(new ResultStub("Suite", "Skipped") { IsSuite = true, SummaryOnlySecond = "Inconclusive" });
            for (int pass = 0; pass < 3; pass++)
            {
                if (pass == 2)
                {
                    _jobs.Clear();
                    InvokeManager("TryRestoreFromSessionState");
                }
                Assert.AreEqual(1, _jobs[job.JobId].RetainedSummary.Inconclusive);
                Assert.AreEqual(1, _jobs[job.JobId].RetainedSummary.Skipped);
                var export = JObject.FromObject(
                    MCPForUnity.Editor.Tools.ExportTestJob.HandleCommand(new JObject { ["job_id"] = job.JobId, ["format"] = "junit" })
                );
                Assert.IsTrue((bool)export["success"], export.ToString());
                var xml = new System.Xml.XmlDocument();
                xml.LoadXml((string)export["data"]["content"]);
                Assert.AreEqual(represented ? 0 : 1, xml.SelectNodes("//error").Count);
                Assert.AreEqual(represented ? 2 : 1, xml.SelectNodes("//skipped").Count);
            }
        }

        [Test]
        public void MissingFailureDetailsCannotProduceAPassingReplay()
        {
            var job = AddJob();
            job.TotalTests = 1;
            job.ReloadGeneration = 1;
            job.OmittedFailurePreviews = 1;
            var runner = RestoreCallbacks();
            var leaf = new ResultStub("Fixture.Pass", "Passed");
            runner.TestFinished(leaf);
            runner.RunFinished(ResultStub.Suite(leaf));
            Assert.AreEqual(TestJobStatus.Inconclusive, job.Status);
            void CheckReport()
            {
                var receipt = JObject.FromObject(
                    MCPForUnity.Editor.Tools.ExportTestJob.HandleCommand(new JObject { ["job_id"] = job.JobId, ["format"] = "junit" })
                );
                Assert.IsTrue((bool)receipt["success"], receipt.ToString());
                var document = new System.Xml.XmlDocument { XmlResolver = null };
                document.LoadXml((string)receipt["data"]["content"]);
                Assert.AreEqual("1", document.DocumentElement.GetAttribute("errors"));
                Assert.NotNull(document.SelectSingleNode("//testcase[@name='unity_run_evidence']/error"));
            }
            CheckReport();
            _jobs.Clear();
            InvokeManager("TryRestoreFromSessionState");
            Assert.AreEqual(TestJobStatus.Inconclusive, _jobs[job.JobId].Status);
            CheckReport();
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SuiteOnlyCompletionChecksInitialCountWithoutLeafCallbacks(bool complete)
        {
            var job = AddJob();
            var runner = RestoreCallbacks();
            var a = new ResultStub("Fixture.A", "Passed");
            var b = new ResultStub("Fixture.B", "Passed");
            runner.RunStarted(new TestStub("All", true, "suite", "suite") { Children = new[] { a.Test, b.Test } });
            Assert.AreEqual(2, job.TotalTests);
            runner.RunFinished(complete ? ResultStub.Suite(a, b) : ResultStub.Suite(a));
            void Check()
            {
                var current = _jobs[job.JobId];
                Assert.AreEqual(complete ? "completed" : "interrupted", current.CompletionKind);
                Assert.AreEqual(complete ? TestJobStatus.Succeeded : TestJobStatus.Failed, current.Status);
                var receipt = JObject.FromObject(
                    MCPForUnity.Editor.Tools.ExportTestJob.HandleCommand(new JObject { ["job_id"] = job.JobId, ["format"] = "junit" })
                );
                Assert.AreEqual(complete, (bool)receipt["success"]);
            }
            Check();
            _jobs.Clear();
            InvokeManager("TryRestoreFromSessionState");
            Check();
        }

        [Test]
        public void MatchingSuccessfulResultsAreCapturedOnce()
        {
            const int amount = 256;
            var job = AddJob();
            job.TotalTests = amount;
            var runner = RestoreCallbacks();
            var leaves = Enumerable.Range(0, amount).Select(i => new ResultStub("Fixture.Pass" + i, "Passed", new string('a', 1024))).ToArray();
            foreach (var leaf in leaves)
                runner.TestFinished(leaf);
            var suite = ResultStub.Suite(leaves);
            long start = GC.GetAllocatedBytesForCurrentThread();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            runner.RunFinished(suite);
            watch.Stop();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
            UnityEngine.Debug.Log($"CaptureCost {watch.Elapsed.TotalMilliseconds:F2} ms {allocated} bytes");
            Assert.AreEqual(TestJobStatus.Succeeded, job.Status, job.Error);
            Assert.AreEqual(amount, job.Result.Results.Count);
            Assert.AreEqual(25.6, job.Result.Summary.DurationSeconds, 0.001);
            Assert.AreEqual(amount, leaves.Sum(leaf => leaf.NameReads));
        }

        [Test]
        public void BeforeReload_FlushesProgressDespitePersistenceThrottle()
        {
            var job = AddJob();
            InvokeManager("PersistToSessionState", true);
            ManagerField("_lastPersistUnixMs").SetValue(null, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1000);
            TestJobManager.OnLeafTestFinished("Fixture.LastTest", true, "assertion failed");
            Assert.AreEqual(0, (int)JObject.Parse(SessionState.GetString(JobsKey, ""))["jobs"][0]["completed_tests"]);

            InvokeManager("BeforeAssemblyReload");
            _jobs.Clear();
            InvokeManager("TryRestoreFromSessionState");

            Assert.AreEqual(1, _jobs[job.JobId].CompletedTests);
            Assert.AreEqual("Fixture.LastTest", _jobs[job.JobId].LastFinishedTestFullName);
            Assert.AreEqual("assertion failed", _jobs[job.JobId].FailuresSoFar.Single().Message);
        }

        [Test]
        public void RecoveredRunFinished_FinalizesWithoutOriginalTask_AndRetainsEarlierResults()
        {
            var job = AddJob();
            var service = RestoreCallbacks();
            var passedBeforeReload = new ResultStub("Fixture.BeforeReload", "Passed");
            var failedAfterReload = new ResultStub("Fixture.AfterReload", "Failed", "assertion failed");
            service.TestFinished(failedAfterReload);
            service.RunFinished(ResultStub.Suite(passedBeforeReload, failedAfterReload));

            Assert.AreEqual(TestJobStatus.Failed, job.Status);
            Assert.IsNull(TestJobManager.CurrentJobId);
            Assert.IsFalse(TestRunStatus.IsRunning);
            Assert.AreEqual(2, job.CompletedTests);
            Assert.AreEqual(2, job.Result.Results.Count);
            Assert.AreEqual(0, RetainedResults(service).Count, "Final results must not retain Unity adaptor trees.");
            var payload = JObject.FromObject(TestJobManager.ToSerializable(job, false, true));
            Assert.AreEqual(1, (int)payload["result"]["summary"]["failed"]);
            Assert.AreEqual("assertion failed", (string)payload["result"]["results"][0]["message"]);
        }

        [Test]
        public void IdleService_DoesNotRetainManualRunResults()
        {
            var service = new TestRunnerService();
            ServiceField.SetValue(null, service);
            service.TestFinished(new ResultStub("Manual.First", "Passed"));
            service.TestFinished(new ResultStub("Manual.Second", "Failed"));
            Assert.AreEqual(0, RetainedResults(service).Count, "Global manual-run callbacks must not accumulate in the idle MCP service.");
        }

        [TestCase(false, 0)]
        [TestCase(true, 1000)]
        public void RunFinished_OnlyMaterializesResultsForAnOwnedRun(bool recoveredRun, int expectedReads)
        {
            TestJob job = recoveredRun ? AddJob() : null;
            var service = recoveredRun ? RestoreCallbacks() : new TestRunnerService();
            ServiceField.SetValue(null, service);
            var leaves = Enumerable.Range(0, 1000).Select(index => new ResultStub("Fixture.Test" + index, "Passed")).ToArray();

            service.RunFinished(ResultStub.Suite(leaves));

            Assert.AreEqual(
                expectedReads,
                leaves.Sum(leaf => leaf.NameReads),
                "Global callbacks for an idle service must not materialize an unrelated result tree."
            );
            if (recoveredRun)
            {
                Assert.AreEqual(TestJobStatus.Succeeded, job.Status);
                Assert.AreEqual(1000, job.Result.Results.Count);
            }
        }

        [Test]
        public void RecoveredRunError_ReleasesCollectedResults()
        {
            AddJob();
            var service = RestoreCallbacks();
            service.TestFinished(new ResultStub("Fixture.BeforeError", "Passed"));
            Assert.AreEqual(1, RetainedResults(service).Count);
            service.OnError("Run interrupted");
            Assert.AreEqual(0, RetainedResults(service).Count);
        }

        [Test]
        public void StartupFailure_ReleasesCollectedResults()
        {
            AddJob();
            var service = new TestRunnerService();
            ServiceField.SetValue(null, service);
            var api = typeof(TestRunnerService).GetField("_testRunnerApi", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(service);
            var scheduler = typeof(TestRunnerApi).GetField("ScheduleJob", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(scheduler);
            scheduler.SetValue(
                api,
                new Func<ExecutionSettings, string>(_ =>
                {
                    service.TestFinished(new ResultStub("Fixture.BeforeStartupFailure", "Passed"));
                    throw new InvalidOperationException("schedule-failure");
                })
            );
            var run = service.RunTestsAsync(TestMode.EditMode);
            Assert.IsTrue(run.IsCompleted);
            Assert.Throws<InvalidOperationException>(() => run.GetAwaiter().GetResult());
            Assert.AreEqual(0, RetainedResults(service).Count);
        }

        private static List<ITestResultAdaptor> RetainedResults(TestRunnerService service) =>
            (List<ITestResultAdaptor>)typeof(TestRunnerService).GetField("_leafResults", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(service);

        [Test]
        public void LateCallbacksFromRecoveredJob_DoNotMutateNewJobOrItsSettings()
        {
            AddJob("old-job");
            var service = RestoreCallbacks();
            var newer = AddJob("new-job");
            newer.CompletedTests = 7;
            newer.TotalTests = 9;
            PlayModeOptionsGuard.Save(false, EnterPlayModeOptions.None);
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;

            service.RunStarted(null);
            service.TestFinished(new ResultStub("Old.Finished", "Failed"));
            service.RunFinished(ResultStub.Suite(new ResultStub("Old.Finished", "Failed")));

            Assert.AreEqual("new-job", TestJobManager.CurrentJobId);
            Assert.AreEqual(TestJobStatus.Running, newer.Status);
            Assert.AreEqual(7, newer.CompletedTests);
            Assert.AreEqual(9, newer.TotalTests);
            Assert.IsTrue(TestRunStatus.IsRunning);
            Assert.IsTrue(PlayModeOptionsGuard.IsPending);
            Assert.IsTrue(EditorSettings.enterPlayModeOptionsEnabled);
            Assert.AreEqual(EnterPlayModeOptions.DisableDomainReload, EditorSettings.enterPlayModeOptions);
        }

        [Test]
        public void RecoveredRun_CannotStartOverlappingRunAfterJobIsCleared()
        {
            AddJob();
            var service = RestoreCallbacks();
            TestJobManager.ClearStuckJob();
            Assert.Throws<InvalidOperationException>(() => service.RunTestsAsync(TestMode.EditMode).GetAwaiter().GetResult());
        }

        [Test]
        public void RecoveredInitializationError_FailsJobAndRestoresSettings()
        {
            var job = AddJob();
            var service = RestoreCallbacks();
            PlayModeOptionsGuard.Save(false, EnterPlayModeOptions.None);
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;

            ((IErrorCallbacks)service).OnError("Prebuild setup failed");

            Assert.AreEqual(TestJobStatus.Failed, job.Status);
            Assert.AreEqual("Prebuild setup failed", job.Error);
            Assert.IsNull(TestJobManager.CurrentJobId);
            Assert.IsFalse(TestRunStatus.IsRunning);
            Assert.IsFalse(PlayModeOptionsGuard.IsPending);
            Assert.IsFalse(EditorSettings.enterPlayModeOptionsEnabled);
        }

        [UnityTest]
        public IEnumerator ClearedRecoveredRun_AfterRunFinished_CanStartNextRun() => CheckRecoveredRunRestart(false);

        [UnityTest]
        public IEnumerator ClearedRecoveredRun_AfterError_CanStartNextRun() => CheckRecoveredRunRestart(true);

        private IEnumerator CheckRecoveredRunRestart(bool error)
        {
            AddJob("old-job");
            var service = RestoreCallbacks();
            TestJobManager.ClearStuckJob();
            if (error)
                service.OnError("Old initialization failed");
            else
                service.RunFinished(ResultStub.Suite(new ResultStub("Old.Pass", "Passed")));

            // Replace only this API instance's scheduler so this does not execute a nested
            // test run. The project pins Test Framework 1.1.33, which exposes this test seam.
            var api = typeof(TestRunnerService).GetField("_testRunnerApi", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(service);
            var scheduler = typeof(TestRunnerApi).GetField("ScheduleJob", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(scheduler);
            bool scheduled = false;
            scheduler.SetValue(
                api,
                new Func<ExecutionSettings, string>(_ =>
                {
                    scheduled = true;
                    return "synthetic-run";
                })
            );
            var nextJob = AddJob("next-job");
            var pending = service.RunTestsAsync(TestMode.EditMode);
            Assert.IsTrue(scheduled, "Terminal callbacks must release recovered ownership.");
            service.RunFinished(ResultStub.Suite(new ResultStub("Next.Pass", "Passed")));
            double deadline = EditorApplication.timeSinceStartup + 5;
            while (!pending.IsCompleted && EditorApplication.timeSinceStartup < deadline)
                yield return null;
            Assert.IsTrue(pending.IsCompleted, "Completion must release the original async waiter.");
            var result = pending.GetAwaiter().GetResult();
            Assert.AreEqual(1, result.Passed);
            Assert.AreEqual(TestJobStatus.Succeeded, nextJob.Status);
        }

        [Test]
        public void ResultTree_ExcludesEmptySuitesFromIndividualResults()
        {
            var emptySuite = new ResultStub("Fixture.EmptySuite", "Failed") { IsSuite = true };
            var leaf = new ResultStub("Fixture.Test", "Passed");
            var result = TestRunResult.Create(ResultStub.Suite(emptySuite, leaf), new ITestResultAdaptor[] { emptySuite });
            Assert.AreEqual(1, result.Results.Count);
            Assert.AreEqual("Fixture.Test", result.Results[0].FullName);
        }

        [Test]
        public void PlayModeGuard_KeepsOriginalSettingsBackupUntilRecoveredRunFinishes()
        {
            AddJob();
            PlayModeOptionsGuard.Save(false, EnterPlayModeOptions.None);
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
            // TestRunStatus is transient and initially false after a reload.
            PlayModeOptionsGuard.RestoreIfIdle();
            Assert.IsTrue(PlayModeOptionsGuard.IsPending);
            Assert.IsTrue(EditorSettings.enterPlayModeOptionsEnabled);
            var service = RestoreCallbacks();
            service.RunFinished(ResultStub.Suite(new ResultStub("Fixture.Pass", "Passed")));
            Assert.IsFalse(PlayModeOptionsGuard.IsPending);
            Assert.IsFalse(EditorSettings.enterPlayModeOptionsEnabled);
            Assert.AreEqual(EnterPlayModeOptions.None, EditorSettings.enterPlayModeOptions);
        }

        [Test]
        public void FailedRun_ReturnsSummaryWithoutDetailsUnlessRequested()
        {
            var job = AddJob();
            job.Status = TestJobStatus.Failed;
            job.Result = TestRunResult.Create(ResultStub.Suite(new ResultStub("Fixture.Fail", "Failed")), Array.Empty<ITestResultAdaptor>());
            var payload = JObject.FromObject(TestJobManager.ToSerializable(job, false, false));
            Assert.AreEqual("failed", (string)payload["status"]);
            Assert.AreEqual(1, (int)payload["result"]["summary"]["failed"]);
            Assert.AreEqual(JTokenType.Null, payload["result"]["results"].Type);
        }

        [Test]
        public void Snapshot_ReportsActualRunInBackgroundSetting()
        {
            var payload = JObject.FromObject(TestJobManager.ToSerializable(AddJob(), false, false));
            Assert.AreEqual(Application.runInBackground, (bool)payload["progress"]["run_in_background"]);
        }

        [Test]
        public void NoThrottle_ErrorBeforeRunStarted_RestoresCapturedPreferences() => CheckNoThrottleRelease(false);

        [Test]
        public void QueuedAdmissionRefusalKeepsManualTestPreferences() => CheckNoThrottleRelease(true);

        private void CheckNoThrottleRelease(bool manual)
        {
            const string activeKey = "TestRunnerNoThrottle_TestRunActive";
            const string capturedKey = "TestRunnerNoThrottle_SettingsCaptured";
            const string idleKey = "TestRunnerNoThrottle_PrevIdleTime";
            const string modeKey = "TestRunnerNoThrottle_PrevInteractionMode";
            bool active = SessionState.GetBool(activeKey, false);
            bool pending = SessionState.GetBool("TestRunnerNoThrottle_ReleasePending", false);
            bool captured = SessionState.GetBool(capturedKey, false);
            int previousIdle = SessionState.GetInt(idleKey, 4);
            int previousMode = SessionState.GetInt(modeKey, 0);
            var read = TestRunnerNoThrottle.ReadPreference;
            var write = TestRunnerNoThrottle.WritePreference;
            var apply = TestRunnerNoThrottle.ApplyInteractionPreferences;
            var preferences = new Dictionary<string, int> { ["ApplicationIdleTime"] = 7, ["InteractionMode"] = 0 };
            int refreshes = 0;
            string originalLeaseRoot = TestRunnerNoThrottle.LeaseRootForTests;
            string ownedLeaseRoot = System.IO.Path.Combine(Application.temporaryCachePath, "McpPreferenceLeaseTests", Guid.NewGuid().ToString("N"));
            try
            {
                TestRunnerNoThrottle.LeaseRootForTests = ownedLeaseRoot;
                SessionState.SetBool(capturedKey, false);
                TestRunnerNoThrottle.ReadPreference = (key, fallback) => preferences.TryGetValue(key, out int value) ? value : fallback;
                TestRunnerNoThrottle.WritePreference = (key, value) => preferences[key] = value;
                TestRunnerNoThrottle.ApplyInteractionPreferences = () => refreshes++;
                var callbackType = typeof(TestRunnerNoThrottle).GetNestedType("TestCallbacks", BindingFlags.NonPublic);
                var callback = Activator.CreateInstance(callbackType, true) as IErrorCallbacks;
                Assert.NotNull(callback, "Initialization errors must be observed even before RunStarted.");
                if (!manual)
                    TestRunnerNoThrottle.ApplyNoThrottlingPreemptive();
                else
                    callback.RunStarted(null);
                Assert.AreEqual(0, preferences["ApplicationIdleTime"]);
                Assert.AreEqual(1, preferences["InteractionMode"]);

                if (manual)
                {
                    var job = AddJob();
                    using var control = new NativeTestRunControl(job.JobId, 0, () => 10, () => new JObject(), _ => true);
                    job.Control = control;
                    InvokeManager("BindControl", job);
                    control.RetireQueued();
                    InvokeManager("TickNativeControls");
                    Assert.IsTrue(SessionState.GetBool(activeKey, false));
                    Assert.AreEqual(0, preferences["ApplicationIdleTime"]);
                    Assert.AreEqual(1, preferences["InteractionMode"]);
                    callback.RunFinished(null);
                }
                else
                    callback.OnError("Prebuild setup failed");

                Assert.AreEqual(7, preferences["ApplicationIdleTime"]);
                Assert.AreEqual(0, preferences["InteractionMode"]);
                Assert.IsFalse(SessionState.GetBool(activeKey, true));
                Assert.IsFalse(SessionState.GetBool(capturedKey, true));
                Assert.AreEqual(2, refreshes, "Apply and error restoration must use only the owned refresh action.");
            }
            finally
            {
                TestRunnerNoThrottle.RestoreThrottling();
                TestRunnerNoThrottle.LeaseRootForTests = originalLeaseRoot;
                if (System.IO.Directory.Exists(ownedLeaseRoot))
                    System.IO.Directory.Delete(ownedLeaseRoot, true);
                SessionState.SetBool(activeKey, active);
                SessionState.SetBool(capturedKey, captured);
                SessionState.SetBool("TestRunnerNoThrottle_ReleasePending", pending);
                SessionState.SetInt(idleKey, previousIdle);
                SessionState.SetInt(modeKey, previousMode);
                TestRunnerNoThrottle.ReadPreference = read;
                TestRunnerNoThrottle.WritePreference = write;
                TestRunnerNoThrottle.ApplyInteractionPreferences = apply;
            }
        }

        [Test]
        public void Capture_NodeVisitCapCountsEmptyGroupsAndPreservesRootSummary()
        {
            var groups = Enumerable.Range(0, 50001).Select(index => new ResultStub("Empty" + index, "Passed") { IsSuite = true }).ToArray();
            var result = TestRunResult.Create(ResultStub.Suite(groups), Array.Empty<ITestResultAdaptor>());
            Assert.AreEqual("traversal_limit", result.Availability);
            Assert.AreEqual(50001, result.Passed);
            Assert.AreEqual(0, result.Results.Count);
        }

        [Test]
        public void Capture_DepthCapPreservesAuthoritativeRootSummary()
        {
            ITestResultAdaptor root = new ResultStub("Leaf", "Failed");
            for (int depth = 0; depth < 130; depth++)
                root = ResultStub.Suite(root);
            var result = TestRunResult.Create(root, Array.Empty<ITestResultAdaptor>());
            Assert.AreEqual("traversal_limit", result.Availability);
            Assert.AreEqual(1, result.Failed);
            Assert.AreEqual(0, result.Results.Count);
        }

        [Test]
        public void Capture_StoreFactoryFailureKeepsExactRootSummary()
        {
            var result = TestRunResult.Create(
                ResultStub.Suite(new ResultStub("Leaf", "Failed")),
                Array.Empty<ITestResultAdaptor>(),
                () => throw new IOException("synthetic store failure"),
                "1234567890abcdef1234567890abcdef",
                "EditMode"
            );
            Assert.AreEqual("write_failed", result.Availability);
            Assert.AreEqual(1, result.Failed);
            Assert.AreEqual(0, result.Results.Count);
        }

        [Test]
        public void Capture_PortableWindowsPathAdmissionKeepsExactRootSummary()
        {
            if (Path.DirectorySeparatorChar != '\\')
                return;
            string longRoot = Path.Combine(_resultRoot, new string('x', 120));
            var result = TestRunResult.Create(
                ResultStub.Suite(new ResultStub("Leaf", "Failed")),
                Array.Empty<ITestResultAdaptor>(),
                () => new TestJobResultStore(longRoot, TestJobResultStoreTests.SessionId),
                TestJobResultStoreTests.JobId,
                "EditMode"
            );
            Assert.AreEqual("path_limit_exceeded", result.Availability);
            Assert.AreEqual(1, result.Failed);
            Assert.AreEqual(0, result.Results.Count);
        }

        [Test]
        public void RecoveredRunFinished_DoesNotInvokePollingInitializationTimeout()
        {
            var job = AddJob();
            job.StartedUnixMs = 1;
            job.InitTimeoutMs = 1;
            job.TotalTests = null;
            var service = RestoreCallbacks();
            service.RunFinished(ResultStub.Suite(new ResultStub("Fixture.Completed", "Passed")));
            Assert.AreEqual(TestJobStatus.Succeeded, job.Status);
            Assert.IsNull(job.Error);
            Assert.AreEqual(1, job.Result.Passed);
        }

        [Test]
        public void PartialRunFinishedAfterReloadKeepsCheckpointAndExpectedCount()
        {
            var job = AddJob();
            job.TotalTests = 82;
            var service = RestoreCallbacks();
            service.TestFinished(new ResultStub("Fixture.Completed", "Passed"));
            typeof(TestJobManager).GetMethod("BeforeAssemblyReload", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, null);
            service.RunFinished(ResultStub.Suite(new ResultStub("Fixture.Completed", "Passed")));
            Assert.AreEqual(TestJobStatus.Failed, job.Status);
            Assert.AreEqual("interrupted_by_reload", job.CompletionKind);
            Assert.AreEqual("partial", job.ResultAvailability);
            Assert.AreEqual(82, job.TotalTests);
            Assert.AreEqual(1, job.CompletedTests);
            Assert.AreEqual(0, job.RetainedSummary.Failed);
        }

        private TestRunnerService ReloadOwner(TestRunnerService service)
        {
            InvokeManager("BeforeAssemblyReload");
            // Model destruction of the managed domain, not user disposal/retirement of a live run.
            typeof(TestRunnerService).GetField("_activeRunOwner", PrivateStatic).SetValue(null, null);
            service.Dispose();
            ServiceField.SetValue(null, null);
            _jobs.Clear();
            ManagerField("_currentJobId").SetValue(null, null);
            InvokeManager("TryRestoreFromSessionState");
            var resumed = RestoreCallbacks();
            Assert.AreNotSame(service, resumed);
            return resumed;
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CallbackMergeRetainsTruncationInPublicStatusPageAndJson(bool reloadDuringRun)
        {
            var job = AddJob();
            job.TotalTests = 2;
            var service = RestoreCallbacks();
            var first = new ResultStub("Fixture.Fail", "Failed", new string('m', 12001));
            var second = new ResultStub("Fixture.Pass", "Passed");
            service.TestFinished(first);
            if (reloadDuringRun)
                service = ReloadOwner(service);
            service.TestFinished(second);
            service.RunFinished(reloadDuringRun ? ResultStub.Suite(second) : ResultStub.Suite(first, second));

            void CheckRow(JToken row)
            {
                Assert.AreEqual("Fixture.Fail", (string)row["fullName"]);
                Assert.AreEqual(new string('m', 12000), (string)row["message"]);
                CollectionAssert.AreEqual(new[] { "message" }, row["truncated_fields"].Values<string>());
                Assert.AreEqual(12001, (int)row["original_field_bytes"]["message"]);
            }
            void CheckPublicResults()
            {
                var request = new JObject { ["job_id"] = job.JobId, ["includeDetails"] = true };
                var status = JObject.FromObject(MCPForUnity.Editor.Tools.GetTestJob.HandleCommand(request));
                Assert.AreEqual(1, (int)status["data"]["result_truncated_count"]);
                CheckRow(status["data"]["result"]["results"][0]);
                request["page_size"] = 2;
                var page = JObject.FromObject(MCPForUnity.Editor.Tools.GetTestJob.HandleCommand(request));
                CheckRow(page["data"]["result_page"]["items"][0]);
                var export = JObject.FromObject(
                    MCPForUnity.Editor.Tools.ExportTestJob.HandleCommand(new JObject { ["job_id"] = job.JobId, ["format"] = "json" })
                );
                Assert.IsTrue((bool)export["success"], export.ToString());
                var json = JObject.Parse((string)export["data"]["content"]);
                Assert.AreEqual(1, (int)json["truncated_result_count"]);
                CheckRow(json["results"][0]);
            }
            CheckPublicResults();
            _jobs.Clear();
            ManagerField("ResultStoreOverride").SetValue(null, TestJobResultStoreTests.NewStore(_resultRoot));
            InvokeManager("TryRestoreFromSessionState");
            CheckPublicResults();
        }

        [TestCase(false)]
        [TestCase(true)]
        public void FreshOwnerShortTerminalPreservesOriginalRunAndPriorFailure(bool priorFailure)
        {
            var job = AddJob();
            job.TotalTests = 82;
            var service = RestoreCallbacks();
            for (int index = 0; index < 81; index++)
                service.TestFinished(new ResultStub("Fixture.Case" + index, index == 0 && priorFailure ? "Failed" : "Passed"));
            service = ReloadOwner(service);
            var replay = new ResultStub("Fixture.Case80", "Passed");
            service.RunStarted(replay.Test);
            service.TestStarted(replay.Test);
            service.TestFinished(replay);
            service.RunFinished(ResultStub.Suite(replay));

            var restored = _jobs[job.JobId];
            Assert.AreEqual(TestJobStatus.Failed, restored.Status);
            Assert.AreEqual("interrupted_by_reload", restored.CompletionKind);
            Assert.AreEqual(82, restored.TotalTests);
            Assert.AreEqual(81, restored.CompletedTests);
            Assert.AreEqual(priorFailure ? 1 : 0, restored.RetainedSummary.Failed);
            Assert.AreEqual(81, (int)JObject.FromObject(TestJobManager.Page(restored, 100, null, false))["total_count"]);
            Assert.IsFalse(restored.AwaitingReloadResume, "Callbacks resumed; completeness must not depend on this liveness flag.");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void FreshOwnerRemainingOnlyTerminalReconcilesCompleteRun(bool priorFailure)
        {
            var job = AddJob();
            job.TotalTests = 82;
            var service = RestoreCallbacks();
            for (int index = 0; index < 81; index++)
                service.TestFinished(new ResultStub("Fixture.Case" + index, index == 0 && priorFailure ? "Failed" : "Passed"));
            service = ReloadOwner(service);
            var remaining = new ResultStub("Fixture.Case81", "Passed");
            service.RunStarted(remaining.Test);
            service.TestStarted(remaining.Test);
            service.TestFinished(remaining);
            service.RunFinished(ResultStub.Suite(remaining));

            var restored = _jobs[job.JobId];
            Assert.AreEqual(priorFailure ? TestJobStatus.Failed : TestJobStatus.Succeeded, restored.Status);
            Assert.AreEqual("completed", restored.CompletionKind);
            Assert.AreEqual(82, restored.TotalTests);
            Assert.AreEqual(82, restored.CompletedTests);
            Assert.AreEqual(priorFailure ? 1 : 0, restored.RetainedSummary.Failed);
            Assert.AreEqual(82, restored.Result.Results.Count);
        }

        [Test]
        public void FreshOwnerErrorPersistsLeavesObservedAfterCheckpoint()
        {
            var job = AddJob();
            job.TotalTests = 3;
            var service = RestoreCallbacks();
            service.TestFinished(new ResultStub("Fixture.A", "Failed"));
            service = ReloadOwner(service);
            var next = new ResultStub("Fixture.B", "Passed");
            service.RunStarted(next.Test);
            service.TestStarted(next.Test);
            service.TestFinished(next);
            service.OnError("Synthetic native failure");

            var restored = _jobs[job.JobId];
            Assert.AreEqual(TestJobStatus.Failed, restored.Status);
            Assert.AreEqual("interrupted_by_reload", restored.CompletionKind);
            Assert.AreEqual(2, restored.CompletedTests);
            Assert.AreEqual(1, restored.RetainedSummary.Failed);
            var page = JObject.FromObject(TestJobManager.Page(restored, 100, null, false));
            CollectionAssert.AreEquivalent(new[] { "Fixture.A", "Fixture.B" }, page["items"].Select(row => (string)row["fullName"]));
            Assert.AreEqual(0, RetainedResults(service).Count);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void PendingNativeDisposalKeepsInitialCount(bool complete)
        {
            var job = AddJob();
            var service = RestoreCallbacks();
            var a = new ResultStub("Fixture.A", "Passed");
            var b = new ResultStub("Fixture.B", "Passed");
            service.RunStarted(new TestStub("All", true, "suite", "suite") { Children = new[] { a.Test, b.Test } });
            const string guid = "fedcba0987654321fedcba0987654321";
            var snapshot = new JObject
            {
                ["registered"] = new JArray(guid),
                ["active"] = new JArray(guid),
                ["serialized_active"] = new JArray(guid),
                ["global_active"] = true,
            };
            using var control = new NativeTestRunControl(job.JobId, 0, () => 10, () => snapshot, _ => true);
            job.Control = control;
            job.NativeControl = control.State;
            control.BindGuid(guid);
            control.Request("user");
            service.RunFinished(complete ? ResultStub.Suite(a, b) : ResultStub.Suite(a));
            Assert.AreEqual("cancellation_pending", job.CompletionKind);
            control.ObserveFinal(guid);
            snapshot = new JObject
            {
                ["registered"] = new JArray(),
                ["active"] = new JArray(),
                ["serialized_active"] = new JArray(),
                ["global_active"] = false,
            };
            control.NoteEditorUpdate();
            control.TickFromEditorUpdate();
            InvokeManager("TickNativeControls");
            Assert.AreEqual(complete, job.Status == TestJobStatus.Succeeded);
            Assert.AreEqual(complete, job.CompletionKind == "completed");
            Assert.AreNotEqual(TestJobStatus.Running, job.Status);
        }

        [Test]
        public void PendingNativeDisposalDoesNotCountResumedTestsAgain()
        {
            var job = AddJob();
            var service = RestoreCallbacks();
            TestJobManager.OnRunStarted(null);
            var a = new ResultStub("Fixture.A", "Passed");
            var b = new ResultStub("Fixture.B", "Passed");
            service.TestFinished(a);
            service = ReloadOwner(service);
            service.RunStarted(b.Test);
            service.TestFinished(b);
            job = _jobs[job.JobId];
            const string nativeGuid = "fedcba0987654321fedcba0987654321";
            var snapshot = new JObject
            {
                ["registered"] = new JArray(nativeGuid),
                ["active"] = new JArray(nativeGuid),
                ["serialized_active"] = new JArray(nativeGuid),
                ["global_active"] = true,
            };
            using var control = new NativeTestRunControl(job.JobId, 0, () => 10, () => snapshot, _ => true);
            job.Control = control;
            job.NativeControl = control.State;
            control.BindGuid(nativeGuid);
            control.Request("user");
            service.RunFinished(ResultStub.Suite(a, b));
            Assert.AreEqual("cancellation_pending", job.CompletionKind);
            Assert.IsNull(job.ResumedIds);
            Assert.IsNull(job.ResumedCount);
            InvokeManager("BeforeAssemblyReload");
            Assert.AreEqual(2, job.CompletedTests);
            Assert.AreEqual(2, job.TotalTests);
            var factory = NativeTestRunControl.FactoryOverride;
            try
            {
                NativeTestRunControl.DisableForTests = false;
                NativeTestRunControl.FactoryOverride = (id, timeout) => new NativeTestRunControl(id, timeout, () => 10, () => snapshot, _ => true);
                _jobs.Clear();
                InvokeManager("TryRestoreFromSessionState");
                job = _jobs[job.JobId];
            }
            finally
            {
                NativeTestRunControl.FactoryOverride = factory;
                NativeTestRunControl.DisableForTests = true;
            }
            var resumed = job.Control;
            Assert.NotNull(resumed);
            resumed.ObserveFinal(nativeGuid);
            snapshot = new JObject
            {
                ["registered"] = new JArray(),
                ["active"] = new JArray(),
                ["serialized_active"] = new JArray(),
                ["global_active"] = false,
            };
            resumed.NoteEditorUpdate();
            resumed.TickFromEditorUpdate();
            InvokeManager("TickNativeControls");
            Assert.AreEqual("completed", job.CompletionKind);
            _jobs.Clear();
            InvokeManager("TryRestoreFromSessionState");
            Assert.AreEqual(TestJobStatus.Succeeded, _jobs[job.JobId].Status);
            Assert.AreEqual(2, _jobs[job.JobId].TotalTests);
        }

        [Test]
        public void AcceptedCancellationWithoutRunFinishedPreservesResumedLeaves()
        {
            var job = AddJob();
            job.TotalTests = 3;
            var service = RestoreCallbacks();
            service.TestFinished(new ResultStub("Fixture.A", "Passed"));
            service = ReloadOwner(service);
            service.TestFinished(new ResultStub("Fixture.B", "Failed"));
            job = _jobs[job.JobId];
            const string nativeGuid = "fedcba0987654321fedcba0987654321";
            var snapshot = new JObject
            {
                ["registered"] = new JArray(nativeGuid),
                ["active"] = new JArray(nativeGuid),
                ["serialized_active"] = new JArray(nativeGuid),
                ["global_active"] = true,
            };
            using var control = new NativeTestRunControl(job.JobId, 0, () => 10, () => snapshot, _ => true);
            job.Control = control;
            job.NativeControl = control.State;
            control.BindGuid(nativeGuid);
            control.Request("user");
            Assert.IsTrue(control.CancelAccepted);
            control.ObserveFinal(nativeGuid);
            snapshot = new JObject
            {
                ["registered"] = new JArray(),
                ["active"] = new JArray(),
                ["serialized_active"] = new JArray(),
                ["global_active"] = false,
            };
            control.NoteEditorUpdate();
            control.TickFromEditorUpdate();
            Assert.IsTrue(control.Released);
            InvokeManager("TickNativeControls");

            Assert.AreEqual(TestJobStatus.Cancelled, job.Status);
            Assert.AreEqual("cancelled", job.CompletionKind);
            Assert.AreEqual(2, job.CompletedTests);
            Assert.AreEqual(1, job.RetainedSummary.Failed);
            var page = JObject.FromObject(TestJobManager.Page(job, 100, null, false));
            CollectionAssert.AreEquivalent(new[] { "Fixture.A", "Fixture.B" }, page["items"].Select(row => (string)row["fullName"]));
            Assert.AreEqual(0, RetainedResults(service).Count);
            Assert.IsNull(TestJobManager.CurrentJobId);
            Assert.IsFalse(TestRunnerService.HasOwnedNativeRun);
        }

        [Test]
        public void DuplicateDisplayNamesRetainDistinctIdsAndReplayCannotHideFailure()
        {
            var job = AddJob();
            job.TotalTests = 2;
            var service = RestoreCallbacks();
            var failed = new ResultStub("Fixture.SameName", "Failed") { TestId = "first", StableIdentity = "parent/case0" };
            var passed = new ResultStub("Fixture.SameName", "Passed") { TestId = "second", StableIdentity = "parent/case1" };
            var replay = new ResultStub("Fixture.SameName", "Passed") { TestId = "first", StableIdentity = "parent/case0" };
            service.TestFinished(failed);
            service.TestFinished(passed);
            service.TestFinished(replay);
            service.RunFinished(ResultStub.Suite(replay, passed));
            Assert.AreEqual(TestJobStatus.Failed, job.Status);
            Assert.AreEqual(2, job.CompletedTests);
            Assert.AreEqual(2, job.Result.Results.Select(row => row.TestId).Distinct().Count());
            Assert.AreEqual(1, job.RetainedSummary.Failed);
            Assert.AreEqual(1, job.Result.Results.Count(row => row.State == "Failed"));
        }

        [Test]
        public void FreshOwnerChangedNativeIdUsesUniqueStructuralIdentityWithoutHidingFailure()
        {
            var job = AddJob();
            job.TotalTests = 2;
            var service = RestoreCallbacks();
            service.TestFinished(new ResultStub("Fixture.SameName", "Failed") { TestId = "old-first", StableIdentity = "parent/case0" });
            service = ReloadOwner(service);
            var replay = new ResultStub("Fixture.SameName", "Passed") { TestId = "new-first", StableIdentity = "parent/case0" };
            var next = new ResultStub("Fixture.SameName", "Passed") { TestId = "new-second", StableIdentity = "parent/case1" };
            service.RunStarted(next.Test);
            service.TestStarted(next.Test);
            service.TestFinished(replay);
            service.TestFinished(next);
            service.RunFinished(ResultStub.Suite(replay, next));
            var restored = _jobs[job.JobId];
            Assert.AreEqual(TestJobStatus.Failed, restored.Status);
            Assert.AreEqual("completed", restored.CompletionKind);
            Assert.AreEqual(2, restored.CompletedTests);
            Assert.AreEqual(1, restored.RetainedSummary.Failed);
            Assert.AreEqual(2, restored.Result.Results.Count);
        }

        [TestCase(1, "completed")]
        [TestCase(2, "interrupted_by_reload")]
        public void ReplayedSkipIsCountedOnlyAsItsRetainedFailure(int expected, string completion)
        {
            var job = AddJob();
            job.TotalTests = expected;
            var service = RestoreCallbacks();
            service.TestFinished(new ResultStub("Fixture.Replayed", "Failed") { TestId = "old" });
            service = ReloadOwner(service);
            var replay = new ResultStub("Fixture.Replayed", "Skipped") { TestId = "new" };
            service.RunFinished(ResultStub.Suite(replay));

            var restored = _jobs[job.JobId];
            Assert.AreEqual(completion, restored.CompletionKind);
            Assert.AreEqual(TestJobStatus.Failed, restored.Status);
            Assert.AreEqual("Failed", restored.Result.Results.Single().State);
            Assert.AreEqual(1, restored.RetainedSummary.Total);
            Assert.AreEqual(1, restored.RetainedSummary.Failed);
            Assert.AreEqual(0, restored.RetainedSummary.Skipped);
            _jobs.Clear();
            InvokeManager("TryRestoreFromSessionState");
            Assert.AreEqual(0, _jobs[job.JobId].RetainedSummary.Skipped);
        }

        [Test]
        public void DetailLessTerminalSummaryKeepsOutcomesForUnrepresentedLeaves()
        {
            var job = AddJob();
            job.TotalTests = 4;
            var service = RestoreCallbacks();
            service.TestFinished(new ResultStub("Fixture.Prior", "Failed"));
            ReloadOwner(service);
            job = _jobs[job.JobId];
            var terminal = new TestRunResult(new TestRunSummary(4, 1, 0, 2, 0.2, "Passed", 1), Array.Empty<TestRunTestResult>())
            {
                Availability = "quota_exceeded",
            };
            TestJobManager.FinalizeCurrentJobFromRunFinished(terminal);

            Assert.AreEqual("quota_exceeded", job.ResultAvailability);
            Assert.AreEqual(4, job.RetainedSummary.Total);
            Assert.AreEqual(0, job.RetainedSummary.Passed);
            Assert.AreEqual(1, job.RetainedSummary.Failed);
            Assert.AreEqual(2, job.RetainedSummary.Skipped);
            Assert.AreEqual(1, job.RetainedSummary.Inconclusive);
        }

        [Test]
        public void PartiallyDetailedTerminalKeepsRealSkipsAndExcludesTheReplayedSkip()
        {
            var job = AddJob();
            job.TotalTests = 4;
            var service = RestoreCallbacks();
            service.TestFinished(new ResultStub("Fixture.Replayed", "Failed") { TestId = "old" });
            ReloadOwner(service);
            job = _jobs[job.JobId];
            var replay = new ResultStub("Fixture.Replayed", "Skipped") { TestId = "new" };
            var ignored = new ResultStub("Fixture.Ignored", "Skipped:Ignored");
            TestJobManager.FinalizeCurrentJobFromRunFinished(
                new TestRunResult(
                    new TestRunSummary(4, 1, 0, 3, 0.2, "Passed"),
                    new[] { TestRunTestResult.FromAdaptor(replay, job.ReloadGeneration), TestRunTestResult.FromAdaptor(ignored, job.ReloadGeneration) }
                )
            );

            Assert.AreEqual("completed", job.CompletionKind);
            Assert.AreEqual(4, job.RetainedSummary.Total);
            Assert.AreEqual(1, job.RetainedSummary.Passed);
            Assert.AreEqual(1, job.RetainedSummary.Failed);
            Assert.AreEqual(2, job.RetainedSummary.Skipped);
        }

        [Test]
        public void TerminalCaptureLimitPreservesFailureReasonAndCheckpointPages()
        {
            var job = AddJob();
            job.TotalTests = 2;
            var service = RestoreCallbacks();
            service.TestFinished(new ResultStub("Fixture.A", "Failed"));
            var previous = TestJobManager.SnapshotResultsForCapture(job.JobId);
            string generation = (string)job.ResultArtifact["generation"];
            var unavailable = new TestRunResult(new TestRunSummary(2, 2, 0, 0, 0.2, "Passed"), Array.Empty<TestRunTestResult>())
            {
                Availability = "quota_exceeded",
            };
            TestJobManager.FinalizeCurrentJobFromRunFinished(unavailable, previous);
            Assert.AreEqual(TestJobStatus.Failed, job.Status);
            Assert.AreEqual("quota_exceeded", job.ResultAvailability);
            Assert.AreEqual(1, job.RetainedSummary.Failed);
            Assert.AreEqual(generation, (string)job.ResultArtifact["generation"]);
            Assert.AreEqual(1, (int)JObject.FromObject(TestJobManager.Page(job, 100, null, false))["total_count"]);
        }

        [TestCase("json")]
        [TestCase("junit")]
        public void PassingCheckpointCannotExportAfterFinalCaptureFails(string format)
        {
            var job = AddJob();
            job.TotalTests = 2;
            var first = new ResultStub("Fixture.First", "Passed");
            var second = new ResultStub("Fixture.Second", "Failed");
            RestoreCallbacks().TestFinished(first);
            var previous = TestJobManager.SnapshotResultsForCapture(job.JobId);
            var terminal = TestRunResult.Create(
                ResultStub.Suite(first, second),
                Array.Empty<ITestResultAdaptor>(),
                () => throw new InvalidDataException("quota_exceeded"),
                job.JobId,
                job.Mode
            );
            TestJobManager.FinalizeCurrentJobFromRunFinished(terminal, previous);
            void Check()
            {
                Assert.AreEqual(TestJobStatus.Failed, job.Status);
                Assert.AreEqual(1, job.RetainedSummary.Failed);
                var page = JObject.FromObject(TestJobManager.Page(job, 100, null, false));
                Assert.AreEqual(1, (int)page["total_count"]);
                Assert.AreEqual("Passed", (string)page["items"][0]["state"]);
                var args = new JObject { ["job_id"] = job.JobId, ["format"] = format };
                Assert.IsFalse((bool)JObject.FromObject(MCPForUnity.Editor.Tools.ExportTestJob.HandleCommand(args))["success"]);
                Assert.IsNull(job.ResultArtifact["exports"]);
                Assert.IsEmpty(Directory.GetFiles(_resultRoot, "export.*", SearchOption.AllDirectories));
            }
            Assert.AreEqual("quota_exceeded", job.ResultAvailability);
            Check();
            // A legacy row without the capture failure reason still points at the old manifest.
            var history = JObject.Parse(SessionState.GetString(JobsKey, ""));
            ((JObject)history["jobs"][0]).Remove("result_availability");
            SessionState.SetString(JobsKey, history.ToString());
            InvokeManager("TryRestoreFromSessionState");
            job = _jobs[job.JobId];
            Check();
        }

        [TestCase("json")]
        [TestCase("junit")]
        public void TerminalArtifactWithMissingLeafDetailsCannotExport(string format)
        {
            var job = AddJob();
            var summary = new TestRunSummary(2, 2, 0, 0, 0.2, "Passed");
            var first = new TestRunTestResult("First", "Fixture.First", "Passed", 0.1, null, null, null);
            TestJobManager.FinalizeCurrentJobFromRunFinished(new TestRunResult(summary, new[] { first }));
            Assert.AreEqual("available", job.ResultAvailability);
            var args = new JObject { ["job_id"] = job.JobId, ["format"] = format };
            Assert.IsFalse((bool)JObject.FromObject(MCPForUnity.Editor.Tools.ExportTestJob.HandleCommand(args))["success"]);
            Assert.IsNull(job.ResultArtifact["exports"]);
        }

        [Test]
        public void NUnitSetupInconclusiveSurvivesPassingReplayAfterReload()
        {
            var fixture = typeof(TestJobManagerReloadTests);
            var test = new NUnitInternal.TestMethod(new NUnitInternal.MethodWrapper(fixture, nameof(NUnitSetupInconclusiveSurvivesPassingReplayAfterReload)));
            var suite = new NUnitInternal.TestSuite("SetupReplay");
            suite.Add(test);
            var original = test.MakeTestResult();
            original.RecordException(new InconclusiveException("Intentional inconclusive setup."), FailureSite.SetUp);
            Assert.AreEqual("Inconclusive(SetUp)", original.ResultState.ToString());

            var factoryType = typeof(TestRunnerApi).Assembly.GetType("UnityEditor.TestTools.TestRunner.Api.TestAdaptorFactory", true);
            var adapt = factoryType.GetMethod("Create", new[] { typeof(ITestResult) });
            var factory = Activator.CreateInstance(factoryType, true);
            ITestResultAdaptor Adapt(ITestResult result) => (ITestResultAdaptor)adapt.Invoke(factory, new object[] { result });

            var job = AddJob();
            job.TotalTests = 1;
            var service = RestoreCallbacks();
            service.TestFinished(Adapt(original));
            service = ReloadOwner(service);
            job = _jobs[job.JobId];
            Assert.AreEqual(1, job.RetainedSummary.Inconclusive);

            var replay = test.MakeTestResult();
            replay.SetResult(ResultState.Success);
            var root = (NUnitInternal.TestSuiteResult)suite.MakeTestResult();
            root.AddResult(replay);
            service.RunFinished(Adapt(root));

            Assert.AreEqual(TestJobStatus.Inconclusive, job.Status);
            Assert.AreEqual("completed", job.CompletionKind);
            Assert.AreEqual(1, job.RetainedSummary.Total);
            Assert.AreEqual(1, job.RetainedSummary.Inconclusive);
            Assert.Zero(job.RetainedSummary.Passed);
            Assert.AreEqual("Inconclusive(SetUp)", job.Result.Results.Single().State);
        }

        [Test]
        public void SuiteTearDownFailureWithPassingLeafSurvivesCaptureAndHistoryRestore()
        {
            // Use NUnit's own teardown recording and child aggregation without scheduling a
            // nested NUnit run in the Unity test host that owns this fixture's execution context.
            var fixtureType = typeof(TestJobManagerReloadTests);
            var fixture = new NUnitInternal.TestFixture(new NUnitInternal.TypeWrapper(fixtureType));
            var test = new NUnitInternal.TestMethod(
                new NUnitInternal.MethodWrapper(fixtureType, nameof(SuiteTearDownFailureWithPassingLeafSurvivesCaptureAndHistoryRestore))
            );
            fixture.Add(test);
            var suite = new NUnitInternal.TestSuite("Suite");
            suite.Add(fixture);
            var leaf = test.MakeTestResult();
            leaf.SetResult(ResultState.Success);
            var fixtureResult = (NUnitInternal.TestSuiteResult)fixture.MakeTestResult();
            fixtureResult.AddResult(leaf);
            fixtureResult.RecordTearDownException(new InvalidOperationException("Intentional fixture teardown failure."));
            var root = (NUnitInternal.TestSuiteResult)suite.MakeTestResult();
            root.AddResult(fixtureResult);
            Assert.AreEqual("Failed(Child)", root.ResultState.ToString());
            Assert.AreEqual(1, root.PassCount);
            Assert.Zero(root.FailCount);

            var factoryType = typeof(TestRunnerApi).Assembly.GetType("UnityEditor.TestTools.TestRunner.Api.TestAdaptorFactory", true);
            var adapt = factoryType.GetMethod("Create", new[] { typeof(ITestResult) });
            var callback = (ITestResultAdaptor)adapt.Invoke(Activator.CreateInstance(factoryType, true), new object[] { root });
            var job = AddJob();
            RestoreCallbacks().RunFinished(callback);
            Assert.AreEqual(TestJobStatus.Failed, job.Status);
            Assert.AreEqual("failed", (string)job.ResultArtifact["status"]);
            var manifest = TestJobManager.ResultStore.Manifest(job.JobId, job.ResultArtifact);
            Assert.AreEqual("Failed(Child)", (string)manifest["summary"]["resultState"]);
            Assert.AreEqual(1, (int)manifest["summary"]["passed"]);
            Assert.Zero((int)manifest["summary"]["failed"]);
            Assert.AreEqual("Passed", TestJobManager.ResultStore.Results(job.JobId, job.ResultArtifact).Single().State);
            var export = JObject.FromObject(MCPForUnity.Editor.Tools.ExportTestJob.HandleCommand(new JObject { ["job_id"] = job.JobId, ["format"] = "junit" }));
            Assert.IsTrue((bool)export["success"]);
            var xml = new System.Xml.XmlDocument { XmlResolver = null };
            xml.LoadXml((string)export["data"]["content"]);
            Assert.AreEqual("2", xml.DocumentElement.GetAttribute("tests"));
            Assert.AreEqual("0", xml.DocumentElement.GetAttribute("failures"));
            Assert.AreEqual("1", xml.DocumentElement.GetAttribute("errors"));
            Assert.AreEqual(1, xml.SelectNodes("/testsuite/testcase[@name='unity_run_evidence']/error").Count);
            Assert.AreEqual("0", ((System.Xml.XmlElement)xml.SelectSingleNode("//property[@name='unity_summary_failed']")).GetAttribute("value"));

            // An older package could persist this same authoritative summary as succeeded.
            var history = JObject.Parse(SessionState.GetString(JobsKey, ""));
            history["jobs"][0]["status"] = "succeeded";
            history["jobs"][0]["artifact"]["status"] = "succeeded";
            SessionState.SetString(JobsKey, history.ToString());
            InvokeManager("TryRestoreFromSessionState");
            Assert.AreEqual(TestJobStatus.Failed, _jobs[job.JobId].Status);
            Assert.AreEqual("failed", (string)_jobs[job.JobId].ResultArtifact["status"]);
        }

        [TestCase("json", false)]
        [TestCase("junit", false)]
        [TestCase("junit", true)]
        [TestCase("junit", true, true)]
        public void MigratedSuiteFailureInvalidatesGreenExportAndItsByteCursor(string format, bool missingEvidence, bool labeled = false)
        {
            var job = AddJob();
            string output = new string('x', 10000);
            var rows = Enumerable
                .Range(0, 8)
                .Select(i => new TestRunTestResult("Pass" + i, "Suite.Pass" + i, labeled ? "Passed(SetUp)" : "Passed", 0, null, null, output))
                .ToArray();
            TestJobManager.FinalizeCurrentJobFromRunFinished(
                new TestRunResult(new TestRunSummary(8, 8, 0, 0, 0, missingEvidence ? "Passed" : "Failed(Child)"), rows)
            );
            var descriptor = job.ResultArtifact;
            var store = TestJobManager.ResultStore;
            string padding = string.Concat(rows.Select(r => r.Output));
            string green =
                format == "json"
                    ? new JObject
                    {
                        ["status"] = "succeeded",
                        ["summary"] = JObject.FromObject(job.RetainedSummary.ToSerializable()),
                        ["output"] = padding,
                    }.ToString()
                    : "<testsuite tests='8' errors='0' failures='0'><system-out>" + padding + "</system-out></testsuite>";
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(green);
            string oldDigest = TestJobResultStore.Hash(bytes);
            string path = store.ExportPath(job.JobId, descriptor, labeled ? "v3.junit" : format);
            File.WriteAllBytes(path, bytes);
            descriptor["exports"] = new JObject
            {
                [format] = new JObject
                {
                    ["sha256"] = oldDigest,
                    ["source_sha256"] = descriptor["sha256"],
                    ["total_bytes"] = bytes.Length,
                },
            };
            if (labeled)
                descriptor["exports"][format]["revision"] = 3;
            job.Status = missingEvidence ? TestJobStatus.Inconclusive : TestJobStatus.Succeeded;
            job.OmittedFailurePreviews = missingEvidence ? 1 : 0;
            descriptor["status"] = missingEvidence ? "inconclusive" : "succeeded";
            InvokeManager("PersistToSessionState", true);
            InvokeManager("TryRestoreFromSessionState");
            string oldCursor = job.JobId + ":" + (string)descriptor["generation"] + ":" + format + (labeled ? ":v3:" : ":") + "65536";
            JObject Export(string cursor = null)
            {
                var args = new JObject { ["job_id"] = job.JobId, ["format"] = format };
                if (cursor != null)
                    args["cursor"] = cursor;
                return JObject.FromObject(MCPForUnity.Editor.Tools.ExportTestJob.HandleCommand(args));
            }
            Assert.IsFalse((bool)Export(oldCursor)["success"]);
            Assert.IsTrue(File.Exists(path), "Reject a stale cursor before changing the cache.");
            JObject first = Export();
            Assert.IsTrue((bool)first["success"]);
            Assert.IsTrue((bool)first["data"]["has_more"]);
            string next = (string)first["data"]["next_cursor"];
            Assert.AreNotEqual(oldCursor, next);
            Assert.AreNotEqual(oldDigest, (string)first["data"]["sha256"]);
            Assert.IsTrue((bool)Export(next)["success"]);
            Assert.IsFalse((bool)Export(oldCursor)["success"]);
            // Only the persisted receipt may authorize the next chunk after a reload.
            ManagerField("ResultStoreOverride").SetValue(null, TestJobResultStoreTests.NewStore(_resultRoot));
            InvokeManager("TryRestoreFromSessionState");
            JObject second = Export(next);
            Assert.IsTrue((bool)second["success"]);
            Assert.IsFalse((bool)second["data"]["has_more"]);
            Assert.AreEqual((string)first["data"]["sha256"], (string)second["data"]["sha256"]);
            string content = (string)first["data"]["content"] + (string)second["data"]["content"];
            Assert.AreEqual((string)first["data"]["sha256"], TestJobResultStore.Hash(System.Text.Encoding.UTF8.GetBytes(content)));
            if (format == "json")
            {
                var document = JObject.Parse(content);
                Assert.AreEqual("failed", (string)document["status"]);
                Assert.AreEqual(8, (int)document["summary"]["passed"]);
                Assert.Zero((int)document["summary"]["failed"]);
            }
            else
            {
                var document = new System.Xml.XmlDocument { XmlResolver = null };
                document.LoadXml(content);
                Assert.AreEqual("9", document.DocumentElement.GetAttribute("tests"));
                Assert.AreEqual("1", document.DocumentElement.GetAttribute("errors"));
                Assert.NotNull(document.SelectSingleNode("//testcase[@name='unity_run_evidence']/error"));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void InconclusiveLeavesSurviveCaptureAndHistoryRestore(bool reloadBetweenLeaves)
        {
            var job = AddJob();
            job.TotalTests = 2;
            var service = RestoreCallbacks();
            var inconclusive = new ResultStub("Fixture.Unresolved", "Inconclusive");
            var passed = new ResultStub("Fixture.Passed", "Passed");
            if (reloadBetweenLeaves)
            {
                service.TestFinished(inconclusive);
                service = ReloadOwner(service);
                Assert.AreEqual(1, _jobs[job.JobId].RetainedSummary.Inconclusive);
            }
            service.RunStarted(passed.Test);
            if (reloadBetweenLeaves)
                service.TestFinished(passed);
            // Without a checkpoint the final suite is the only source of the counts.
            var leaves = reloadBetweenLeaves ? new[] { passed } : new[] { inconclusive, passed };
            // UTF can report a Passed parent even though one child was inconclusive.
            service.RunFinished(new ResultStub("Suite", "Passed", null, leaves));

            InvokeManager("TryRestoreFromSessionState");
            var restored = _jobs[job.JobId];
            Assert.AreEqual(TestJobStatus.Inconclusive, restored.Status);
            Assert.AreEqual("completed", restored.CompletionKind);
            var result = JObject.FromObject(TestJobManager.ToSerializable(restored, true, false));
            Assert.AreEqual(2, (int)result["result"]["summary"]["total"]);
            Assert.AreEqual(1, (int)result["result"]["summary"]["passed"]);
            Assert.AreEqual(1, (int)result["result"]["summary"]["inconclusive"]);
            Assert.AreEqual(0, (int)result["result"]["summary"]["failed"]);
        }

        [Test]
        public void LegacyRowsWithoutIdentityRemainReadableAndAreNeverCollapsedByName()
        {
            var job = AddJob();
            var summary = new TestRunSummary(2, 1, 1, 0, 0.2, "Partial");
            var legacy = new TestRunResult(
                summary,
                new[]
                {
                    new TestRunTestResult("same", "Fixture.SameName", "Failed", 0.1, "failure", null, null),
                    new TestRunTestResult("same", "Fixture.SameName", "Passed", 0.1, null, null, null),
                }
            );
            job.RetainedSummary = summary;
            job.ResultArtifact = TestJobManager.ResultStore.Save(job.JobId, job.Mode, legacy, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var rows = TestJobManager.ResultStore.Results(job.JobId, job.ResultArtifact).ToArray();
            Assert.AreEqual(2, rows.Length);
            Assert.IsTrue(rows.All(row => row.TestId == null));
            var service = RestoreCallbacks();
            service.TestFinished(new ResultStub("Fixture.SameName", "Passed") { TestId = "new", StableIdentity = "parent/new" });
            service.OnError("Synthetic stop");
            Assert.AreEqual(3, job.RetainedSummary.Total);
            Assert.AreEqual(1, job.RetainedSummary.Failed);
            Assert.AreEqual(3, (int)JObject.FromObject(TestJobManager.Page(job, 100, null, false))["total_count"]);
        }

        [TestCase("progress", "inconclusive")]
        [TestCase("extra_row", "inconclusive")]
        [TestCase("nonpassing_row", "inconclusive")]
        [TestCase("all_passed", "succeeded")]
        [TestCase("skipped_extra", "inconclusive")]
        [TestCase("skipped_only", "succeeded")]
        public void RestoredLegacyPassedSummaryChecksProgressAndRetainedArtifact(string evidence, string expected)
        {
            var job = AddJob();
            ManagerField("_currentJobId").SetValue(null, null);
            int skipped = evidence.StartsWith("skipped", StringComparison.Ordinal) ? 1 : 0;
            job.CompletedTests = 1 + skipped;
            job.TotalTests = evidence == "progress" ? 2 : job.CompletedTests;
            job.Status = TestJobStatus.Succeeded;
            job.CompletionKind = "completed";
            job.RetainedSummary = new TestRunSummary(1 + skipped, 1, 0, skipped, 0.1, "Passed");
            if (evidence != "progress")
            {
                var rows = new List<TestRunTestResult>();
                if (evidence != "nonpassing_row")
                    rows.Add(new TestRunTestResult("A", "Fixture.A", "Passed", 0.1, null, null, null));
                if (skipped > 0)
                    rows.Add(new TestRunTestResult("C", "Fixture.C", "Skipped", 0, null, null, null));
                if (evidence != "all_passed" && evidence != "skipped_only")
                    rows.Add(new TestRunTestResult("B", "Fixture.B", "Inconclusive", 0, null, null, null));
                var store = TestJobManager.ResultStore;
                var result = new TestRunResult(job.RetainedSummary, rows);
                var artifact = store.Save(job.JobId, job.Mode, result, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                string path = Path.Combine(store.DirectoryFor(job.JobId, (string)artifact["generation"]), "manifest.json");
                var manifest = JObject.Parse(File.ReadAllText(path));
                ((JObject)manifest["summary"]).Remove("inconclusive");
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(manifest.ToString(Newtonsoft.Json.Formatting.None));
                File.WriteAllBytes(path, bytes);
                artifact["sha256"] = TestJobResultStore.Hash(bytes);
                job.ResultArtifact = artifact;
                job.ResultAvailability = "available";
            }
            InvokeManager("PersistToSessionState", true);
            var history = JObject.Parse(SessionState.GetString(JobsKey, ""));
            ((JObject)history["jobs"][0]["summary"]).GetValue("inconclusive", StringComparison.OrdinalIgnoreCase).Parent.Remove();
            SessionState.SetString(JobsKey, history.ToString());
            _jobs.Clear();
            InvokeManager("TryRestoreFromSessionState");
            var status = JObject.FromObject(TestJobManager.ToSerializable(_jobs[job.JobId], false, false));
            Assert.AreEqual(expected, (string)status["status"]);
            Assert.AreEqual(1, (int)status["result"]["summary"]["passed"]);
        }

        [TestCase("quota_exceeded", false, "inconclusive")]
        [TestCase("write_failed", false, "inconclusive")]
        [TestCase("write_failed", true, "succeeded")]
        public void RestoredIncompleteCaptureDoesNotUpgradeMissingLegacyCounts(string availability, bool currentSummary, string expected)
        {
            var job = AddJob();
            ManagerField("_currentJobId").SetValue(null, null);
            job.Status = TestJobStatus.Succeeded;
            job.CompletionKind = "completed";
            job.TotalTests = job.CompletedTests = 2;
            job.RetainedSummary = new TestRunSummary(2, 2, 0, 0, 0.2, "Passed", 0);
            var retained = new TestRunResult(job.RetainedSummary, new[] { new TestRunTestResult("A", "A", "Passed", 0.1, null, null, null) });
            job.ResultArtifact = TestJobManager.ResultStore.Save(job.JobId, job.Mode, retained, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            job.ResultAvailability = availability;
            InvokeManager("PersistToSessionState", true);
            if (!currentSummary)
            {
                var history = JObject.Parse(SessionState.GetString(JobsKey, ""));
                ((JObject)history["jobs"][0]["summary"]).GetValue("inconclusive", StringComparison.OrdinalIgnoreCase).Parent.Remove();
                SessionState.SetString(JobsKey, history.ToString());
            }
            _jobs.Clear();
            InvokeManager("TryRestoreFromSessionState");
            var status = JObject.FromObject(TestJobManager.ToSerializable(_jobs[job.JobId], false, false));
            Assert.AreEqual(expected, (string)status["status"]);
            Assert.AreEqual(availability, (string)status["result_availability"]);
            Assert.AreEqual(currentSummary ? 0 : (int?)null, (int?)status["result"]["summary"]["inconclusive"]);
            InvokeManager("PersistToSessionState", true);
            var saved = (JObject)JObject.Parse(SessionState.GetString(JobsKey, ""))["jobs"][0]["summary"];
            Assert.AreEqual(currentSummary, saved.GetValue("inconclusive", StringComparison.OrdinalIgnoreCase) != null);
        }

        private sealed class ResultStub : ITestResultAdaptor
        {
            private readonly ITestResultAdaptor[] _children;
            private readonly string _name;

            public ResultStub(string name, string state, string message = null, params ITestResultAdaptor[] children)
            {
                _name = FullName = name;
                TestId = StableIdentity = name;
                ResultState = state;
                Message = message;
                _children = children;
            }

            public static ResultStub Suite(params ITestResultAdaptor[] children) =>
                new ResultStub("Suite", children.Any(child => child.ResultState == "Failed") ? "Failed" : "Passed", null, children);

            public bool IsSuite { get; set; }
            public string TestId { get; set; }
            public string StableIdentity { get; set; }
            public bool ThrowOnUniqueName { get; set; }
            public bool ThrowOnId { get; set; }
            public ITestAdaptor Test =>
                new TestStub(FullName, IsSuite || HasChildren, TestId, StableIdentity) { ThrowOnUniqueName = ThrowOnUniqueName, ThrowOnId = ThrowOnId };
            public int NameReads { get; private set; }
            public string Name
            {
                get
                {
                    NameReads++;
                    return _name;
                }
            }
            public string FullName { get; }
            public string ResultState { get; }
            public TestStatus TestStatus =>
                ResultState == "Passed" ? TestStatus.Passed
                : ResultState == "Skipped" ? TestStatus.Skipped
                : TestStatus.Failed;
            public double Duration => 0.1;
            public DateTime StartTime => DateTime.UtcNow;
            public DateTime EndTime => DateTime.UtcNow;
            public string Message { get; }
            public string StackTrace => "Fixture.cs:12";
            public int AssertCount => 1;
            internal string SummaryOnlySecond { get; set; }
            public int FailCount =>
                SummaryOnlySecond == "Failed" ? 1
                : HasChildren ? _children.Sum(c => c.FailCount)
                : ResultState == "Failed" ? 1
                : 0;
            public int PassCount =>
                SummaryOnlySecond == "Passed" ? 2
                : HasChildren ? _children.Sum(c => c.PassCount)
                : ResultState == "Passed" ? 1
                : 0;
            public int SkipCount =>
                SummaryOnlySecond == "Skipped" ? 1
                : HasChildren ? _children.Sum(c => c.SkipCount)
                : ResultState == "Skipped" ? 1
                : 0;
            public int InconclusiveCount =>
                SummaryOnlySecond == "Inconclusive" ? 1
                : HasChildren ? _children.Sum(c => c.InconclusiveCount)
                : ResultState == "Inconclusive" ? 1
                : 0;
            public bool HasChildren => _children.Length > 0;
            public IEnumerable<ITestResultAdaptor> Children => _children;
            public string Output => "test output";

            public TNode ToXml() => new TNode("test-case");
        }

        private sealed class TestStub : ITestAdaptor
        {
            public TestStub(string name, bool isSuite, string id, string uniqueName)
            {
                Name = name;
                IsSuite = isSuite;
                _id = id;
                _uniqueName = uniqueName;
            }

            private readonly string _id;
            public bool ThrowOnId { get; set; }
            public string Id => ThrowOnId ? throw new InvalidOperationException("No test id.") : _id;
            public string Name { get; }
            public string FullName => Name;
            public int TestCaseCount => IsSuite ? 0 : 1;
            public Action Visit { get; set; }
            public bool HasChildren
            {
                get
                {
                    Visit?.Invoke();
                    return Children?.Any() ?? false;
                }
            }
            public bool IsSuite { get; }
            public IEnumerable<ITestAdaptor> Children { get; set; } = Array.Empty<ITestAdaptor>();
            public ITestAdaptor Parent => null;
            public int TestCaseTimeout => 0;
            public ITypeInfo TypeInfo => null;
            public IMethodInfo Method => null;
            public object[] Arguments => Array.Empty<object>();
            public string[] Categories => Array.Empty<string>();
            public bool IsTestAssembly => false;
            public RunState RunState => RunState.Runnable;
            public string Description => null;
            public string SkipReason => null;
            public string ParentId => null;
            public string ParentFullName => null;
            private readonly string _uniqueName;
            public bool ThrowOnUniqueName { get; set; }
            public string UniqueName => ThrowOnUniqueName ? throw new InvalidOperationException("No structural alias.") : _uniqueName;
            public string ParentUniqueName => null;
            public int ChildIndex => 0;
            public TestMode TestMode => TestMode.EditMode;
        }
    }
}

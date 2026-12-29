using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using MCPForUnity.Editor.Services;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;

namespace MCPForUnityTests.Editor.Services
{
    /// <summary>Pure injected native snapshots and backed-up SessionState; never starts a native run.</summary>
    public class TestJobCancellationTests
    {
        private const string Job = "1234567890abcdef1234567890abcdef";
        private const string Guid = "fedcba0987654321fedcba0987654321";
        private static readonly BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        private double now;
        private JObject snapshot;
        private int calls;
        private bool accepted;
        private string requestedGuid;
        private object control;

        private static JObject Native(bool running) =>
            new JObject
            {
                ["registered"] = running ? new JArray(Guid) : new JArray(),
                ["active"] = running ? new JArray(Guid) : new JArray(),
                ["serialized_active"] = running ? new JArray(Guid) : new JArray(),
                ["global_active"] = running,
            };

        private object Create(double timeout = 0)
        {
            Type type = typeof(TestJobManager).Assembly.GetType("MCPForUnity.Editor.Services.NativeTestRunControl");
            Assert.NotNull(type, "A native GUID completion observer must exist; caller retirement is not native termination.");
            snapshot = Native(true);
            accepted = true;
            calls = 0;
            now = 10;
            return control = Activator.CreateInstance(
                type,
                Members,
                null,
                new object[]
                {
                    Job,
                    timeout,
                    new Func<double>(() => now),
                    new Func<JObject>(() => snapshot),
                    new Func<string, bool>(id =>
                    {
                        calls++;
                        requestedGuid = id;
                        return accepted;
                    }),
                },
                null
            );
        }

        private object Call(string method, params object[] args)
        {
            try
            {
                return control.GetType().GetMethod(method, Members).Invoke(control, args);
            }
            catch (TargetInvocationException error)
            {
                throw error.InnerException;
            }
        }

        private JObject State => (JObject)control.GetType().GetProperty("State", Members).GetValue(control);
        private bool Released => (bool)control.GetType().GetProperty("Released", Members).GetValue(control);

        [Test]
        public void StackFalseAndEarlyUnregisterCannotReleaseBeforeDisposeWitnessAndLaterIdle()
        {
            Create();
            Call("BindGuid", Guid);
            Call("Request", "user");
            snapshot["is_running_stack"] = false;
            Call("Tick");
            Assert.IsFalse(Released, "Empty task stack precedes StopRun.");
            snapshot = Native(false);
            Call("Tick");
            Assert.IsFalse(Released, "Unregister precedes task Dispose and final progress.");
            Call("ObserveFinal", Guid);
            Assert.IsFalse(Released, "A final event cannot reentrantly admit another run.");
            Call("Tick");
            Assert.IsFalse(Released, "A direct status tick cannot release native ownership.");
            Call("NoteEditorUpdate");
            Call("TickFromEditorUpdate");
            Assert.IsTrue(Released);
            Assert.AreEqual(1, calls);
        }

        [Test]
        public void CachedDiagnosticsDistinguishIdleNativeSnapshotFromDeferredCleanupTurn()
        {
            Create();
            Action deferred = null;
            control.GetType().GetField("defer", Members).SetValue(control, new Action<Action>(action => deferred = action));
            Call("BindGuid", Guid);
            Call("NoteEditorUpdate");
            Call("ObserveFinal", Guid);
            snapshot = Native(false);
            now = 11;
            Call("NoteEditorUpdate");
            Call("Tick");
            var diagnostics = (JObject)Call("Diagnostics");
            Assert.IsFalse(Released, "An idle snapshot and elapsed update do not replace the deferred turn witness.");
            Assert.AreEqual(1, (int)diagnostics["editor_updates_since_final"]);
            Assert.AreEqual(0, (int)diagnostics["registered_count"]);
            Assert.AreEqual(0, (int)diagnostics["active_count"]);
            Assert.AreEqual(0, (int)diagnostics["serialized_active_count"]);
            Assert.IsFalse((bool)diagnostics["global_active"]);
            Assert.IsFalse((bool)diagnostics["deferred_turn_seen"]);
            Assert.NotNull(deferred);
            deferred();
            Call("Tick");
            Assert.IsFalse(Released, "A deferred witness alone cannot turn a direct poll into cleanup completion.");
            Call("NoteEditorUpdate");
            Call("TickFromEditorUpdate");
            Assert.IsTrue(Released);
        }

        [Test]
        public void RestoredFinalWitnessNeedsALaterMonitorUpdateAndIdleSnapshot()
        {
            Create();
            Call("BindGuid", Guid);
            Call("ObserveFinal", Guid);
            var saved = (JObject)State.DeepClone();
            var oldFactory = NativeTestRunControl.FactoryOverride;
            try
            {
                NativeTestRunControl.FactoryOverride = (id, timeout) => new NativeTestRunControl(id, timeout, () => 11, () => Native(false), _ => true);
                using var restored = NativeTestRunControl.Restore(Job, saved);
                Assert.NotNull(restored);
                restored.Tick();
                Assert.IsFalse(restored.Released, "A restored final callback cannot make a direct poll release native ownership.");
                restored.NoteEditorUpdate();
                restored.TickFromEditorUpdate();
                Assert.IsTrue(restored.Released);
                Assert.IsTrue((bool)restored.Diagnostics()["restored_after_reload"]);
            }
            finally
            {
                NativeTestRunControl.FactoryOverride = oldFactory;
            }
        }

        [Test]
        public void MissingOrForeignFinalEventNeverInventsTermination()
        {
            Create();
            Call("BindGuid", Guid);
            Call("Request", "user");
            snapshot = Native(false);
            Call("ObserveFinal", "foreign");
            Call("Tick");
            Call("Tick");
            Assert.IsFalse(Released);
            Assert.AreEqual("unknown", (string)State["termination"]);
            Assert.AreEqual("recoverable", ((NativeTestRunControl)control).RecoveryDetails().Mode);
            Assert.AreEqual("test_final_witness_pending", ((NativeTestRunControl)control).RecoveryDetails().Reason);
        }

        [Test]
        public void RepeatedCancellationTargetsOnlyCapturedGuidOnce()
        {
            Create();
            Call("BindGuid", Guid);
            Call("Request", "user");
            Call("Request", "user");
            Assert.AreEqual(Guid, requestedGuid);
            Assert.AreEqual(1, calls);
            Assert.IsFalse(Released);
            Assert.AreEqual("accepted", (string)State["request_state"]);
        }

        [Test]
        public void FalseCancellationReceiptIsNotNativeIdle()
        {
            Create();
            accepted = false;
            Call("BindGuid", Guid);
            Call("Request", "user");
            Call("Tick");
            Assert.IsFalse(Released);
            Assert.AreEqual("not_accepted_or_already_pending", (string)State["request_state"]);
        }

        [Test]
        public void WaitingDeadlineStopsBeforeExecuteWithoutNativeCancel()
        {
            Create(100);
            now = 10.101;
            Call("Tick");
            Assert.IsTrue(Released);
            Assert.AreEqual(0, calls);
            Assert.AreEqual("not_started", (string)State["termination"]);
            Assert.AreEqual("deadline", (string)State["reason"]);
        }

        [Test]
        public void RunningDeadlineUsesSameGuidAndDoesNotResetOnPoll()
        {
            Create(100);
            Call("BindGuid", Guid);
            now = 10.050;
            Call("Tick");
            Assert.AreEqual(0, calls);
            now = 10.101;
            Call("Tick");
            Call("Tick");
            Assert.AreEqual(1, calls);
            Assert.IsFalse(Released);
            Assert.AreEqual("deadline", (string)State["reason"]);
        }

        [Test]
        public void ForeignRegisteredRunnerRejectsUntaggedCallbackOwnership()
        {
            Create();
            Call("BindGuid", Guid);
            ((JArray)snapshot["registered"]).Add("foreign");
            Assert.IsFalse((bool)Call("AcceptsCallback"));
            snapshot = Native(true);
            Assert.IsFalse((bool)Call("AcceptsCallback"), "Ambiguous attribution remains unavailable.");
        }

        [TestCase("1.4.6")]
        [TestCase("1.6.0")]
        [TestCase("2.0.0-preview.1")]
        [TestCase(null)]
        public void RetainedGuidAndDeadlineDoNotDependOnFrameworkVersionMetadata(string version)
        {
            Create();
            Call("BindGuid", Guid);
            State["framework"] = version == null ? JValue.CreateNull() : new JValue(version);
            Assert.IsTrue(NativeTestRunControl.ValidState(State, Job));
            var previous = NativeTestRunControl.FactoryOverride;
            try
            {
                NativeTestRunControl.FactoryOverride = (id, timeout) =>
                    new NativeTestRunControl(id, timeout, () => now, () => snapshot, idToCancel => idToCancel == Guid);
                using var restored = NativeTestRunControl.Restore(Job, State);
                Assert.AreEqual(Guid, restored.NativeGuid);
                restored.Request("user");
                Assert.IsTrue(restored.CancelAccepted);
            }
            finally
            {
                NativeTestRunControl.FactoryOverride = previous;
            }
        }

        [Test]
        public void MissingOwnershipEvidenceCannotCancelPersistedGuid()
        {
            Create(100);
            Call("BindGuid", Guid);
            State["observation_lost"] = true;
            now += 1;
            Call("Tick");
            Assert.AreEqual(0, calls);
            Assert.AreEqual("unknown", (string)State["request_state"]);
            Assert.IsFalse(Released);
        }

        private sealed class Progress
        {
            public string RunGuid = Guid;
            public bool HasFinished = true;
        }

        private sealed class Row
        {
            public string guid = Guid;
            public bool isRunning = true;
        }

        private sealed class Runner
        {
            public Row GetData() => new Row();
        }

        private sealed class Holder
        {
            public List<Row> TestRuns = new List<Row> { new Row() };

            public Runner[] GetAllRunners() => new[] { new Runner() };
        }

        private sealed class IncompatibleEmptyHolder
        {
            public List<Row> TestRuns = new List<Row>();

            public object[] GetAllRunners() => Array.Empty<object>();
        }

#if UNITY_7000_0_OR_NEWER
        [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
        private sealed class RunnerApi
        {
            internal static object m_testJobDataHolder { get; set; }
            internal static readonly UnityEngine.Events.UnityEvent<Progress> runProgressChanged = new UnityEngine.Events.UnityEvent<Progress>();

            internal static bool IsRunActive() => true;

            public string Execute(ExecutionSettings _) => throw new AssertionException("Probing must never execute tests.");

            public static bool CancelTestRun(string _) => throw new AssertionException("Probing must never cancel tests.");
        }

        [Test]
        public void NativeCallbackAndEditorTickObserveFreshRowsWithoutJsonGraphs()
        {
            RunnerApi.m_testJobDataHolder = new Holder();
            try
            {
                using var binding = new NativeTestRunControl.Binding(typeof(RunnerApi));
                using var owner = new NativeTestRunControl(Job, 0, () => 10, binding.Snapshot, binding.Cancel);
                owner.BindGuid(Guid);
                const int pairs = 64;
                int acceptedCount = 0;
                void Sample()
                {
                    for (int i = 0; i < pairs; i++)
                    {
                        if (owner.AcceptsCallback())
                            acceptedCount++;
                        owner.TickFromEditorUpdate();
                    }
                }
                Sample();
                int allocations = ManagedAllocation.Count(Sample);
                var timer = System.Diagnostics.Stopwatch.StartNew();
                for (int i = 0; i < 20; i++)
                    Sample();
                timer.Stop();
                UnityEngine.Debug.Log(
                    $"Native test monitor: {allocations} allocations for {pairs} callback/tick pairs, {timer.Elapsed.TotalMilliseconds:F2} ms for {20 * pairs} pairs."
                );
                Assert.AreEqual(22 * pairs, acceptedCount);
                var changed = new Holder();
                changed.TestRuns[0].guid = Job;
                RunnerApi.m_testJobDataHolder = changed;
                Assert.IsFalse(owner.AcceptsCallback(), "A replacement holder must be observed on the very next callback.");
                Assert.IsTrue((bool)owner.State["ambiguous"]);
                Assert.Less(allocations, 64 * pairs, "Repeated native reads must not build JSON arrays and objects.");
            }
            finally
            {
                RunnerApi.m_testJobDataHolder = null;
            }
        }

        [Test]
        public void BindingChecksRowContractsEvenWhenNoRunnersAreRegistered()
        {
            try
            {
                RunnerApi.m_testJobDataHolder = new IncompatibleEmptyHolder();
                Assert.Throws<NotSupportedException>(() => new NativeTestRunControl.Binding(typeof(RunnerApi)));
                RunnerApi.m_testJobDataHolder = new Holder();
                using var binding = new NativeTestRunControl.Binding(typeof(RunnerApi));
                Assert.IsTrue(binding.Snapshot().Coherent(Guid));
                string witness = null;
                binding.Subscribe(id => witness = id);
                RunnerApi.runProgressChanged.Invoke(new Progress { HasFinished = false });
                Assert.IsNull(witness);
                RunnerApi.runProgressChanged.Invoke(new Progress());
                Assert.AreEqual(Guid, witness);
                binding.Dispose();
                witness = null;
                RunnerApi.runProgressChanged.Invoke(new Progress());
                Assert.IsNull(witness);
            }
            finally
            {
                RunnerApi.m_testJobDataHolder = null;
            }
        }

        [Test]
        public void ReleasedLegacyReceiptSurvivesLossOfTheInstalledObserver()
        {
            Create();
            Call("BindGuid", Guid);
            Call("ObserveFinal", Guid);
            snapshot = Native(false);
            Call("NoteEditorUpdate");
            Call("TickFromEditorUpdate");
            State["framework"] = "1.6.0";
            bool previous = NativeTestRunControl.DisableForTests;
            try
            {
                NativeTestRunControl.DisableForTests = true;
                using var restored = NativeTestRunControl.Restore(Job, State);
                Assert.IsTrue(restored.Released);
                Assert.AreEqual("confirmed", (string)restored.State["termination"]);
                Assert.IsTrue(NativeTestRunControl.ValidState(restored.State, Job));
                Assert.IsFalse(restored.CanRequest);
            }
            finally
            {
                NativeTestRunControl.DisableForTests = previous;
            }
        }

        [TestCase(-1)]
        [TestCase(0)]
        [TestCase(86400001)]
        [TestCase("not-a-number")]
        public void InvalidOptInDeadlineRejectsBeforeStartingAnyService(object timeout)
        {
            Type manager = typeof(TestJobManager);
            var jobs = (Dictionary<string, TestJob>)manager.GetField("Jobs", Members).GetValue(null);
            var backup = new Dictionary<string, TestJob>(jobs);
            object current = manager.GetField("_currentJobId", Members).GetValue(null);
            object service = typeof(MCPServiceLocator).GetField("_testRunnerService", Members).GetValue(null);
            string saved = SessionState.GetString("MCPForUnity.TestJobsV1", ""),
                savedCurrent = SessionState.GetString("MCPForUnity.CurrentTestJobIdV1", "");
            var fake = new PendingTests();
            try
            {
                jobs.Clear();
                manager.GetField("_currentJobId", Members).SetValue(null, null);
                typeof(MCPServiceLocator).GetField("_testRunnerService", Members).SetValue(null, fake);
                JObject response = JObject.FromObject(
                    MCPForUnity
                        .Editor.Tools.RunTests.HandleCommand(new JObject { ["mode"] = "EditMode", ["runTimeoutMs"] = JToken.FromObject(timeout) })
                        .GetAwaiter()
                        .GetResult()
                );
                Assert.AreEqual(0, fake.Calls, "Invalid deadline must not start even a fake native execution.");
                Assert.IsFalse((bool)response["success"]);
                Assert.IsEmpty(jobs);
            }
            finally
            {
                typeof(MCPServiceLocator).GetField("_testRunnerService", Members).SetValue(null, service);
                manager.GetField("_currentJobId", Members).SetValue(null, current);
                jobs.Clear();
                foreach (var item in backup)
                    jobs.Add(item.Key, item.Value);
                SessionState.SetString("MCPForUnity.TestJobsV1", saved);
                SessionState.SetString("MCPForUnity.CurrentTestJobIdV1", savedCurrent);
            }
        }

        [Test]
        public void InstalledBindingUsesGuidCancellationAndARealFinalProgressListener()
        {
            string version = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(TestRunnerApi).Assembly)?.version;
            bool disabled = NativeTestRunControl.DisableForTests;
            var factory = NativeTestRunControl.FactoryOverride;
            const string key = "MCPForUnity.NativeTestControlSessionV1";
            string session = SessionState.GetString(key, "");
            bool hadSession = !string.IsNullOrEmpty(session);
            try
            {
                NativeTestRunControl.DisableForTests = false;
                NativeTestRunControl.FactoryOverride = null;
                var api = typeof(TestRunnerApi);
                var field = api.GetField("runProgressChanged", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (!NativeTestRunControl.Available)
                {
                    Assert.IsNull(NativeTestRunControl.Create(Job, 0));
                    return;
                }
                Assert.NotNull(field);
                Assert.AreEqual(typeof(bool), api.GetMethod("CancelTestRun", new[] { typeof(string) })?.ReturnType);
                object original = field.GetValue(null);
                NativeTestRunControl actual = NativeTestRunControl.Create(Job, 0);
                using (actual)
                {
                    Assert.NotNull(actual);
                    Assert.AreEqual(version, (string)actual.State["framework"]);
                    actual.BindGuid(Guid);
                    object binding = typeof(NativeTestRunControl).GetField("binding", Members).GetValue(actual);
                    object bridge = binding.GetType().GetField("bridge", Members).GetValue(binding);
                    var progressType = typeof(TestRunnerApi).Assembly.GetType("UnityEditor.TestTools.TestRunner.Api.TestRunProgress");
                    object progress = Activator.CreateInstance(progressType, true);
                    progressType.GetField("RunGuid").SetValue(progress, Guid);
                    progressType.GetField("HasFinished").SetValue(progress, true);
                    // Invoke only our bridge, never Unity's shared event or other observers.
                    ((Action<object>)bridge.GetType().GetField("Handler", Members).GetValue(bridge))(progress);
                    Assert.IsTrue((bool)actual.State["final_witness"]);
                    Assert.IsFalse(actual.Released);
                    Assert.NotNull(typeof(NativeTestRunControl).GetField("scheduledTurn", Members).GetValue(actual));
                }
                Assert.IsNull(
                    typeof(NativeTestRunControl).GetField("scheduledTurn", Members).GetValue(actual),
                    "Disposing the control unsubscribes its unused update witness."
                );
                Assert.AreSame(original, field.GetValue(null), "Never replace the framework event.");
            }
            finally
            {
                NativeTestRunControl.DisableForTests = disabled;
                NativeTestRunControl.FactoryOverride = factory;
                if (hadSession)
                    SessionState.SetString(key, session);
                else
                    SessionState.EraseString(key);
            }
        }

        [Test]
        public void FailedIntentPersistenceCannotCallNativeCancel()
        {
            Create();
            Call("BindGuid", Guid);
            control.GetType().GetField("Persist", Members).SetValue(control, new Func<bool>(() => false));
            Call("Request", "user");
            Assert.AreEqual(0, calls);
            Assert.IsFalse(Released);
            Assert.AreEqual("persistence_failed", (string)State["request_state"]);
        }

        [Test]
        public void ExecutedWithoutReturnedGuidCannotBecomeNeverStarted()
        {
            Create();
            Call("MarkExecuting");
            Call("Request", "user");
            Assert.AreEqual(0, calls);
            Assert.IsFalse(Released);
            Assert.AreEqual("unknown", (string)State["termination"]);
            Assert.AreEqual("restart_required", ((NativeTestRunControl)control).RecoveryDetails().Mode);
            Assert.AreEqual("test_native_guid_missing", ((NativeTestRunControl)control).RecoveryDetails().Reason);
        }

        [Test]
        public void MissingSnapshotCannotReleaseEvenMatchingFinalWitness()
        {
            Create();
            Call("BindGuid", Guid);
            Call("ObserveFinal", Guid);
            snapshot = null;
            Call("Tick");
            Assert.IsFalse(Released);
            Assert.AreEqual("unknown", (string)State["termination"]);
        }

        [TestCase(false, "running")]
        [TestCase(true, "cleanup_pending")]
        public void TemporarySnapshotLossReconcilesExactOwnedGuidWithoutReleasing(bool cancelling, string expectedTermination)
        {
            Create();
            Call("BindGuid", Guid);
            if (cancelling)
                Call("Request", "user");
            snapshot = null;
            Call("Tick");
            var details = ((NativeTestRunControl)control).RecoveryDetails();
            Assert.AreEqual("recoverable", details.Mode);
            Assert.AreEqual("test_native_snapshot_unavailable", details.Reason);
            snapshot = Native(true);
            Call("Tick");
            Assert.AreEqual(expectedTermination, (string)State["termination"]);
            Assert.IsNull(((NativeTestRunControl)control).RecoveryDetails());
            Assert.IsFalse(Released, "Recovered observation changes classification, never native ownership.");
            snapshot = Native(false);
            Call("NoteEditorUpdate");
            Call("TickFromEditorUpdate");
            Assert.IsFalse(Released, "Even a later idle Editor turn cannot replace the final witness.");
            Call("ObserveFinal", Guid);
            Call("Tick");
            Assert.IsFalse(Released);
            Call("NoteEditorUpdate");
            Call("TickFromEditorUpdate");
            Assert.IsTrue(Released);
        }

        [TestCase("ambiguous", "test_callback_attribution_ambiguous")]
        [TestCase("observation_lost", "test_ownership_evidence_lost")]
        public void CoherentSnapshotCannotRepairLostOwnershipEvidence(string flag, string expectedReason)
        {
            Create();
            Call("BindGuid", Guid);
            State[flag] = true;
            State["termination"] = "unknown";
            Call("Tick");
            Assert.AreEqual("unknown", (string)State["termination"]);
            var details = ((NativeTestRunControl)control).RecoveryDetails();
            Assert.AreEqual("restart_required", details.Mode);
            Assert.AreEqual(expectedReason, details.Reason);
            var job = new TestJob
            {
                JobId = Job,
                Status = TestJobStatus.Failed,
                Mode = "EditMode",
                NativeControl = State,
                Control = (NativeTestRunControl)control,
            };
            var status = JObject.FromObject(TestJobManager.ToSerializable(job, false, false));
            Assert.AreEqual(Job, (string)status["recovery"]["job_id"]);
            Assert.AreEqual(expectedReason, (string)status["recovery"]["reason"]);
            Assert.AreEqual("restart_required", (string)status["recovery"]["mode"]);
            Assert.AreEqual("inspect_native_work_then_restart_editor", (string)status["recovery_action"]);
            Call("ObserveFinal", Guid);
            snapshot = Native(false);
            Call("NoteEditorUpdate");
            Call("TickFromEditorUpdate");
            Assert.IsFalse(Released, "A later completion cannot repair lost attribution or persisted evidence.");
        }

        [Test]
        public void PartialOwnedSnapshotCannotRepairTemporaryObservationFailure()
        {
            Create();
            Call("BindGuid", Guid);
            snapshot = null;
            Call("Tick");
            snapshot = Native(true);
            snapshot["active"] = new JArray();
            Call("Tick");
            Assert.AreEqual("unknown", (string)State["termination"]);
            Assert.IsFalse(Released);
        }

        [Test]
        public void UnavailableRestoredObserverRequiresInspectionWithoutInventingRestartEvidence()
        {
            Create();
            Call("BindGuid", Guid);
            var saved = (JObject)State.DeepClone();
            bool disabled = NativeTestRunControl.DisableForTests;
            try
            {
                NativeTestRunControl.DisableForTests = true;
                using var restored = NativeTestRunControl.Restore(Job, saved);
                restored.Tick();
                Assert.IsFalse(restored.Released);
                Assert.AreEqual("unknown", restored.RecoveryDetails().Mode);
                Assert.AreEqual("test_native_observer_unavailable", restored.RecoveryDetails().Reason);
            }
            finally
            {
                NativeTestRunControl.DisableForTests = disabled;
            }
        }

        [Test]
        public void PersistedDeadlineRestoresWithoutStartingANewBudget()
        {
            Create(100);
            var saved = JObject.Parse(State.ToString());
            var originalFactory = NativeTestRunControl.FactoryOverride;
            try
            {
                now = 10.090;
                NativeTestRunControl.FactoryOverride = (id, timeout) =>
                    new NativeTestRunControl(
                        id,
                        timeout,
                        () => now,
                        () => Native(false),
                        _ => throw new AssertionException("Never started must not cancel native execution.")
                    );
                using var restored = NativeTestRunControl.Restore(Job, saved);
                Assert.AreEqual(10.1, (double)restored.State["deadline_uptime"], 0.00001);
                now = 10.101;
                restored.Tick();
                Assert.IsTrue(restored.Released);
                Assert.AreEqual("deadline", (string)restored.State["reason"]);
            }
            finally
            {
                NativeTestRunControl.FactoryOverride = originalFactory;
            }
        }

        [Test]
        public void LostFinalEventAfterRestoreRemainsUnknownInsteadOfInferringIdle()
        {
            Create();
            Call("BindGuid", Guid);
            var saved = JObject.Parse(State.ToString());
            var originalFactory = NativeTestRunControl.FactoryOverride;
            try
            {
                NativeTestRunControl.FactoryOverride = (id, timeout) => new NativeTestRunControl(id, timeout, () => now, () => Native(false), _ => false);
                using var restored = NativeTestRunControl.Restore(Job, saved);
                restored.Tick();
                restored.Tick();
                Assert.IsFalse(restored.Released);
                Assert.AreEqual("unknown", (string)restored.State["termination"]);
            }
            finally
            {
                NativeTestRunControl.FactoryOverride = originalFactory;
            }
        }

        [Test]
        public void UnsupportedOptInsLeaveRepeatedOrdinaryAdmissionOnLegacyPath()
        {
            WithManager(fake =>
            {
                NativeTestRunControl.DisableForTests = true;
                JObject denied = JObject.FromObject(
                    MCPForUnity.Editor.Tools.RunTests.HandleCommand(new JObject { ["runTimeoutMs"] = 100 }).GetAwaiter().GetResult()
                );
                Assert.IsFalse((bool)denied["success"]);
                Assert.AreEqual(0, fake.Calls);
                denied = JObject.FromObject(MCPForUnity.Editor.Tools.CancelTestJob.HandleCommand(new JObject { ["job_id"] = Job }));
                Assert.IsFalse((bool)denied["success"]);
                Assert.AreEqual("unsupported_native_test_control", (string)denied["error"]);
                for (int index = 0; index < 2; index++)
                {
                    JObject started = JObject.FromObject(
                        MCPForUnity.Editor.Tools.RunTests.HandleCommand(new JObject { ["source_token"] = new string('a', 64) }).GetAwaiter().GetResult()
                    );
                    Assert.IsTrue((bool)started["success"]);
                    Assert.IsFalse(TestJobManager.NativeAdmissionBlocked);
                    Assert.IsTrue(TestJobManager.ClearStuckJob());
                }
                Assert.AreEqual(2, fake.Calls);
            });
        }

        [Test]
        public void PublicWaitingCancellationPersistsCancelledStateWithoutNativeStop()
        {
            WithManager(fake =>
            {
                NativeTestRunControl.DisableForTests = false;
                int cancelCalls = 0;
                NativeTestRunControl.FactoryOverride = (id, timeout) =>
                    new NativeTestRunControl(
                        id,
                        timeout,
                        () => 10,
                        () => Native(false),
                        _ =>
                        {
                            cancelCalls++;
                            return true;
                        }
                    );
                JObject started = JObject.FromObject(
                    MCPForUnity
                        .Editor.Tools.RunTests.HandleCommand(new JObject { ["runTimeoutMs"] = 100, ["source_token"] = new string('a', 64) })
                        .GetAwaiter()
                        .GetResult()
                );
                Assert.IsTrue((bool)started["success"]);
                string id = (string)started["data"]["job_id"];
                JObject cancelled = JObject.FromObject(MCPForUnity.Editor.Tools.CancelTestJob.HandleCommand(new JObject { ["job_id"] = id }));
                Assert.IsTrue((bool)cancelled["success"]);
                Assert.AreEqual("cancelled", (string)cancelled["data"]["status"]);
                Assert.AreEqual(0, cancelCalls);
                Assert.IsFalse(TestJobManager.NativeAdmissionBlocked);
                var jobs = (Dictionary<string, TestJob>)typeof(TestJobManager).GetField("Jobs", Members).GetValue(null);
                jobs.Clear();
                typeof(TestJobManager).GetMethod("TryRestoreFromSessionState", Members).Invoke(null, null);
                Assert.AreEqual(TestJobStatus.Cancelled, jobs[id].Status);
                Assert.IsNull(jobs[id].RetainedSummary);
            });
        }

        [TestCase("started_uptime")]
        [TestCase("termination")]
        [TestCase("request_state")]
        [TestCase("released_without_witness")]
        [TestCase("settled_without_release")]
        public void InvalidPersistedControlCannotClaimClosedOwnership(string mutation)
        {
            Create();
            Call("BindGuid", Guid);
            var saved = JObject.Parse(State.ToString());
            switch (mutation)
            {
                case "started_uptime":
                    saved.Remove("started_uptime");
                    break;
                case "termination":
                    saved["termination"] = "invented";
                    break;
                case "request_state":
                    saved["request_state"] = "invented";
                    break;
                case "released_without_witness":
                    saved["released"] = true;
                    break;
                case "settled_without_release":
                    saved["settled"] = true;
                    break;
            }
            Assert.IsFalse(NativeTestRunControl.ValidState(saved, Job));
        }

        [Test]
        public void MalformedReleasedControlRetainsSummaryAndUnknownAdmissionBarrier()
        {
            WithManager(_ =>
            {
                NativeTestRunControl.DisableForTests = false;
                NativeTestRunControl.FactoryOverride = (id, timeout) => new NativeTestRunControl(id, timeout, () => 10, () => Native(false), _ => false);
                var summary = new JObject
                {
                    ["Total"] = 1,
                    ["Passed"] = 0,
                    ["Failed"] = 1,
                    ["Skipped"] = 0,
                    ["DurationSeconds"] = 0.25,
                    ["ResultState"] = "Failed",
                };
                var row = new JObject
                {
                    ["job_id"] = Job,
                    ["status"] = "failed",
                    ["started_unix_ms"] = 1,
                    ["last_update_unix_ms"] = 2,
                    ["completed_tests"] = 1,
                    ["summary"] = summary,
                    ["native_control"] = new JObject { ["version"] = 999, ["released"] = true },
                };
                SessionState.SetString("MCPForUnity.TestJobsV1", new JObject { ["version"] = 2, ["jobs"] = new JArray(row) }.ToString());
                typeof(TestJobManager).GetMethod("TryRestoreFromSessionState", Members).Invoke(null, null);
                var jobs = (Dictionary<string, TestJob>)typeof(TestJobManager).GetField("Jobs", Members).GetValue(null);
                Assert.AreEqual(TestJobStatus.Failed, jobs[Job].Status);
                Assert.IsTrue(JToken.DeepEquals(summary, JObject.FromObject(jobs[Job].RetainedSummary)));
                Assert.IsNotNull(jobs[Job].NativeControl);
                Assert.AreEqual("unknown", (string)jobs[Job].NativeControl["termination"]);
                Assert.IsTrue(TestJobManager.NativeAdmissionBlocked);
            });
        }

        [Test]
        public void VerificationConsoleClosesOnTheOwnedNativeSettlement()
        {
            WithManager(_ =>
            {
                // Isolate this checkpoint even when an outer verification profile is running the fixture.
                var slot = typeof(VerificationConsoleWindow).GetField("active", Members);
                var previous = slot.GetValue(null);
                slot.SetValue(null, null);
                string window = null;
                try
                {
                    NativeTestRunControl.DisableForTests = false;
                    JObject view = Native(true);
                    NativeTestRunControl.FactoryOverride = (id, timeout) => new NativeTestRunControl(id, timeout, () => 10, () => view, _ => false);
                    var begin = JObject.FromObject(VerificationConsoleWindow.Begin());
                    window = (string)begin["data"]["window_id"];
                    string id = TestJobManager.StartJob(TestMode.EditMode, runTimeoutMs: 5000, consoleWindowId: window);
                    var job = TestJobManager.GetJob(id);
                    Assert.AreEqual("running", (string)JObject.FromObject(TestJobManager.ReadConsoleWindow(id, window))["data"]["end"]);
                    job.Control.BindGuid(Guid);
                    job.Control.ObserveFinal(Guid);
                    view = Native(false);
                    typeof(TestJobManager).GetMethod("OnNativeControlEditorUpdate", Members).Invoke(null, null);
                    var after = JObject.FromObject(TestJobManager.ReadConsoleWindow(id, window));
                    Assert.AreEqual("settled", (string)after["data"]["end"]);
                    Assert.AreEqual(id, (string)after["data"]["job_id"]);
                    Assert.IsNull(slot.GetValue(null));
                }
                finally
                {
                    VerificationConsoleWindow.Discard(window);
                    slot.SetValue(null, previous);
                }
            });
        }

        [Test]
        public void CompletedHistoryPressureCannotEvictAnUnreleasedNativeOwner()
        {
            WithManager(_ =>
            {
                NativeTestRunControl.DisableForTests = false;
                NativeTestRunControl.FactoryOverride = (id, timeout) => new NativeTestRunControl(id, timeout, () => 10, () => Native(true), _ => true);
                string owned = TestJobManager.StartJob(TestMode.EditMode, runTimeoutMs: 100);
                var jobs = (Dictionary<string, TestJob>)typeof(TestJobManager).GetField("Jobs", Members).GetValue(null);
                jobs[owned].Control.BindGuid(Guid);
                jobs[owned].Status = TestJobStatus.Succeeded;
                jobs[owned].LastUpdateUnixMs = 1;
                for (int index = 0; index < 12; index++)
                {
                    string id = System.Guid.NewGuid().ToString("N");
                    jobs[id] = new TestJob
                    {
                        JobId = id,
                        Status = TestJobStatus.Succeeded,
                        StartedUnixMs = index + 2,
                        LastUpdateUnixMs = index + 2,
                    };
                }
                Assert.IsTrue((bool)typeof(TestJobManager).GetMethod("PersistToSessionState", Members).Invoke(null, new object[] { true }));
                Assert.IsTrue(jobs.ContainsKey(owned));
                var envelope = JObject.Parse(SessionState.GetString("MCPForUnity.TestJobsV1", ""));
                Assert.IsTrue(System.Linq.Enumerable.Any((JArray)envelope["jobs"], row => (string)row["job_id"] == owned));
                Assert.IsTrue(TestJobManager.NativeAdmissionBlocked);
            });
        }

        [Test]
        public void OldObserverManagedHistoryRetainsLiveCallbackOwnershipAfterRestore()
        {
            WithManager(_ =>
            {
                Create(100);
                Call("BindGuid", Guid);
                NativeTestRunControl.DisableForTests = false;
                NativeTestRunControl.FactoryOverride = (id, timeout) => new NativeTestRunControl(id, timeout, () => 10, () => Native(true), _ => true);
                var row = new JObject
                {
                    ["job_id"] = Job,
                    ["status"] = "running",
                    ["started_unix_ms"] = 1,
                    ["last_update_unix_ms"] = 2,
                    ["completed_tests"] = 0,
                    ["native_control"] = State.DeepClone(),
                };
                SessionState.SetString(
                    "MCPForUnity.TestJobsV1",
                    new JObject
                    {
                        ["version"] = 2,
                        ["current_job_id"] = Job,
                        ["jobs"] = new JArray(row),
                    }.ToString()
                );
                typeof(TestJobManager).GetMethod("TryRestoreFromSessionState", Members).Invoke(null, null);
                var jobs = (Dictionary<string, TestJob>)typeof(TestJobManager).GetField("Jobs", Members).GetValue(null);
                Assert.AreEqual(TestJobStatus.Running, jobs[Job].Status, "Wall-clock history age does not prove native termination.");
                Assert.AreEqual(Job, TestJobManager.CurrentJobId);
                Assert.IsTrue(TestJobManager.NativeAdmissionBlocked);
                Assert.AreEqual(10.1, (double)jobs[Job].NativeControl["deadline_uptime"], 0.00001);
            });
        }

        [Test]
        public void FalseCancelReceiptCannotTurnAuthoritativeCanceledResultIntoSuccess()
        {
            WithManager(_ =>
            {
                NativeTestRunControl.DisableForTests = false;
                JObject view = Native(true);
                NativeTestRunControl.FactoryOverride = (id, timeout) => new NativeTestRunControl(id, timeout, () => 10, () => view, _ => false);
                string id = TestJobManager.StartJob(TestMode.EditMode, runTimeoutMs: 100);
                var jobs = (Dictionary<string, TestJob>)typeof(TestJobManager).GetField("Jobs", Members).GetValue(null);
                var job = jobs[id];
                job.Control.BindGuid(Guid);
                job.Control.Request("user");
                Assert.AreEqual("not_accepted_or_already_pending", (string)job.NativeControl["request_state"]);
                job.RetainedSummary = new TestRunSummary(1, 0, 0, 1, 0.25, "Canceled");
                job.CompletionKind = "cancellation_pending";
                view = Native(false);
                job.Control.ObserveFinal(Guid);
                typeof(TestJobManager).GetMethod("TickNativeControls", Members).Invoke(null, null);
                Assert.IsTrue(TestJobManager.NativeAdmissionBlocked, "A public cancellation tick cannot settle native ownership.");
                typeof(TestJobManager).GetMethod("OnNativeControlEditorUpdate", Members).Invoke(null, null);
                Assert.AreEqual(TestJobStatus.Cancelled, job.Status, "An authoritative canceled result does not depend on the API receipt bool.");
                Assert.AreEqual("cancelled", job.CompletionKind);
                Assert.AreEqual("Canceled", job.RetainedSummary.ResultState);
                Assert.IsFalse(TestJobManager.NativeAdmissionBlocked);
            });
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void ExternalNativeCancellationSummaryNeverFinalizesAsSucceeded(bool taskFinalizer, bool teardownSite)
        {
            WithManager(_ =>
            {
                NativeTestRunControl.DisableForTests = true;
                string id = TestJobManager.StartJob(TestMode.EditMode);
                var jobs = (Dictionary<string, TestJob>)typeof(TestJobManager).GetField("Jobs", Members).GetValue(null);
                var job = jobs[id];
                Assert.IsNull(job.Control, "This result did not originate from MCP cancellation.");
                TestRunSummary summary = NativeCancelledSummary(teardownSite);
                var result = new TestRunResult(summary, Array.Empty<TestRunTestResult>()) { Availability = "unavailable" };
                if (taskFinalizer)
                    typeof(TestJobManager).GetMethod("FinalizeFromTask", Members).Invoke(null, new object[] { id, Task.FromResult(result) });
                else
                    TestJobManager.FinalizeCurrentJobFromRunFinished(result);
                Assert.AreEqual(TestJobStatus.Cancelled, job.Status);
                Assert.AreEqual("cancelled", job.CompletionKind);
                Assert.AreEqual(summary.ResultState, job.RetainedSummary.ResultState);
                Assert.IsNull(TestJobManager.CurrentJobId);
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReleasedNativeOwnerHonorsCancelledSummaryWithoutMcpRequest(bool teardownSite)
        {
            WithManager(_ =>
            {
                NativeTestRunControl.DisableForTests = false;
                JObject view = Native(true);
                NativeTestRunControl.FactoryOverride = (id, timeout) => new NativeTestRunControl(id, timeout, () => 10, () => view, _ => false);
                string id = TestJobManager.StartJob(TestMode.EditMode, runTimeoutMs: 100);
                var jobs = (Dictionary<string, TestJob>)typeof(TestJobManager).GetField("Jobs", Members).GetValue(null);
                var job = jobs[id];
                job.Control.BindGuid(Guid);
                Assert.IsFalse(job.Control.Requested);
                job.RetainedSummary = NativeCancelledSummary(teardownSite);
                view = Native(false);
                job.Control.ObserveFinal(Guid);
                typeof(TestJobManager).GetMethod("OnNativeControlEditorUpdate", Members).Invoke(null, null);
                Assert.AreEqual(TestJobStatus.Cancelled, job.Status);
                Assert.AreEqual("cancelled", job.CompletionKind);
                Assert.IsNull(TestJobManager.CurrentJobId);
                Assert.IsFalse(TestJobManager.NativeAdmissionBlocked);
            });
        }

        [TestCase(false, 0, 0, "Passed", "Succeeded")]
        [TestCase(true, 0, 0, "Passed", "Succeeded")]
        [TestCase(false, 1, 0, "Passed", "Succeeded")]
        [TestCase(true, 1, 0, "Passed", "Succeeded")]
        [TestCase(false, 0, 1, "Failed", "Failed")]
        [TestCase(true, 0, 1, "Failed", "Failed")]
        public void NonCancelledSummaryRetainsTerminalClassification(bool taskFinalizer, int passed, int failed, string state, string expected)
        {
            WithManager(_ =>
            {
                NativeTestRunControl.DisableForTests = true;
                string id = TestJobManager.StartJob(TestMode.EditMode);
                var jobs = (Dictionary<string, TestJob>)typeof(TestJobManager).GetField("Jobs", Members).GetValue(null);
                var result = new TestRunResult(new TestRunSummary(passed + failed, passed, failed, 0, 0, state), Array.Empty<TestRunTestResult>())
                {
                    Availability = "unavailable",
                };
                if (taskFinalizer)
                    typeof(TestJobManager).GetMethod("FinalizeFromTask", Members).Invoke(null, new object[] { id, Task.FromResult(result) });
                else
                    TestJobManager.FinalizeCurrentJobFromRunFinished(result);
                Assert.AreEqual(expected, jobs[id].Status.ToString());
                Assert.AreEqual("completed", jobs[id].CompletionKind);
            });
        }

        private static TestRunSummary NativeCancelledSummary(bool teardownSite)
        {
            // Use the installed NUnit producer rather than inventing an adaptor serialization.
            var native = new NUnit.Framework.Internal.TestSuite("CancelledSuite").MakeTestResult();
            var state = NUnit.Framework.Interfaces.ResultState.Cancelled;
            if (teardownSite)
                state = state.WithSite(NUnit.Framework.Interfaces.FailureSite.TearDown);
            native.SetResult(state, "External cancellation result fixture.");
            Assert.Zero(native.FailCount);
            Assert.Zero(native.PassCount);
            Assert.AreEqual(teardownSite ? "Failed:Cancelled(TearDown)" : "Failed:Cancelled", native.ResultState.ToString());
            return new TestRunSummary(0, native.PassCount, native.FailCount, native.SkipCount, native.Duration, native.ResultState.ToString());
        }

        [Test]
        public void CancelledRunFinishedAfterReloadPreservesNativeStateWithIncompleteMembership()
        {
            WithManager(_ =>
            {
                NativeTestRunControl.DisableForTests = true;
                string id = TestJobManager.StartJob(TestMode.EditMode);
                var jobs = (Dictionary<string, TestJob>)typeof(TestJobManager).GetField("Jobs", Members).GetValue(null);
                var job = jobs[id];
                job.ReloadGeneration = 1;
                job.TotalTests = 10;
                TestRunSummary summary = NativeCancelledSummary(true);
                TestJobManager.FinalizeCurrentJobFromRunFinished(new TestRunResult(summary, Array.Empty<TestRunTestResult>()) { Availability = "unavailable" });
                Assert.AreEqual(TestJobStatus.Cancelled, job.Status);
                Assert.AreEqual("cancelled", job.CompletionKind);
                Assert.AreEqual(summary.ResultState, job.RetainedSummary.ResultState);
                Assert.AreEqual(10, job.TotalTests, "Cancelled terminal evidence does not erase the original expected membership.");
            });
        }

        [Test]
        public void AuthoritativeCancellationSurvivesLaterPartialCheckpoint()
        {
            WithManager(_ =>
            {
                NativeTestRunControl.DisableForTests = true;
                string id = TestJobManager.StartJob(TestMode.EditMode);
                var jobs = (Dictionary<string, TestJob>)typeof(TestJobManager).GetField("Jobs", Members).GetValue(null);
                var job = jobs[id];
                var summary = NativeCancelledSummary(false);
                TestJobManager.FinalizeCurrentJobFromRunFinished(new TestRunResult(summary, Array.Empty<TestRunTestResult>()) { Availability = "unavailable" });
                var storeField = typeof(TestJobManager).GetField("ResultStoreOverride", Members);
                object previousStore = storeField.GetValue(null);
                string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mcp-cancel-checkpoint-" + System.Guid.NewGuid().ToString("N"));
                System.IO.Directory.CreateDirectory(root);
                try
                {
                    storeField.SetValue(null, TestJobResultStoreTests.NewStore(root));
                    TestJobManager.CheckpointObservedResults(id, new[] { new CompletedLeaf() });
                    Assert.AreSame(summary, job.RetainedSummary, "A later partial observation cannot replace the authoritative cancelled summary.");
                    Assert.AreEqual("cancelled", job.CompletionKind);
                    Assert.AreEqual(TestJobStatus.Cancelled, job.Status);
                    Assert.AreEqual("unavailable", job.ResultAvailability);
                }
                finally
                {
                    storeField.SetValue(null, previousStore);
                    System.IO.Directory.Delete(root, true);
                }
            });
        }

        private sealed class CompletedLeaf : ITestResultAdaptor
        {
            public ITestAdaptor Test => null;
            public string Name => "Completed";
            public string FullName => "Fixture.Completed";
            public string ResultState => "Passed";
            public TestStatus TestStatus => TestStatus.Passed;
            public double Duration => 0.1;
            public DateTime StartTime => DateTime.UtcNow;
            public DateTime EndTime => DateTime.UtcNow;
            public string Message => null;
            public string StackTrace => null;
            public int AssertCount => 0;
            public int FailCount => 0;
            public int PassCount => 1;
            public int SkipCount => 0;
            public int InconclusiveCount => 0;
            public bool HasChildren => false;
            public IEnumerable<ITestResultAdaptor> Children => Array.Empty<ITestResultAdaptor>();
            public string Output => null;

            public NUnit.Framework.Interfaces.TNode ToXml() => new NUnit.Framework.Interfaces.TNode("test-case");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void AuthoritativeCancellationRetainsPublicPagesAcrossReload(bool reloadBetweenPages)
        {
            WithManager(_ =>
            {
                NativeTestRunControl.DisableForTests = true;
                string id = TestJobManager.StartJob(TestMode.EditMode);
                var storeField = typeof(TestJobManager).GetField("ResultStoreOverride", Members);
                object previousStore = storeField.GetValue(null);
                string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mcp-cancel-pages-" + System.Guid.NewGuid().ToString("N"));
                System.IO.Directory.CreateDirectory(root);
                try
                {
                    storeField.SetValue(null, TestJobResultStoreTests.NewStore(root));
                    var rows = new List<TestRunTestResult>();
                    for (int index = 0; index < 3; index++)
                        rows.Add(new TestRunTestResult("Case" + index, "Fixture.Case" + index, "Passed", 0.1, null, null, "retained output"));
                    var summary = new TestRunSummary(3, 3, 0, 0, 0.3, NativeCancelledSummary(false).ResultState);
                    TestJobManager.FinalizeCurrentJobFromRunFinished(new TestRunResult(summary, rows));
                    string cursor = null;
                    var names = new List<string>();
                    do
                    {
                        var request = new JObject
                        {
                            ["job_id"] = id,
                            ["includeDetails"] = true,
                            ["page_size"] = 1,
                        };
                        if (cursor != null)
                            request["cursor"] = cursor;
                        var response = JObject.FromObject(MCPForUnity.Editor.Tools.GetTestJob.HandleCommand(request));
                        Assert.IsTrue((bool)response["success"], response.ToString());
                        Assert.AreEqual("cancelled", (string)response["data"]["status"]);
                        Assert.IsInstanceOf<JObject>(response["data"]["result_page"], "Captured cancellation evidence must be publicly pageable.");
                        names.Add((string)response["data"]["result_page"]["items"][0]["fullName"]);
                        cursor = (string)response["data"]["result_page"]["next_cursor"];
                        if (reloadBetweenPages && names.Count == 1)
                        {
                            var jobs = (Dictionary<string, TestJob>)typeof(TestJobManager).GetField("Jobs", Members).GetValue(null);
                            Assert.IsNotNull(jobs[id].ResultArtifact);
                            jobs.Clear();
                            typeof(TestJobManager).GetMethod("TryRestoreFromSessionState", Members).Invoke(null, null);
                            Assert.IsNull(jobs[id].Result, "The continuation must use persisted artifacts after managed reload.");
                        }
                    } while (cursor != null);
                    CollectionAssert.AreEqual(new[] { "Fixture.Case0", "Fixture.Case1", "Fixture.Case2" }, names);
                }
                finally
                {
                    storeField.SetValue(null, previousStore);
                    System.IO.Directory.Delete(root, true);
                }
            });
        }

        [Test]
        public void NaturalSuccessSummaryWinsPendingStopAfterPersistedPayloadEviction()
        {
            WithManager(_ =>
            {
                NativeTestRunControl.DisableForTests = false;
                JObject view = Native(true);
                NativeTestRunControl.FactoryOverride = (id, timeout) => new NativeTestRunControl(id, timeout, () => 10, () => view, _ => true);
                string id = TestJobManager.StartJob(TestMode.EditMode, runTimeoutMs: 100);
                var jobs = (Dictionary<string, TestJob>)typeof(TestJobManager).GetField("Jobs", Members).GetValue(null);
                var original = jobs[id];
                original.Control.BindGuid(Guid);
                original.Control.Request("user");
                original.RetainedSummary = new TestRunSummary(1, 1, 0, 0, 0.25, "Passed");
                original.CompletionKind = "cancellation_pending";
                Assert.IsTrue((bool)typeof(TestJobManager).GetMethod("PersistToSessionState", Members).Invoke(null, new object[] { true }));
                original.Control.Dispose();
                jobs.Clear();
                typeof(TestJobManager).GetMethod("TryRestoreFromSessionState", Members).Invoke(null, null);
                var restored = jobs[id];
                Assert.IsNull(restored.Result, "Managed reload intentionally evicts the live payload.");
                Assert.AreEqual(1, restored.RetainedSummary.Passed);
                view = Native(false);
                restored.Control.ObserveFinal(Guid);
                typeof(TestJobManager).GetMethod("TickNativeControls", Members).Invoke(null, null);
                Assert.IsTrue(TestJobManager.NativeAdmissionBlocked, "A direct status tick cannot settle restored ownership.");
                typeof(TestJobManager).GetMethod("OnNativeControlEditorUpdate", Members).Invoke(null, null);
                Assert.AreEqual(TestJobStatus.Succeeded, restored.Status, "Retained authoritative success must win a racing accepted stop.");
                Assert.AreEqual("completed", restored.CompletionKind);
                Assert.AreEqual("Passed", restored.RetainedSummary.ResultState);
                Assert.IsFalse(TestJobManager.NativeAdmissionBlocked);
            });
        }

        [TestCase("version_string")]
        [TestCase("version_float")]
        [TestCase("job_id_number")]
        [TestCase("session_empty")]
        [TestCase("deadline_before_start")]
        [TestCase("deadline_after_limit")]
        [TestCase("request_time_before_start")]
        [TestCase("request_time_missing")]
        [TestCase("request_time_without_reason")]
        public void MalformedPersistedProducerFieldsCannotIssueAnOverdueNativeCancel(string mutation)
        {
            WithManager(_ =>
            {
                Create(100);
                Call("BindGuid", Guid);
                string id = Job;
                var saved = JObject.Parse(State.ToString());
                switch (mutation)
                {
                    case "version_string":
                        saved["version"] = "1";
                        break;
                    case "version_float":
                        saved["version"] = 1.0;
                        break;
                    case "job_id_number":
                        id = "12345678901234567890123456789012";
                        saved["job_id"] = JToken.Parse(id);
                        break;
                    case "session_empty":
                        saved["editor_session"] = "";
                        break;
                    case "deadline_before_start":
                        saved["deadline_uptime"] = 0;
                        break;
                    case "deadline_after_limit":
                        saved["deadline_uptime"] = 86410.5;
                        break;
                    case "request_time_before_start":
                        saved["reason"] = "user";
                        saved["request_state"] = "pending";
                        saved["requested_uptime"] = 1;
                        break;
                    case "request_time_missing":
                        saved["reason"] = "user";
                        saved["request_state"] = "pending";
                        break;
                    case "request_time_without_reason":
                        saved["requested_uptime"] = 10;
                        break;
                }
                int nativeCalls = 0;
                NativeTestRunControl.DisableForTests = false;
                NativeTestRunControl.FactoryOverride = (owner, timeout) =>
                    new NativeTestRunControl(
                        owner,
                        timeout,
                        () => 1000,
                        () => Native(true),
                        _ =>
                        {
                            nativeCalls++;
                            return true;
                        }
                    );
                var summary = new TestRunSummary(1, 0, 1, 0, 0.25, "Failed");
                var row = new JObject
                {
                    ["job_id"] = id,
                    ["status"] = "running",
                    ["started_unix_ms"] = 1,
                    ["last_update_unix_ms"] = 2,
                    ["completed_tests"] = 1,
                    ["summary"] = JObject.FromObject(summary),
                    ["native_control"] = saved,
                };
                SessionState.SetString(
                    "MCPForUnity.TestJobsV1",
                    new JObject
                    {
                        ["version"] = 2,
                        ["current_job_id"] = id,
                        ["jobs"] = new JArray(row),
                    }.ToString()
                );
                typeof(TestJobManager).GetMethod("TryRestoreFromSessionState", Members).Invoke(null, null);
                typeof(TestJobManager).GetMethod("TickNativeControls", Members).Invoke(null, null);
                var jobs = (Dictionary<string, TestJob>)typeof(TestJobManager).GetField("Jobs", Members).GetValue(null);
                Assert.AreEqual(0, nativeCalls, "Malformed optional persisted data cannot authorize a native mutation.");
                Assert.AreEqual("unknown", (string)jobs[id].NativeControl["termination"]);
                Assert.AreEqual(TestJobStatus.Running, jobs[id].Status);
                Assert.AreEqual(1, jobs[id].RetainedSummary.Failed);
                Assert.IsTrue(TestJobManager.NativeAdmissionBlocked);
            });
        }

        [Test]
        public void PublicPersistenceFailureDoesNotClaimThatAnIntentWasRecorded()
        {
            WithManager(_ =>
            {
                int nativeCalls = 0;
                NativeTestRunControl.DisableForTests = false;
                NativeTestRunControl.FactoryOverride = (owner, timeout) =>
                    new NativeTestRunControl(
                        owner,
                        timeout,
                        () => 10,
                        () => Native(true),
                        _ =>
                        {
                            nativeCalls++;
                            return true;
                        }
                    );
                string id = TestJobManager.StartJob(TestMode.EditMode, runTimeoutMs: 100);
                var control = TestJobManager.ControlFor(id);
                control.BindGuid(Guid);
                control.Persist = () => false;
                var response = JObject.FromObject(MCPForUnity.Editor.Tools.CancelTestJob.HandleCommand(new JObject { ["job_id"] = id }));
                Assert.AreEqual("persistence_failed", (string)response["data"]["native_control"]["request_state"]);
                Assert.AreEqual(0, nativeCalls);
                StringAssert.Contains("evaluated", (string)response["message"]);
                StringAssert.DoesNotContain("recorded", (string)response["message"]);
                Assert.IsTrue(TestJobManager.NativeAdmissionBlocked);
            });
        }

        [Test]
        public void MaximumDeadlineIsMeasuredFromItsCapturedAdmissionInstant()
        {
            double clock = 0;
            using var captured = new NativeTestRunControl(
                Job,
                86400000,
                () => clock += 10,
                () => Native(false),
                _ => throw new AssertionException("No native run exists.")
            );
            Assert.AreEqual(
                86400,
                (double)captured.State["deadline_uptime"] - (double)captured.State["started_uptime"],
                "Clock movement while constructing the record must not extend the admitted budget."
            );
            Assert.IsTrue(NativeTestRunControl.ValidState(captured.State, Job));
        }

        private static void WithManager(Action<PendingTests> action)
        {
            var type = typeof(TestJobManager);
            var jobs = (Dictionary<string, TestJob>)type.GetField("Jobs", Members).GetValue(null);
            var backup = new Dictionary<string, TestJob>(jobs);
            object current = type.GetField("_currentJobId", Members).GetValue(null),
                service = typeof(MCPServiceLocator).GetField("_testRunnerService", Members).GetValue(null),
                persisted = type.GetField("_lastPersistUnixMs", Members).GetValue(null);
            bool disabled = NativeTestRunControl.DisableForTests,
                monitor = (bool)type.GetField("_controlMonitor", Members).GetValue(null);
            var factory = NativeTestRunControl.FactoryOverride;
            var status = new Dictionary<FieldInfo, object>();
            foreach (var field in typeof(TestRunStatus).GetFields(Members))
                if (field.IsStatic && !field.IsInitOnly)
                    status[field] = field.GetValue(null);
            string saved = SessionState.GetString("MCPForUnity.TestJobsV1", ""),
                savedCurrent = SessionState.GetString("MCPForUnity.CurrentTestJobIdV1", ""),
                retired = SessionState.GetString("MCPForUnity.TestRunner.RetiredRunJobId", "");
            var fake = new PendingTests();
            try
            {
                jobs.Clear();
                type.GetField("_currentJobId", Members).SetValue(null, null);
                SessionState.SetString("MCPForUnity.TestRunner.RetiredRunJobId", "");
                typeof(MCPServiceLocator).GetField("_testRunnerService", Members).SetValue(null, fake);
                action(fake);
            }
            finally
            {
                foreach (var job in jobs.Values)
                    job.Control?.Dispose();
                if (!monitor)
                    EditorApplication.update -= (EditorApplication.CallbackFunction)
                        Delegate.CreateDelegate(typeof(EditorApplication.CallbackFunction), type.GetMethod("OnNativeControlEditorUpdate", Members));
                type.GetField("_controlMonitor", Members).SetValue(null, monitor);
                NativeTestRunControl.DisableForTests = disabled;
                NativeTestRunControl.FactoryOverride = factory;
                typeof(MCPServiceLocator).GetField("_testRunnerService", Members).SetValue(null, service);
                type.GetField("_currentJobId", Members).SetValue(null, current);
                type.GetField("_lastPersistUnixMs", Members).SetValue(null, persisted);
                jobs.Clear();
                foreach (var pair in backup)
                    jobs.Add(pair.Key, pair.Value);
                foreach (var pair in status)
                    pair.Key.SetValue(null, pair.Value);
                SessionState.SetString("MCPForUnity.TestJobsV1", saved);
                SessionState.SetString("MCPForUnity.CurrentTestJobIdV1", savedCurrent);
                SessionState.SetString("MCPForUnity.TestRunner.RetiredRunJobId", retired);
            }
        }

        private sealed class PendingTests : ITestRunnerService
        {
            public int Calls;

            public Task<IReadOnlyList<Dictionary<string, string>>> GetTestsAsync(TestMode? mode) =>
                Task.FromResult<IReadOnlyList<Dictionary<string, string>>>(Array.Empty<Dictionary<string, string>>());

            public Task<TestRunResult> RunTestsAsync(TestMode mode, TestFilterOptions options = null)
            {
                Calls++;
                return new TaskCompletionSource<TestRunResult>().Task;
            }
        }
    }
}

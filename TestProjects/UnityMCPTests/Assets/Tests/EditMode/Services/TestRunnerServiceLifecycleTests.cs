using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services;
using MCPForUnityTests.Editor.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;
using TNode = NUnit.Framework.Interfaces.TNode;

namespace MCPForUnityTests.Editor.Services
{
    public class TestRunnerServiceLifecycleTests
    {
        private TestRunnerService _service;
        private TestRunnerApi _api;
        private readonly Dictionary<FieldInfo, object> _status = new Dictionary<FieldInfo, object>();
        private Func<string, int, int> _preferenceRead;
        private Action<string, int> _preferenceWrite;
        private Action _preferenceApply;
        private string _originalLeaseRoot;
        private string _ownedLeaseRoot;
        private readonly Dictionary<string, int> _preferences = new Dictionary<string, int>();
        private int _idleTime;
        private int _interactionMode;
        private bool _playOptionsEnabled;
        private EnterPlayModeOptions _playOptions;
        private bool _throttleActive;
        private bool _throttleCaptured;
        private int _savedIdle;
        private int _savedMode;
        private bool _stateCaptured;
        private Dictionary<string, TestJob> _jobs;
        private string _currentJobId;
        private string _jobSession;
        private string _currentJobSession;
        private string _admissionWriteSession;
        private long _persistTime;
        private ITestRunnerService _originalService;
        private object _originalOwner;
        private CapturingRunner _runner;
        private const string RetiredRunSessionKey = "MCPForUnity.TestRunner.RetiredRunJobId";
        private const BindingFlags StaticPrivate = BindingFlags.NonPublic | BindingFlags.Static;
        private static Dictionary<string, TestJob> Jobs => (Dictionary<string, TestJob>)typeof(TestJobManager).GetField("Jobs", StaticPrivate).GetValue(null);

        private bool _oldControlDisabled;

        [SetUp]
        public void SetUp()
        {
            _oldControlDisabled = NativeTestRunControl.DisableForTests;
            NativeTestRunControl.DisableForTests = true;
            if (PlayModeOptionsGuard.IsPending || TestRunnerService.HasRetiredRun)
                Assert.Ignore("An existing run owns the PlayMode options backup.");
            foreach (var field in typeof(TestRunStatus).GetFields(BindingFlags.NonPublic | BindingFlags.Static))
                if (!field.IsInitOnly)
                    _status[field] = field.GetValue(null);
            _preferenceRead = TestRunnerNoThrottle.ReadPreference;
            _preferenceWrite = TestRunnerNoThrottle.WritePreference;
            _preferenceApply = TestRunnerNoThrottle.ApplyInteractionPreferences;
            _originalLeaseRoot = TestRunnerNoThrottle.LeaseRootForTests;
            _ownedLeaseRoot = Path.Combine(Application.temporaryCachePath, "McpPreferenceLeaseTests", Guid.NewGuid().ToString("N"));
            TestRunnerNoThrottle.LeaseRootForTests = _ownedLeaseRoot;
            _preferences.Clear();
            TestRunnerNoThrottle.ReadPreference = (key, fallback) => _preferences.TryGetValue(key, out int value) ? value : fallback;
            TestRunnerNoThrottle.WritePreference = (key, value) => _preferences[key] = value;
            TestRunnerNoThrottle.ApplyInteractionPreferences = () => { };
            _idleTime = TestRunnerNoThrottle.ReadPreference("ApplicationIdleTime", 4);
            _interactionMode = TestRunnerNoThrottle.ReadPreference("InteractionMode", 0);
            _playOptionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            _playOptions = EditorSettings.enterPlayModeOptions;
            _throttleActive = SessionState.GetBool("TestRunnerNoThrottle_TestRunActive", false);
            _throttleCaptured = SessionState.GetBool("TestRunnerNoThrottle_SettingsCaptured", false);
            _savedIdle = SessionState.GetInt("TestRunnerNoThrottle_PrevIdleTime", 4);
            _savedMode = SessionState.GetInt("TestRunnerNoThrottle_PrevInteractionMode", 0);
            _jobs = new Dictionary<string, TestJob>(Jobs);
            _currentJobId = TestJobManager.CurrentJobId;
            _jobSession = SessionState.GetString("MCPForUnity.TestJobsV1", string.Empty);
            _currentJobSession = SessionState.GetString("MCPForUnity.CurrentTestJobIdV1", string.Empty);
            _admissionWriteSession = SessionState.GetString("MCPForUnity.TestAdmissionWriteV1", string.Empty);
            SessionState.SetString("MCPForUnity.TestAdmissionWriteV1", string.Empty);
            _persistTime = (long)typeof(TestJobManager).GetField("_lastPersistUnixMs", StaticPrivate).GetValue(null);
            Jobs.Clear();
            SetCurrent(null);
            _stateCaptured = true;
            SessionState.SetBool("TestRunnerNoThrottle_TestRunActive", false);
            SessionState.SetBool("TestRunnerNoThrottle_SettingsCaptured", false);
            _originalService = (ITestRunnerService)typeof(MCPServiceLocator).GetField("_testRunnerService", StaticPrivate).GetValue(null);
            _originalOwner = typeof(TestRunnerService).GetField("_activeRunOwner", StaticPrivate).GetValue(null);
            typeof(TestRunnerService).GetField("_activeRunOwner", StaticPrivate).SetValue(null, null);
            _service = new TestRunnerService();
            _runner = new CapturingRunner(_service);
            MCPServiceLocator.Register<ITestRunnerService>(_runner);
            _api = (TestRunnerApi)typeof(TestRunnerService).GetField("_testRunnerApi", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(_service);
        }

        [TearDown]
        public void TearDown()
        {
            NativeTestRunControl.DisableForTests = _oldControlDisabled;
            if (!_stateCaptured)
                return;
            try
            {
                _service?.Dispose();
                TestRunnerNoThrottle.RestoreThrottling();
                SessionState.SetString(RetiredRunSessionKey, string.Empty);
                typeof(TestRunnerService).GetField("_activeRunOwner", StaticPrivate).SetValue(null, _originalOwner);
                typeof(MCPServiceLocator).GetField("_testRunnerService", StaticPrivate).SetValue(null, _originalService);
                foreach (var pair in _status)
                    pair.Key.SetValue(null, pair.Value);
                _status.Clear();
                TestRunnerNoThrottle.WritePreference("ApplicationIdleTime", _idleTime);
                TestRunnerNoThrottle.WritePreference("InteractionMode", _interactionMode);
                EditorSettings.enterPlayModeOptionsEnabled = _playOptionsEnabled;
                EditorSettings.enterPlayModeOptions = _playOptions;
                SessionState.SetBool("TestRunnerNoThrottle_TestRunActive", _throttleActive);
                SessionState.SetBool("TestRunnerNoThrottle_SettingsCaptured", _throttleCaptured);
                SessionState.SetInt("TestRunnerNoThrottle_PrevIdleTime", _savedIdle);
                SessionState.SetInt("TestRunnerNoThrottle_PrevInteractionMode", _savedMode);
                Jobs.Clear();
                foreach (var pair in _jobs)
                    Jobs.Add(pair.Key, pair.Value);
                SetCurrent(_currentJobId);
                typeof(TestJobManager).GetField("_lastPersistUnixMs", StaticPrivate).SetValue(null, _persistTime);
                SessionState.SetString("MCPForUnity.TestJobsV1", _jobSession);
                SessionState.SetString("MCPForUnity.CurrentTestJobIdV1", _currentJobSession);
                SessionState.SetString("MCPForUnity.TestAdmissionWriteV1", _admissionWriteSession);
            }
            finally
            {
                TestRunnerNoThrottle.LeaseRootForTests = _originalLeaseRoot;
                if (Directory.Exists(_ownedLeaseRoot))
                    Directory.Delete(_ownedLeaseRoot, true);
                TestRunnerNoThrottle.ReadPreference = _preferenceRead;
                TestRunnerNoThrottle.WritePreference = _preferenceWrite;
                TestRunnerNoThrottle.ApplyInteractionPreferences = _preferenceApply;
            }
            _stateCaptured = false;
        }

        [Test]
        public async Task ConfirmedNativeStopWithoutRunFinishedReleasesOriginalCallerAndSemaphore()
        {
            const string nativeGuid = "fedcba0987654321fedcba0987654321";
            JObject view = new JObject
            {
                ["registered"] = new JArray(),
                ["active"] = new JArray(),
                ["serialized_active"] = new JArray(),
                ["global_active"] = false,
            };
            var oldFactory = NativeTestRunControl.FactoryOverride;
            try
            {
                NativeTestRunControl.DisableForTests = false;
                NativeTestRunControl.FactoryOverride = (id, timeout) => new NativeTestRunControl(id, timeout, () => 10, () => view, _ => true);
                SetSchedule(_ =>
                {
                    view = new JObject
                    {
                        ["registered"] = new JArray(nativeGuid),
                        ["active"] = new JArray(nativeGuid),
                        ["serialized_active"] = new JArray(nativeGuid),
                        ["global_active"] = true,
                    };
                    return nativeGuid;
                });
                string id = TestJobManager.StartJob(TestMode.EditMode);
                var original = _runner.LastRun;
                Assert.IsFalse(original.IsCompleted);
                var control = TestJobManager.ControlFor(id);
                control.Request("user");
                view = new JObject
                {
                    ["registered"] = new JArray(),
                    ["active"] = new JArray(),
                    ["serialized_active"] = new JArray(),
                    ["global_active"] = false,
                };
                control.ObserveFinal(nativeGuid);
                typeof(TestJobManager).GetMethod("TickNativeControls", StaticPrivate).Invoke(null, null);
                Assert.IsFalse(original.IsCompleted, "A direct poll must retain the caller until an Editor monitor update.");
                Assert.IsTrue(TestJobManager.NativeAdmissionBlocked);
                typeof(TestJobManager).GetMethod("OnNativeControlEditorUpdate", StaticPrivate).Invoke(null, null);
                Assert.AreSame(
                    original,
                    await Task.WhenAny(original, Task.Delay(1000)),
                    "Confirmed stop without a result callback must release the waiting execution."
                );
                try
                {
                    await original;
                }
                catch (OperationCanceledException) { }
                catch (InvalidOperationException) { }
                Assert.AreEqual(TestJobStatus.Cancelled, Jobs[id].Status);
                var semaphore = (SemaphoreSlim)
                    typeof(TestRunnerService).GetField("_operationLock", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_service);
                Assert.AreEqual(1, semaphore.CurrentCount);
                Assert.IsNull(typeof(TestRunnerService).GetField("_trackedJobId", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_service));
                Assert.IsFalse(TestJobManager.NativeAdmissionBlocked);
            }
            finally
            {
                NativeTestRunControl.FactoryOverride = oldFactory;
                NativeTestRunControl.DisableForTests = true;
            }
        }

        [TestCase(TestMode.EditMode, false, EnterPlayModeOptions.None)]
        [TestCase(TestMode.PlayMode, false, EnterPlayModeOptions.None)]
        [TestCase(TestMode.PlayMode, true, EnterPlayModeOptions.DisableDomainReload)]
        [TestCase(TestMode.PlayMode, true, EnterPlayModeOptions.DisableSceneReload)]
        public void Execute_PreservesProjectReloadSemanticsAndAppliesStartupThrottling(TestMode mode, bool enabled, EnterPlayModeOptions options)
        {
            EditorSettings.enterPlayModeOptions = options;
            EditorSettings.enterPlayModeOptionsEnabled = enabled;
            bool expectedEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            var expectedOptions = EditorSettings.enterPlayModeOptions;
            bool? observedEnabled = null;
            EnterPlayModeOptions? observedOptions = null;
            int observedIdle = -1;
            int observedMode = -1;
            SetSchedule(_ =>
            {
                observedEnabled = EditorSettings.enterPlayModeOptionsEnabled;
                observedOptions = EditorSettings.enterPlayModeOptions;
                observedIdle = TestRunnerNoThrottle.ReadPreference("ApplicationIdleTime", 4);
                observedMode = TestRunnerNoThrottle.ReadPreference("InteractionMode", 0);
                throw new InvalidOperationException("startup-observed");
            });
            Assert.AreEqual("startup-observed", ObserveFailure(_service.RunTestsAsync(mode)).Message);
            Assert.AreEqual(expectedEnabled, observedEnabled, "Admission must retain project reload semantics.");
            Assert.AreEqual(expectedOptions, observedOptions, "The native scheduler must see the original project options.");
            Assert.AreEqual(0, observedIdle, "Both modes need background progress before RunStarted.");
            Assert.AreEqual(1, observedMode);
            Assert.AreEqual(expectedEnabled, EditorSettings.enterPlayModeOptionsEnabled);
            Assert.AreEqual(expectedOptions, EditorSettings.enterPlayModeOptions);
            Assert.AreEqual(_idleTime, TestRunnerNoThrottle.ReadPreference("ApplicationIdleTime", 4));
            Assert.AreEqual(_interactionMode, TestRunnerNoThrottle.ReadPreference("InteractionMode", 0));
        }

        [Test]
        public void ThrottlingRestore_PreservesManualPreferenceChanges()
        {
            TestRunnerNoThrottle.ApplyNoThrottlingPreemptive();
            TestRunnerNoThrottle.WritePreference("ApplicationIdleTime", 12);
            TestRunnerNoThrottle.WritePreference("InteractionMode", 2);
            TestRunnerNoThrottle.RestoreThrottling();
            Assert.AreEqual(12, TestRunnerNoThrottle.ReadPreference("ApplicationIdleTime", 4));
            Assert.AreEqual(2, TestRunnerNoThrottle.ReadPreference("InteractionMode", 0));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ResultCallbackRetainsBackgroundProgressUntilNativeResourcesRelease(bool error)
        {
            const string id = "1234567890abcdef1234567890abcdef";
            const string guid = "fedcba0987654321fedcba0987654321";
            var view = new JObject
            {
                ["registered"] = new JArray(guid),
                ["active"] = new JArray(guid),
                ["serialized_active"] = new JArray(guid),
                ["global_active"] = true,
            };
            using var control = new NativeTestRunControl(id, 0, () => 10, () => view, _ => true);
            control.BindGuid(guid);
            Jobs[id] = new TestJob
            {
                JobId = id,
                Status = TestJobStatus.Succeeded,
                Control = control,
            };
            TestRunnerNoThrottle.ApplyNoThrottlingPreemptive();
            // Controlled native hosts may release the automatic observer to isolate preferences.
            // Exercise the production callback implementation without registering a native observer.
            var callbackType = typeof(TestRunnerNoThrottle).GetNestedType("TestCallbacks", BindingFlags.NonPublic);
            var callbacks = (IErrorCallbacks)Activator.CreateInstance(callbackType, true);
            if (error)
                callbacks.OnError("owned fixture error");
            else
                callbacks.RunFinished(null);
            Assert.AreEqual(0, TestRunnerNoThrottle.ReadPreference("ApplicationIdleTime", 4));
            Assert.AreEqual(1, TestRunnerNoThrottle.ReadPreference("InteractionMode", 0));
            Assert.IsTrue(TestJobManager.NativeAdmissionBlocked);

            view = new JObject
            {
                ["registered"] = new JArray(),
                ["active"] = new JArray(),
                ["serialized_active"] = new JArray(),
                ["global_active"] = false,
            };
            control.Tick();
            TestRunnerNoThrottle.RestoreAfterRun();
            Assert.AreEqual(0, TestRunnerNoThrottle.ReadPreference("ApplicationIdleTime", 4), "Idle alone cannot release native ownership.");
            control.ObserveFinal(guid);
            Assert.IsTrue(TestJobManager.NativeAdmissionBlocked, "The final callback cannot admit a replacement reentrantly.");
            control.Tick();
            TestRunnerNoThrottle.RestoreAfterRun();
            Assert.IsTrue(TestJobManager.NativeAdmissionBlocked, "Direct ticks cannot release native resources.");
            Assert.AreEqual(0, TestRunnerNoThrottle.ReadPreference("ApplicationIdleTime", 4));
            control.NoteEditorUpdate();
            control.TickFromEditorUpdate();
            TestRunnerNoThrottle.RestoreAfterRun();
            Assert.IsFalse(TestJobManager.NativeAdmissionBlocked);
            Assert.AreEqual(_idleTime, TestRunnerNoThrottle.ReadPreference("ApplicationIdleTime", 4));
            Assert.AreEqual(_interactionMode, TestRunnerNoThrottle.ReadPreference("InteractionMode", 0));
        }

        [Test]
        public void ApiRelease_DestroysOwnedApiAndIsIdempotentBeforeDispose()
        {
            var release = typeof(TestRunnerService).GetMethod("ReleaseApi", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(release);
            release.Invoke(_service, null);
            Assert.IsTrue(_api == null, "The owned HideAndDontSave API must be explicitly destroyed.");
            Assert.IsFalse((bool)typeof(TestRunnerService).GetField("_disposed", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(_service));
            Assert.DoesNotThrow(() => release.Invoke(_service, null));
            Assert.DoesNotThrow(() => _service.Dispose());
        }

        [Test]
        public async Task ApiRelease_PreservesActivePlayModeCallerAndSettingsUntilTerminalCallback()
        {
            EditorSettings.enterPlayModeOptionsEnabled = false;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.None;
            SetSchedule(_ => "active-play-mode");
            var run = _service.RunTestsAsync(TestMode.PlayMode);
            Assert.IsFalse(run.IsCompleted);
            Assert.IsFalse(PlayModeOptionsGuard.IsPending, "Default admission does not change project settings.");
            bool optionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            var options = EditorSettings.enterPlayModeOptions;
            int idle = TestRunnerNoThrottle.ReadPreference("ApplicationIdleTime", 4);
            int interaction = TestRunnerNoThrottle.ReadPreference("InteractionMode", 0);
            var lifetime = (CancellationTokenSource)
                typeof(TestRunnerService).GetField("_lifetimeCancellation", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(_service);

            typeof(TestRunnerService).GetMethod("ReleaseApi", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(_service, null);

            Assert.IsTrue(_api == null);
            Assert.IsFalse(run.IsCompleted);
            Assert.IsFalse(lifetime.IsCancellationRequested);
            Assert.IsFalse(TestRunnerService.HasRetiredRun);
            Assert.IsTrue(TestRunStatus.IsRunning);
            Assert.IsFalse(PlayModeOptionsGuard.IsPending);
            Assert.AreEqual(optionsEnabled, EditorSettings.enterPlayModeOptionsEnabled);
            Assert.AreEqual(options, EditorSettings.enterPlayModeOptions);
            Assert.AreEqual(idle, TestRunnerNoThrottle.ReadPreference("ApplicationIdleTime", 4));
            Assert.AreEqual(interaction, TestRunnerNoThrottle.ReadPreference("InteractionMode", 0));

            _service.RunFinished(null);
            await run;
            Assert.IsFalse(PlayModeOptionsGuard.IsPending);
        }

        [Test]
        public void ExecuteFailure_DoesNotLeaveServiceBusyAndAllowsRetry()
        {
            int calls = 0;
            SetSchedule(_ => throw new InvalidOperationException("schedule-failure-" + ++calls));
            var first = _service.RunTestsAsync(TestMode.EditMode);
            Assert.AreEqual("schedule-failure-1", ObserveFailure(first).Message);
            Assert.IsNull(typeof(TestRunnerService).GetField("_runCompletionSource", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(_service));
            var second = _service.RunTestsAsync(TestMode.EditMode);
            Assert.AreEqual("schedule-failure-2", ObserveFailure(second).Message);
            Assert.AreEqual(2, calls);
        }

        [Test]
        public async Task QueuedWaiterCannotReleaseNativeOwnershipAcquiredBeforeItContinues()
        {
            var gate = (SemaphoreSlim)typeof(TestRunnerService).GetField("_operationLock", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(_service);
            gate.Wait();
            const string guid = "fedcba0987654321fedcba0987654321";
            var idle = new JObject
            {
                ["global_active"] = false,
                ["registered"] = new JArray(),
                ["active"] = new JArray(),
                ["serialized_active"] = new JArray(),
            };
            var originalFactory = NativeTestRunControl.FactoryOverride;
            try
            {
                NativeTestRunControl.DisableForTests = false;
                NativeTestRunControl.FactoryOverride = (id, timeout) => new NativeTestRunControl(id, timeout, () => 10, () => idle, _ => true);
                string id = TestJobManager.StartJob(TestMode.EditMode);
                var control = TestJobManager.ControlFor(id);
                control.MarkExecuting();
                control.BindGuid(guid);
                gate.Release();
                await ExpectFailure(_runner.LastRun, "already executing or unknown");
                Assert.IsTrue(TestJobManager.NativeAdmissionBlocked);
                Assert.IsTrue((bool)control.State["native_invoked"]);
                Assert.AreEqual(guid, control.NativeGuid);
                control.ObserveFinal(guid);
                InvokeJobManager("OnNativeControlEditorUpdate");
                Assert.IsFalse(TestJobManager.NativeAdmissionBlocked);
            }
            finally
            {
                NativeTestRunControl.FactoryOverride = originalFactory;
            }
        }

        [Test]
        public void TrackedDispatchWithoutGuidControlRemainsFencedUntilTerminalCallback()
        {
            int dispatches = 0;
            SetSchedule(_ =>
            {
                dispatches++;
                throw new InvalidOperationException("Native dispatch outcome unknown.");
            });
            string id = TestJobManager.StartJob(TestMode.EditMode);
            Assert.AreEqual("Native dispatch outcome unknown.", ObserveFailure(_runner.LastRun).Message);
            typeof(TestJobManager).GetMethod("FinalizeFromTask", StaticPrivate).Invoke(null, new object[] { id, _runner.LastRun });
            Assert.AreEqual(TestJobStatus.Failed, Jobs[id].Status);
            Assert.IsNull(TestJobManager.CurrentJobId);
            Assert.AreEqual(id, SessionState.GetString(RetiredRunSessionKey, ""));
            Assert.Throws<InvalidOperationException>(() => TestJobManager.StartJob(TestMode.EditMode));
            Assert.AreEqual(1, dispatches);
            _service.OnError("Late native terminal callback");
            Assert.IsFalse(TestRunnerService.HasRetiredRun);
        }

        [Test]
        public void PlayModeExecuteFailure_RestoresThrottleAndPlayModeOptions()
        {
            TestRunnerNoThrottle.WritePreference("ApplicationIdleTime", 17);
            TestRunnerNoThrottle.WritePreference("InteractionMode", 2);
            SetSchedule(_ => throw new InvalidOperationException("schedule-failure"));
            var run = _service.RunTestsAsync(TestMode.PlayMode);
            Assert.AreEqual("schedule-failure", ObserveFailure(run).Message);
            Assert.AreEqual(17, TestRunnerNoThrottle.ReadPreference("ApplicationIdleTime", 4));
            Assert.AreEqual(2, TestRunnerNoThrottle.ReadPreference("InteractionMode", 0));
            Assert.AreEqual(_playOptionsEnabled, EditorSettings.enterPlayModeOptionsEnabled);
            Assert.AreEqual(_playOptions, EditorSettings.enterPlayModeOptions);
            Assert.IsFalse(TestRunStatus.IsRunning);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SourceFreshnessAdmissionChecksTheTokenImmediatelyBeforeNativeExecution(bool current)
        {
            int invoked = 0;
            string checkedToken = null;
            _service.SourceAdmissionForTests = (token, cancellation) =>
            {
                checkedToken = token;
                return Task.FromResult(current);
            };
            SetSchedule(_ =>
            {
                invoked++;
                throw new InvalidOperationException("native-execution-witness");
            });
            var run = _service.RunTestsAsync(TestMode.EditMode, new TestFilterOptions { RequireSourceFreshness = true, SourceToken = new string('a', 64) });
            string message = ObserveFailure(run).Message;
            Assert.AreEqual(new string('a', 64), checkedToken);
            Assert.AreEqual(current ? 1 : 0, invoked);
            StringAssert.Contains(current ? "native-execution-witness" : "source_freshness_changed", message);
            Assert.IsFalse(TestRunStatus.IsRunning);
        }

        [TestCase("stale", "source_freshness_changed")]
        [TestCase("save_false", "Failed to save dirty scene")]
        [TestCase("save_throws", "fixture save failed")]
        [TestCase("source_changed_on_save", "source_freshness_changed")]
        [TestCase("untitled", "native-execution-witness")]
        [TestCase("preserve", "pending edits")]
        [TestCase("save_untitled", "Save untitled dirty scenes")]
        public async Task PublicRunChecksSourceBeforeSavingAndRejectsFailedPreparation(string scenario, string expectedError)
        {
            const string prefix = "TestRunAdmissionScene";
            var path = AssetDatabase.GenerateUniqueAssetPath("Assets/" + prefix + ".unity");
            var fixture = new PrefabTestSceneFixture();
            fixture.PrepareRunnerBootstrap();
            try
            {
                var owned = fixture.Create(prefix, "");
                bool named = scenario != "untitled" && scenario != "save_untitled";
                if (named)
                    Assert.IsTrue(EditorSceneManager.SaveScene(owned, path));
                Assert.IsTrue(EditorSceneManager.MarkSceneDirty(owned));
                int observations = 0,
                    saves = 0,
                    executions = 0;
                string token = new string('a', 64);
                _service.SourceAdmissionForTests = (received, _) =>
                {
                    Assert.AreEqual(token, received);
                    observations++;
                    return Task.FromResult(scenario != "stale" && (scenario != "source_changed_on_save" || saves == 0));
                };
                _service.SaveSceneForTests = scene =>
                {
                    if (scene != owned)
                        return true;
                    saves++;
                    if (scenario == "save_throws")
                        throw new IOException("fixture save failed");
                    return scenario != "save_false" && EditorSceneManager.SaveScene(scene);
                };
                SetSchedule(_ =>
                {
                    executions++;
                    throw new InvalidOperationException("native-execution-witness");
                });
                var parameters = new JObject { ["source_token"] = token };
                if (scenario == "preserve" || scenario == "save_untitled")
                    parameters["mode"] = new JObject { ["name"] = "EditMode", ["scene_save_policy"] = scenario == "preserve" ? "preserve" : "save" };
                var reply = JObject.FromObject(await MCPForUnity.Editor.Tools.RunTests.HandleCommand(parameters));
                Assert.IsTrue((bool)reply["success"], reply.ToString());
                StringAssert.Contains(expectedError, ObserveFailure(_runner.LastRun).Message);
                Assert.AreEqual(scenario == "stale" || scenario == "preserve" || !named ? 0 : 1, saves);
                if (named)
                    Assert.AreEqual(scenario == "source_changed_on_save" ? 2 : 1, observations);
                Assert.AreEqual(scenario == "untitled" ? 1 : 0, executions);
                Assert.AreEqual(scenario != "source_changed_on_save", owned.isDirty);
                if (scenario != "stale")
                {
                    var job = Jobs[(string)reply["data"]["job_id"]];
                    var preparation = JObject.FromObject(TestJobManager.ToSerializable(job, false, false))["scene_preparation"];
                    var handle = UnityJsonSerializer.SceneHandle(owned);
                    var row = preparation["scenes"].Single(item => JToken.DeepEquals(item["handle"], handle));
                    Assert.AreEqual(JTokenType.Integer, row["handle"].Type);
                    Assert.AreEqual(owned.path, (string)row["path"]);
                    string outcome = scenario switch
                    {
                        "source_changed_on_save" => "saved",
                        "untitled" => "skipped_untitled",
                        "save_false" or "save_throws" => "save_unconfirmed",
                        _ => "untouched",
                    };
                    Assert.AreEqual(outcome, (string)row["outcome"]);
                }
            }
            finally
            {
                fixture.Close();
                if (scenario != "untitled")
                    AssetDatabase.DeleteAsset(path);
                fixture.RestoreRunnerBootstrap();
            }
        }

        [TestCase("queued")]
        [TestCase("after_first_save")]
        [TestCase("within_budget")]
        public async Task ExpiredInitializationCannotSaveScenesWithoutSourceChecks(string expiry)
        {
            const string prefix = "TestRunSaveDeadline";
            var firstFixture = new PrefabTestSceneFixture();
            var secondFixture = new PrefabTestSceneFixture();
            string firstPath = AssetDatabase.GenerateUniqueAssetPath("Assets/" + prefix + "A.unity");
            string secondPath = AssetDatabase.GenerateUniqueAssetPath("Assets/" + prefix + "B.unity");
            firstFixture.PrepareRunnerBootstrap();
            try
            {
                var first = firstFixture.Create(prefix, "A");
                Assert.IsTrue(EditorSceneManager.SaveScene(first, firstPath));
                var second = secondFixture.Create(prefix, "B");
                Assert.IsTrue(EditorSceneManager.SaveScene(second, secondPath));
                Assert.IsTrue(EditorSceneManager.MarkSceneDirty(first));
                Assert.IsTrue(EditorSceneManager.MarkSceneDirty(second));

                var gate = (SemaphoreSlim)
                    typeof(TestRunnerService).GetField("_operationLock", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(_service);
                Assert.IsTrue(gate.Wait(0));
                string id = TestJobManager.StartJob(TestMode.EditMode, new TestFilterOptions { SceneSavePolicy = "save" }, initTimeoutMs: 60000);
                void Expire() => Jobs[id].StartedUnixMs -= 120000;
                if (expiry == "queued")
                    Expire();
                int executions = 0;
                SetSchedule(_ =>
                {
                    executions++;
                    throw new InvalidOperationException("native-execution-witness");
                });
                _service.SaveSceneForTests = scene =>
                {
                    if (scene != first && scene != second)
                        throw new AssertionException("Unexpected dirty scene.");
                    bool saved = EditorSceneManager.SaveScene(scene);
                    if (expiry == "after_first_save" && scene == first)
                        Expire();
                    return saved;
                };
                gate.Release();
                await ExpectFailure(_runner.LastRun, expiry == "within_budget" ? "native-execution-witness" : "Test job failed to initialize");
                Assert.AreEqual(expiry == "queued", first.isDirty, "A job that expired in the queue cannot save any scene.");
                Assert.AreEqual(expiry != "within_budget", second.isDirty, "Every save needs a fresh admission check.");
                Assert.AreEqual(expiry == "within_budget" ? 1 : 0, executions);
            }
            finally
            {
                secondFixture.Close();
                firstFixture.Close();
                AssetDatabase.DeleteAsset(firstPath);
                AssetDatabase.DeleteAsset(secondPath);
                firstFixture.RestoreRunnerBootstrap();
            }
        }

        [Test]
        public async Task ExplicitSaveReportsTheFirstSavedSceneWhenTheSecondSaveFails()
        {
            const string prefix = "TestRunPartialSave";
            var firstFixture = new PrefabTestSceneFixture();
            var secondFixture = new PrefabTestSceneFixture();
            string firstPath = AssetDatabase.GenerateUniqueAssetPath("Assets/" + prefix + "A.unity");
            string secondPath = AssetDatabase.GenerateUniqueAssetPath("Assets/" + prefix + "B.unity");
            firstFixture.PrepareRunnerBootstrap();
            try
            {
                var first = firstFixture.Create(prefix, "A");
                Assert.IsTrue(EditorSceneManager.SaveScene(first, firstPath));
                var second = secondFixture.Create(prefix, "B");
                Assert.IsTrue(EditorSceneManager.SaveScene(second, secondPath));
                Assert.IsTrue(EditorSceneManager.MarkSceneDirty(first));
                Assert.IsTrue(EditorSceneManager.MarkSceneDirty(second));
                _service.SourceAdmissionForTests = (_, _) => Task.FromResult(true);
                _service.SaveSceneForTests = scene => scene == first && EditorSceneManager.SaveScene(scene);
                SetSchedule(_ => throw new AssertionException("Failed scene preparation reached native execution."));
                var parameters = new JObject
                {
                    ["source_token"] = new string('a', 64),
                    ["mode"] = new JObject { ["name"] = "EditMode", ["scene_save_policy"] = "save" },
                };
                var reply = JObject.FromObject(await MCPForUnity.Editor.Tools.RunTests.HandleCommand(parameters));
                Assert.IsTrue((bool)reply["success"], reply.ToString());
                StringAssert.Contains(secondPath, ObserveFailure(_runner.LastRun).Message);
                var job = Jobs[(string)reply["data"]["job_id"]];
                var preparation = JObject.FromObject(TestJobManager.ToSerializable(job, false, false))["scene_preparation"];
                Assert.AreEqual("save", (string)preparation["policy"]);
                var rows = preparation["scenes"].ToDictionary(row => (string)row["path"], row => (string)row["outcome"]);
                Assert.AreEqual("saved", rows[firstPath]);
                Assert.AreEqual("save_unconfirmed", rows[secondPath]);
                Assert.IsFalse(first.isDirty);
                Assert.IsTrue(second.isDirty);
            }
            finally
            {
                secondFixture.Close();
                firstFixture.Close();
                AssetDatabase.DeleteAsset(firstPath);
                AssetDatabase.DeleteAsset(secondPath);
                firstFixture.RestoreRunnerBootstrap();
            }
        }

        [Test]
        public async Task SourceObservationIgnoresUnrelatedNativeCallbacks()
        {
            var observation = new TaskCompletionSource<bool>();
            _service.SourceAdmissionForTests = (_, _) => observation.Task;
            string id = TestJobManager.StartJob(TestMode.EditMode, new TestFilterOptions { RequireSourceFreshness = true, SourceToken = new string('c', 64) });
            try
            {
                _service.RunStarted(null);
                _service.OnError("unrelated-native-error");
                _service.RunFinished(null);
                Assert.AreEqual(id, TestJobManager.CurrentJobId);
                Assert.IsFalse(Jobs[id].ExecutionStarted);
                Assert.AreEqual(TestJobStatus.Running, Jobs[id].Status);
            }
            finally
            {
                observation.TrySetResult(false);
            }
            await ExpectFailure(_runner.LastRun, "source_freshness_changed");
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task RunDeadlineWinsRegardlessOfSourceCompletionOrder(bool settleFirst)
        {
            var original = NativeTestRunControl.FactoryOverride;
            double clock = 10;
            var idle = new JObject
            {
                ["global_active"] = false,
                ["registered"] = new JArray(),
                ["active"] = new JArray(),
                ["serialized_active"] = new JArray(),
            };
            var pending = new TaskCompletionSource<bool>();
            try
            {
                NativeTestRunControl.DisableForTests = false;
                NativeTestRunControl.FactoryOverride = (id, timeout) => new NativeTestRunControl(id, timeout, () => clock, () => idle, _ => true);
                _service.SourceAdmissionForTests = (_, _) => pending.Task;
                string id = TestJobManager.StartJob(
                    TestMode.EditMode,
                    new TestFilterOptions { RequireSourceFreshness = true, SourceToken = new string('a', 64) },
                    runTimeoutMs: 1000
                );
                clock += 2;
                TestJobManager.ControlFor(id).Tick();
                if (settleFirst)
                    InvokeJobManager("OnNativeControlEditorUpdate");
                pending.TrySetResult(true);
                try
                {
                    await _runner.LastRun;
                }
                catch (InvalidOperationException) { }
                InvokeJobManager("OnNativeControlEditorUpdate");
                Assert.AreEqual("deadline_exceeded", TestJobManager.GetJob(id).CompletionKind);
            }
            finally
            {
                pending.TrySetResult(false);
                NativeTestRunControl.FactoryOverride = original;
            }
        }

        [TestCase("initialization")]
        [TestCase("initialization_with_control")]
        [TestCase("run")]
        public void PersistenceCannotExtendNativeStartDeadline(string deadline)
        {
            var write = TestJobManager.WriteHistory;
            var original = NativeTestRunControl.FactoryOverride;
            double clock = 10;
            bool injected = false;
            int executions = 0;
            bool controlled = deadline != "initialization";
            var idle = new JObject
            {
                ["global_active"] = false,
                ["registered"] = new JArray(),
                ["active"] = new JArray(),
                ["serialized_active"] = new JArray(),
            };
            try
            {
                NativeTestRunControl.DisableForTests = !controlled;
                NativeTestRunControl.FactoryOverride = (id, timeout) => new NativeTestRunControl(id, timeout, () => clock, () => idle, _ => true);
                SetSchedule(_ =>
                {
                    executions++;
                    throw new InvalidOperationException("unexpected native execution");
                });
                TestJobManager.WriteHistory = (key, json) =>
                {
                    write(key, json);
                    var job = JObject.Parse(json)["jobs"].Single();
                    if (
                        injected
                        || (string)job["run_admission"]?["phase"] != "executing"
                        || controlled && (bool?)job["native_control"]?["native_invoked"] != true
                    )
                        return;
                    injected = true;
                    if (deadline == "run")
                        clock += 2;
                    else
                        Jobs[(string)job["job_id"]].StartedUnixMs -= 120000;
                };
                string id = TestJobManager.StartJob(TestMode.EditMode, initTimeoutMs: 60000, runTimeoutMs: controlled ? 1000 : 0);
                Assert.IsTrue(injected);
                Assert.Zero(executions, "A persistence fence cannot authorize dispatch after expiry.");
                StringAssert.Contains(deadline == "run" ? "deadline" : "failed to initialize", ObserveFailure(_runner.LastRun).Message);
                // No Editor update or delayed task finalizer before recovering the saved record.
                Jobs.Clear();
                SetCurrent(null);
                InvokeJobManager("TryRestoreFromSessionState");
                InvokeJobManager("RestoreRunningJobCallbacks");
                Assert.IsNull(TestJobManager.CurrentJobId);
                Assert.AreEqual(TestJobStatus.Failed, Jobs[id].Status);
                if (controlled)
                {
                    InvokeJobManager("OnNativeControlEditorUpdate");
                    Assert.IsFalse(TestJobManager.NativeAdmissionBlocked);
                    Assert.IsFalse((bool)Jobs[id].NativeControl["native_invoked"]);
                    if (deadline == "run")
                        Assert.AreEqual("deadline_exceeded", Jobs[id].CompletionKind);
                }
                Assert.IsFalse(TestRunnerService.HasRetiredRun);
                Assert.IsFalse(TestRunStatus.IsRunning);
            }
            finally
            {
                TestJobManager.WriteHistory = write;
                NativeTestRunControl.FactoryOverride = original;
            }
        }

        [Test]
        public async Task SourceAdmissionUsesJobDeadlineAndNamesTheTimedOutPhase()
        {
            int executions = 0;
            _service.SourceAdmissionForTests = async (_, cancellation) =>
            {
                await Task.Delay(5000, cancellation);
                return true;
            };
            SetSchedule(_ =>
            {
                executions++;
                return "unexpected";
            });
            TestJobManager.StartJob(
                TestMode.EditMode,
                new TestFilterOptions { RequireSourceFreshness = true, SourceToken = new string('d', 64) },
                initTimeoutMs: 200
            );
            var run = _runner.LastRun;
            Assert.AreSame(run, await Task.WhenAny(run, Task.Delay(3000)));
            try
            {
                await run;
                Assert.Fail("Expected the source scan to hit the initialization deadline.");
            }
            catch (TimeoutException error)
            {
                StringAssert.Contains("source freshness verification", error.Message);
                StringAssert.Contains("200ms", error.Message);
            }
            Assert.AreEqual(0, executions);
            Assert.IsFalse(TestRunnerService.HasRetiredRun);
        }

        [Test]
        public async Task ClearingDuringSourceObservationCancelsTheScanWithoutQuarantiningNativeExecution()
        {
            var observation = new TaskCompletionSource<bool>();
            CancellationToken scan = default;
            int executions = 0;
            _service.SourceAdmissionForTests = (_, cancellation) =>
            {
                scan = cancellation;
                return observation.Task;
            };
            SetSchedule(_ =>
            {
                executions++;
                return "unexpected";
            });
            TestJobManager.StartJob(TestMode.EditMode, new TestFilterOptions { RequireSourceFreshness = true, SourceToken = new string('d', 64) });
            try
            {
                Assert.IsTrue(TestJobManager.ClearStuckJob());
                Assert.IsTrue(scan.IsCancellationRequested);
                Assert.IsFalse(TestRunnerService.HasRetiredRun);
            }
            finally
            {
                observation.TrySetResult(true);
            }
            await ExpectFailure(_runner.LastRun, "Job cleared manually");
            Assert.Zero(executions);
        }

        [Test]
        public async Task ReloadThatStartsDuringSourceObservationBlocksNativeExecution()
        {
            var pending = typeof(EditorStateCache).GetField("_domainReloadPending", StaticPrivate);
            bool wasPending = (bool)pending.GetValue(null);
            int executions = 0;
            SetSchedule(_ =>
            {
                executions++;
                throw new InvalidOperationException("unexpected-execution");
            });
            _service.SourceAdmissionForTests = (_, _) =>
            {
                pending.SetValue(null, true);
                return Task.FromResult(true);
            };
            try
            {
                TestJobManager.StartJob(TestMode.EditMode, new TestFilterOptions { RequireSourceFreshness = true, SourceToken = new string('e', 64) });
                await ExpectFailure(_runner.LastRun, "blocked before native dispatch");
                Assert.Zero(executions);
            }
            finally
            {
                pending.SetValue(null, wasPending);
            }
        }

        [Test]
        public async Task SourceFreshnessAdmissionCannotExecuteAfterDisposalDuringObservation()
        {
            int invoked = 0;
            var observation = new TaskCompletionSource<bool>();
            _service.SourceAdmissionForTests = (_, cancellation) => observation.Task;
            SetSchedule(_ =>
            {
                invoked++;
                return "must-not-execute";
            });
            var run = _service.RunTestsAsync(TestMode.EditMode, new TestFilterOptions { RequireSourceFreshness = true, SourceToken = new string('b', 64) });
            _service.Dispose();
            observation.SetResult(true);
            try
            {
                await run;
                Assert.Fail("A disposed observer admitted a native run.");
            }
            catch (ObjectDisposedException) { }
            Assert.AreEqual(0, invoked);
            Assert.IsFalse(TestRunStatus.IsRunning);
        }

        private void SetSchedule(Func<ExecutionSettings, string> schedule)
        {
            var field = typeof(TestRunnerApi).GetField("ScheduleJob", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(field, "The pinned Unity Test Framework must expose its scheduling seam.");
            field.SetValue(_api, schedule);
        }

        [Test]
        public async Task ClearedRun_RejectsReplacementUntilOldTerminalCallback()
        {
            SetSchedule(_ => "scheduled-old");
            string oldId = TestJobManager.StartJob(TestMode.EditMode);
            Task<TestRunResult> oldRun = _runner.LastRun;
            Assert.IsTrue(TestJobManager.ClearStuckJob());
            await ExpectFailure(oldRun, "Job cleared manually");
            Assert.IsTrue(TestRunnerService.RetiredRunHasLiveOwner);
            Assert.AreEqual("recoverable", TestRunnerService.RetiredRunRecoveryDetails.Mode);
            Assert.Throws<InvalidOperationException>(() => TestJobManager.StartJob(TestMode.EditMode));
            Assert.AreEqual(1, Jobs.Count, "Rejected requests must not reserve hidden queued jobs.");
            _service.RunStarted(null);
            _service.RunFinished(null);
            Assert.AreEqual(TestJobStatus.Failed, Jobs[oldId].Status);
            Assert.IsFalse(TestRunnerService.HasRetiredRun);

            SetSchedule(_ => throw new InvalidOperationException("retry-reached-scheduler"));
            Assert.AreEqual("retry-reached-scheduler", ObserveFailure(_service.RunTestsAsync(TestMode.EditMode)).Message);
        }

        [Test]
        public async Task InitializationTimeout_SettlesCallerRejectsQueuedJobsAndRecovers()
        {
            int schedules = 0;
            SetSchedule(_ => "scheduled-" + ++schedules);
            string oldId = TestJobManager.StartJob(TestMode.EditMode, initTimeoutMs: 1000);
            Task<TestRunResult> oldRun = _runner.LastRun;
            var queuedDiscovery = _service.GetTestsAsync(TestMode.EditMode);
            Assert.IsFalse(queuedDiscovery.IsCompleted);
            Jobs[oldId].StartedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 2000;
            Assert.AreEqual(TestJobStatus.Failed, TestJobManager.GetJob(oldId).Status);
            await ExpectFailure(oldRun, "Test job failed to initialize");
            await ExpectFailure(queuedDiscovery, "has not stopped");
            Assert.IsNull(TestJobManager.CurrentJobId);
            Assert.IsFalse(TestRunStatus.IsRunning);
            Assert.Throws<InvalidOperationException>(() => TestJobManager.StartJob(TestMode.EditMode));
            await ExpectFailure(_service.RunTestsAsync(TestMode.EditMode), "has not stopped");
            await ExpectFailure(_service.GetTestsAsync(TestMode.EditMode), "has not stopped");
            Assert.AreEqual(1, schedules);
            Assert.AreEqual(1, Jobs.Count);
            _service.RunStarted(null);
            _service.RunFinished(null);
            Assert.AreEqual(TestJobStatus.Failed, Jobs[oldId].Status);
            Assert.IsFalse(TestRunnerService.HasRetiredRun);

            string newId = TestJobManager.StartJob(TestMode.EditMode);
            _service.RunFinished(null);
            await _runner.LastRun;
            Assert.AreEqual(2, schedules);
            Assert.AreEqual(TestJobStatus.Succeeded, Jobs[newId].Status);
        }

        [Test]
        public async Task RetiredRun_ReloadRestoresQuarantineAndTerminalCallbackAllowsRetry()
        {
            SetSchedule(_ => "old");
            string oldId = TestJobManager.StartJob(TestMode.EditMode);
            Assert.IsTrue(TestJobManager.ClearStuckJob());
            await ExpectFailure(_runner.LastRun, "Job cleared manually");
            _service.Dispose();
            typeof(MCPServiceLocator).GetField("_testRunnerService", StaticPrivate).SetValue(null, null);
            typeof(TestRunnerService).GetField("_activeRunOwner", StaticPrivate).SetValue(null, null);
            Assert.IsFalse(TestRunnerService.RetiredRunHasLiveOwner);
            Assert.AreEqual("unknown", TestRunnerService.RetiredRunRecoveryDetails.Mode);
            Assert.AreEqual("test_callback_owner_unavailable", TestRunnerService.RetiredRunRecoveryDetails.Reason);
            typeof(TestJobManager).GetMethod("RestoreRunningJobCallbacks", StaticPrivate).Invoke(null, null);
            _service = (TestRunnerService)typeof(MCPServiceLocator).GetField("_testRunnerService", StaticPrivate).GetValue(null);
            Assert.IsNotNull(_service, "The reload hook must register callbacks even when the persisted manager job is failed.");
            Assert.IsTrue(TestRunnerService.RetiredRunHasLiveOwner);
            Assert.AreEqual("recoverable", TestRunnerService.RetiredRunRecoveryDetails.Mode);
            _runner = new CapturingRunner(_service);
            MCPServiceLocator.Register<ITestRunnerService>(_runner);
            _api = (TestRunnerApi)typeof(TestRunnerService).GetField("_testRunnerApi", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(_service);
            Assert.Throws<InvalidOperationException>(() => TestJobManager.StartJob(TestMode.EditMode));
            _service.OnError("old-native-run-stopped");
            Assert.IsFalse(TestRunnerService.HasRetiredRun);
            Assert.AreEqual(TestJobStatus.Failed, Jobs[oldId].Status);
            SetSchedule(_ => throw new InvalidOperationException("reload-retry-reached-scheduler"));
            Assert.AreEqual("reload-retry-reached-scheduler", ObserveFailure(_service.RunTestsAsync(TestMode.EditMode)).Message);
        }

        [Test]
        public async Task RetiredRun_LateCallbacksPreserveReplacementStateAndSettings()
        {
            SetSchedule(_ => "old");
            TestJobManager.StartJob(TestMode.EditMode);
            Assert.IsTrue(TestJobManager.ClearStuckJob());
            await ExpectFailure(_runner.LastRun, "Job cleared manually");
            var replacement = new TestJob
            {
                JobId = "replacement",
                Status = TestJobStatus.Running,
                TotalTests = 7,
                CompletedTests = 3,
            };
            Jobs.Add(replacement.JobId, replacement);
            SetCurrent(replacement.JobId);
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
            _service.RunStarted(null);
            _service.RunFinished(null);
            Assert.AreEqual(
                "7/3/Running/replacement",
                $"{replacement.TotalTests}/{replacement.CompletedTests}/{replacement.Status}/{TestJobManager.CurrentJobId}"
            );
            Assert.IsTrue(EditorSettings.enterPlayModeOptionsEnabled);
            Assert.AreEqual(EnterPlayModeOptions.DisableDomainReload, EditorSettings.enterPlayModeOptions);
        }

        [Test]
        public async Task RetireJob_MismatchedIdAndDuplicateCallsDoNotChangeAnotherOwner()
        {
            SetSchedule(_ => "old");
            string id = TestJobManager.StartJob(TestMode.EditMode);
            Task<TestRunResult> run = _runner.LastRun;
            TestRunnerService.RetireJob("different-job", "wrong");
            Assert.IsFalse(run.IsCompleted);
            Assert.IsFalse(TestRunnerService.HasRetiredRun);
            TestJobManager.ClearStuckJob();
            TestRunnerService.RetireJob(id, "duplicate");
            await ExpectFailure(run, "Job cleared manually");
            Assert.AreEqual(id, SessionState.GetString(RetiredRunSessionKey, string.Empty));
            SessionState.SetString(RetiredRunSessionKey, "newer-marker");
            _service.RunFinished(null);
            Assert.AreEqual("newer-marker", SessionState.GetString(RetiredRunSessionKey, string.Empty));
        }

        [Test]
        public void InitializationTimeout_WithoutOwnedRunDoesNotCreateServiceOrQuarantine()
        {
            typeof(TestRunnerService).GetField("_activeRunOwner", StaticPrivate).SetValue(null, null);
            typeof(MCPServiceLocator).GetField("_testRunnerService", StaticPrivate).SetValue(null, null);
            var job = new TestJob
            {
                JobId = "unowned",
                Status = TestJobStatus.Running,
                StartedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 100,
                InitTimeoutMs = 1,
            };
            Jobs.Add(job.JobId, job);
            SetCurrent(job.JobId);
            Assert.AreEqual(TestJobStatus.Failed, TestJobManager.GetJob(job.JobId).Status);
            Assert.IsNull(typeof(MCPServiceLocator).GetField("_testRunnerService", StaticPrivate).GetValue(null));
            Assert.IsFalse(TestRunnerService.HasRetiredRun);
        }

        [Test]
        public async Task RetiredRun_DropsLateResultAdaptorsWithoutMaterializingThem()
        {
            SetSchedule(_ => "old");
            TestJobManager.StartJob(TestMode.EditMode);
            TestJobManager.ClearStuckJob();
            await ExpectFailure(_runner.LastRun, "Job cleared manually");
            var result = new UnexpectedResult();
            _service.TestFinished(result);
            var retained =
                (List<ITestResultAdaptor>)typeof(TestRunnerService).GetField("_leafResults", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(_service);
            Assert.AreEqual(0, retained.Count);
            _service.RunFinished(result);
            Assert.IsFalse(TestRunnerService.HasRetiredRun);
        }

        private sealed class UnexpectedResult : ITestResultAdaptor
        {
            private static Exception ReadError => new InvalidOperationException("A retired callback must not read result adaptors.");
            public string Name => throw ReadError;
            public string FullName => throw ReadError;
            public ITestAdaptor Test => throw ReadError;
            public string ResultState => throw ReadError;
            public TestStatus TestStatus => throw ReadError;
            public double Duration => throw ReadError;
            public DateTime StartTime => throw ReadError;
            public DateTime EndTime => throw ReadError;
            public string Message => throw ReadError;
            public string StackTrace => throw ReadError;
            public int AssertCount => throw ReadError;
            public int FailCount => throw ReadError;
            public int PassCount => throw ReadError;
            public int SkipCount => throw ReadError;
            public int InconclusiveCount => throw ReadError;
            public bool HasChildren => throw ReadError;
            public IEnumerable<ITestResultAdaptor> Children => throw ReadError;
            public string Output => throw ReadError;

            public TNode ToXml() => throw ReadError;
        }

        [Test]
        public void RetiredPlayModeRun_DelayedFinallyPreservesReplacementSettingsAndOriginalFailure()
        {
            var previous = SynchronizationContext.Current;
            var paused = new PausedContext();
            try
            {
                SynchronizationContext.SetSynchronizationContext(paused);
                EditorSettings.enterPlayModeOptionsEnabled = false;
                EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.None;
                SetSchedule(_ => "old");
                TestJobManager.StartJob(TestMode.PlayMode);
                var run = _runner.LastRun;
                var queuedDiscovery = _service.GetTestsAsync(TestMode.EditMode);
                var queuedRun = _service.RunTestsAsync(TestMode.EditMode);
                Assert.IsFalse(queuedDiscovery.IsCompleted);
                Assert.IsFalse(queuedRun.IsCompleted);
                TestJobManager.ClearStuckJob();
                Assert.IsFalse(EditorSettings.enterPlayModeOptionsEnabled);
                Assert.AreEqual(EnterPlayModeOptions.None, EditorSettings.enterPlayModeOptions);
                _service.Dispose();
                _service = new TestRunnerService();
                _service.RunFinished(null);
                EditorSettings.enterPlayModeOptionsEnabled = true;
                EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
                var deadline = System.Diagnostics.Stopwatch.StartNew();
                while ((!run.IsCompleted || !queuedDiscovery.IsCompleted || !queuedRun.IsCompleted) && deadline.ElapsedMilliseconds < 2000)
                {
                    paused.Drain();
                    Thread.Sleep(1);
                }
                StringAssert.Contains("Job cleared manually", ObserveFailure(run).Message);
                Assert.IsInstanceOf<OperationCanceledException>(ObserveFailure(queuedDiscovery), "Disposal must settle previously queued discovery.");
                StringAssert.Contains("Job cleared manually", ObserveFailure(queuedRun).Message, "Retirement must settle a pending request for that job.");
                Assert.IsTrue(EditorSettings.enterPlayModeOptionsEnabled, "The retired caller must not restore settings a second time.");
                Assert.AreEqual(EnterPlayModeOptions.DisableDomainReload, EditorSettings.enterPlayModeOptions);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }
        }

        private sealed class PausedContext : SynchronizationContext
        {
            private readonly Queue<Action> _pending = new Queue<Action>();

            public override void Post(SendOrPostCallback callback, object state)
            {
                lock (_pending)
                    _pending.Enqueue(() => callback(state));
            }

            public void Drain()
            {
                while (true)
                {
                    Action next;
                    lock (_pending)
                    {
                        if (_pending.Count == 0)
                            return;
                        next = _pending.Dequeue();
                    }
                    next();
                }
            }
        }

        private static async Task ExpectFailure(Task task, string message)
        {
            Assert.AreSame(task, await Task.WhenAny(task, Task.Delay(2000)), "Retirement must settle its original caller without a Unity terminal callback.");
            try
            {
                await task;
                Assert.Fail("Expected run failure.");
            }
            catch (InvalidOperationException ex)
            {
                StringAssert.Contains(message, ex.Message);
            }
        }

        private sealed class CapturingRunner : ITestRunnerService, ITestSceneSavePolicy
        {
            private readonly TestRunnerService _service;
            public Task<TestRunResult> LastRun { get; private set; }

            public CapturingRunner(TestRunnerService service) => _service = service;

            public Task<TestRunResult> RunTestsAsync(TestMode mode, TestFilterOptions options = null) => LastRun = _service.RunTestsAsync(mode, options);

            public Task<IReadOnlyList<Dictionary<string, string>>> GetTestsAsync(TestMode? mode) => _service.GetTestsAsync(mode);
        }

        [Test]
        public void OversizedInitialAdmissionDoesNotBlockLaterValidJob()
        {
            var gate = (SemaphoreSlim)typeof(TestRunnerService).GetField("_operationLock", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(_service);
            gate.Wait();
            Assert.Throws<InvalidOperationException>(() =>
                TestJobManager.StartJob(TestMode.EditMode, new TestFilterOptions { TestNames = new[] { new string('x', 5000) } })
            );
            Assert.IsNull(TestJobManager.CurrentJobId);
            Assert.AreEqual("", SessionState.GetString("MCPForUnity.TestAdmissionWriteV1", ""));
            string id = TestJobManager.StartJob(TestMode.EditMode, new TestFilterOptions { TestNames = new[] { "Suite.Valid" } });
            Assert.AreEqual(id, TestJobManager.CurrentJobId);
            var persisted = JObject.Parse(SessionState.GetString("MCPForUnity.TestJobsV1", ""));
            Assert.AreEqual("Suite.Valid", (string)persisted["jobs"].Single(row => (string)row["job_id"] == id)["run_admission"]["filters"]["TestNames"][0]);
        }

        [Test]
        public void BulkSelectionRejectsUnboundedOrOversizedEntriesBeforeAdmission()
        {
            foreach (
                string[] names in new[]
                {
                    Enumerable.Repeat("X", 16385).ToArray(),
                    Enumerable.Repeat(new string('x', 4096), 256).ToArray(),
                    new[] { "Valid", new string('x', 4097) },
                }
            )
            {
                var failure = Assert.Throws<InvalidOperationException>(() =>
                    TestJobManager.StartJob(TestMode.EditMode, new TestFilterOptions { TestNames = names })
                );
                StringAssert.Contains("bounded metadata", failure.Message);
                Assert.IsNull(TestJobManager.CurrentJobId);
                Assert.IsFalse(TestJobManager.NativeAdmissionBlocked);
                Assert.IsEmpty(SessionState.GetString("MCPForUnity.TestAdmissionWriteV1", ""));
            }
        }

        [TestCase("missing")]
        [TestCase("changed")]
        [TestCase("otherMode")]
        [TestCase("invalid")]
        [TestCase("oversizedArray")]
        [TestCase("digestObject")]
        [TestCase("inline")]
        public void BrokenQueuedSelectionNeverRunsEveryTest(string kind)
        {
            var gate = (SemaphoreSlim)typeof(TestRunnerService).GetField("_operationLock", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(_service);
            gate.Wait();
            string id = TestJobManager.StartJob(
                TestMode.EditMode,
                new TestFilterOptions { CategoryNames = Enumerable.Range(0, 1500).Select(i => "Category" + i).ToArray() }
            );
            InvokeJobManager("BeforeAssemblyReload");
            const string history = "MCPForUnity.TestJobsV1";
            var state = JObject.Parse(SessionState.GetString(history, ""));
            var row = state["jobs"].Single(item => (string)item["job_id"] == id);
            Assert.AreEqual("queued_selection", (string)row["run_admission"]["phase"]);
            Assert.LessOrEqual(System.Text.Encoding.UTF8.GetByteCount(row.ToString(Newtonsoft.Json.Formatting.None)), 4096);
            if (kind == "missing")
                state.Remove("queued_filters");
            else if (kind == "oversizedArray")
            {
                state["queued_filters"] = new JArray(new string('x', 65536));
                var completed = (JObject)row.DeepClone();
                completed["job_id"] = "older";
                completed["status"] = "succeeded";
                completed["run_admission"] = null;
                ((JArray)state["jobs"]).Add(completed);
            }
            else if (kind == "changed")
                state["queued_filters"]["CategoryNames"][0] = "Other";
            else if (kind == "digestObject")
                row["run_admission"]["digest"] = new JObject { ["bad"] = new string('x', 4096) };
            else if (kind == "inline")
                row["run_admission"] = new JObject { ["phase"] = "queued", ["filters"] = JValue.CreateNull() };
            else if (kind == "otherMode")
                row["mode"] = "PlayMode";
            else
                state["queued_filters"]["CategoryNames"] = new JArray();
            SessionState.SetString(history, state.ToString(Newtonsoft.Json.Formatting.None));
            Jobs.Clear();
            SetCurrent(null);
            _service.Dispose();
            InvokeJobManager("TryRestoreFromSessionState");
            _service = new TestRunnerService();
            _api = (TestRunnerApi)typeof(TestRunnerService).GetField("_testRunnerApi", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(_service);
            MCPServiceLocator.Register<ITestRunnerService>(_service);
            int calls = 0;
            SetSchedule(_ =>
            {
                calls++;
                return "unexpected";
            });
            InvokeJobManager("ResumeQueuedJobsAfterReload");
            Assert.Zero(calls);
            Assert.AreEqual(id, TestJobManager.CurrentJobId);
            if (kind == "oversizedArray")
                Assert.AreEqual(TestJobStatus.Succeeded, Jobs["older"].Status);
            Assert.AreEqual("invalid", (string)Jobs[id].RunAdmission["phase"]);
            Assert.AreEqual("corrupt", Jobs[id].ResultAvailability);
        }

        [Test]
        public async Task CancelledBulkSelectionReleasesFiltersAndDoesNotBlockNextRun()
        {
            var gate = (SemaphoreSlim)typeof(TestRunnerService).GetField("_operationLock", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(_service);
            gate.Wait();
            string id = TestJobManager.StartJob(
                TestMode.EditMode,
                new TestFilterOptions { AssemblyNames = Enumerable.Range(0, 4096).Select(i => "Selected.Assembly." + i).ToArray() }
            );
            var queued = JObject.Parse(SessionState.GetString("MCPForUnity.TestJobsV1", ""));
            Assert.AreEqual(4096, queued["queued_filters"]["AssemblyNames"].Count());
            TestJobManager.CancelJob(id);
            await ExpectFailure(_runner.LastRun, "cancelled before native execution");
            Assert.IsNull(Jobs[id].RunAdmission);
            Assert.IsNull(JObject.Parse(SessionState.GetString("MCPForUnity.TestJobsV1", ""))["queued_filters"]);
            Assert.IsNotEmpty(TestJobManager.StartJob(TestMode.EditMode, new TestFilterOptions { TestNames = new[] { "Suite.Valid" } }));
        }

        [Test]
        public async Task OrdinaryAdmissionBudgetsNativeControlWithFiltersBeforeDispatch()
        {
            var gate = (SemaphoreSlim)typeof(TestRunnerService).GetField("_operationLock", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(_service);
            gate.Wait();
            var options = new TestFilterOptions { TestNames = Enumerable.Repeat("Suite.", 32).ToArray() };
            string baseline = TestJobManager.StartJob(TestMode.EditMode, options);
            var row = JObject.Parse(SessionState.GetString("MCPForUnity.TestJobsV1", ""))["jobs"][0];
            int remaining = 4096 - System.Text.Encoding.UTF8.GetByteCount(row.ToString(Newtonsoft.Json.Formatting.None));
            options.TestNames = options.TestNames.Select((prefix, i) => prefix + new string('x', (remaining - 64) / 32) + i.ToString("D2")).ToArray();
            TestJobManager.CancelJob(baseline);
            await ExpectFailure(_runner.LastRun, "cancelled before native execution");
            // The same list really fits without a native-control envelope.
            string withoutControl = TestJobManager.StartJob(TestMode.EditMode, options);
            TestJobManager.CancelJob(withoutControl);
            await ExpectFailure(_runner.LastRun, "cancelled before native execution");
            gate.Release();

            const string guid = "fedcba0987654321fedcba0987654321";
            bool running = false;
            JObject View() =>
                new JObject
                {
                    ["registered"] = running ? new JArray(guid) : new JArray(),
                    ["active"] = running ? new JArray(guid) : new JArray(),
                    ["serialized_active"] = running ? new JArray(guid) : new JArray(),
                    ["global_active"] = running,
                };
            var oldFactory = NativeTestRunControl.FactoryOverride;
            try
            {
                NativeTestRunControl.DisableForTests = false;
                NativeTestRunControl.FactoryOverride = (id, timeout) => new NativeTestRunControl(id, timeout, () => 10, View, _ => true);
                MCPServiceLocator.Register<ITestRunnerService>(_service);
                int dispatches = 0;
                var scheduled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                SetSchedule(settings =>
                {
                    dispatches++;
                    CollectionAssert.AreEqual(options.TestNames, settings.filters.Single().testNames);
                    running = true;
                    scheduled.TrySetResult(true);
                    return guid;
                });
                // The old row-only limit rejected the identical list when native control was present.
                string next = TestJobManager.StartJob(TestMode.EditMode, options);
                await Task.WhenAny(scheduled.Task, Task.Delay(TimeSpan.FromSeconds(TestUtilities.TaskWaitSeconds)));
                Assert.IsTrue(scheduled.Task.IsCompleted, Jobs[next].Error ?? "The bounded selection did not reach the native scheduler.");
                Assert.IsNull(JObject.Parse(SessionState.GetString("MCPForUnity.TestJobsV1", ""))["queued_filters"]);
                Assert.AreEqual(1, dispatches);
                _service.RunFinished(null);
                Assert.AreEqual(TestJobStatus.Succeeded, Jobs[next].Status);
                running = false;
                Jobs[next].Control.ObserveFinal(guid);
                InvokeJobManager("OnNativeControlEditorUpdate");
                Assert.IsFalse(TestJobManager.NativeAdmissionBlocked);
            }
            finally
            {
                NativeTestRunControl.FactoryOverride = oldFactory;
            }
        }

        [TestCase("queued", false)]
        [TestCase("queued", true)]
        [TestCase("executing", false)]
        [TestCase("executing", true)]
        public void FailedUninvokedWritePublishesRollbackAndAllowsNextJob(string phase, bool afterWrite)
        {
            int dispatches = 0;
            SetSchedule(settings =>
            {
                dispatches++;
                CollectionAssert.AreEqual(new[] { "Suite.Valid" }, settings.filters.Single().testNames);
                _service.RunFinished(null);
                return "fedcba0987654321fedcba0987654321";
            });
            bool injected = false;
            var write = TestJobManager.WriteHistory;
            try
            {
                TestJobManager.WriteHistory = (key, json) =>
                {
                    var envelope = JObject.Parse(json);
                    if (!injected && (string)envelope["jobs"].FirstOrDefault()?["run_admission"]?["phase"] == phase)
                    {
                        injected = true;
                        if (afterWrite)
                            write(key, json);
                        throw new IOException("Injected metadata write failure.");
                    }
                    write(key, json);
                };
                if (phase == "queued")
                {
                    var admission = TestJobAdmission.Unknown;
                    Assert.Throws<InvalidOperationException>(() => TestJobManager.StartJob(out admission, TestMode.EditMode, null, 0, 0, null));
                    Assert.AreEqual(TestJobAdmission.NotCreated, admission);
                }
                else
                {
                    string id = TestJobManager.StartJob(TestMode.EditMode);
                    Assert.AreEqual(TestJobStatus.Failed, Jobs[id].Status);
                    Assert.AreEqual("failed", (string)JObject.Parse(SessionState.GetString("MCPForUnity.TestJobsV1", ""))["jobs"][0]["status"]);
                }
                Assert.IsTrue(injected);
                Assert.IsEmpty(SessionState.GetString("MCPForUnity.TestAdmissionWriteV1", ""));
                Assert.IsNull(TestJobManager.CurrentJobId);
                InvokeJobManager("TryRestoreFromSessionState");
                InvokeJobManager("ResumeQueuedJobsAfterReload");
                Assert.Zero(dispatches);
                string next = TestJobManager.StartJob(TestMode.EditMode, new TestFilterOptions { TestNames = new[] { "Suite.Valid" } });
                Assert.AreEqual(1, dispatches);
                Assert.AreEqual(TestJobStatus.Succeeded, Jobs[next].Status);
            }
            finally
            {
                TestJobManager.WriteHistory = write;
            }
        }

        [Test]
        public void QueuedRun_PersistsExactFiltersBeforeWaitingForAdmission()
        {
            var gate = (SemaphoreSlim)typeof(TestRunnerService).GetField("_operationLock", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(_service);
            gate.Wait();
            var options = new TestFilterOptions
            {
                TestNames = new[] { "Suite.Pending" },
                GroupNames = new[] { "Suite.*" },
                CategoryNames = new[] { "Slow" },
                AssemblyNames = new[] { "EditorTests" },
            };
            string id = TestJobManager.StartJob(TestMode.EditMode, options);
            options.TestNames[0] = "mutated";
            var persisted = JObject.Parse(SessionState.GetString("MCPForUnity.TestJobsV1", ""));
            var admission = persisted["jobs"].Single(row => (string)row["job_id"] == id)["run_admission"];
            Assert.NotNull(admission, "Accepted work must retain a declarative pre-Execute record across reload.");
            Assert.AreEqual("queued", (string)admission["phase"]);
            Assert.AreEqual("Suite.Pending", (string)admission["filters"]["TestNames"][0]);
            Assert.AreEqual("Suite.*", (string)admission["filters"]["GroupNames"][0]);
            Assert.AreEqual("Slow", (string)admission["filters"]["CategoryNames"][0]);
            Assert.AreEqual("EditorTests", (string)admission["filters"]["AssemblyNames"][0]);
            Assert.IsFalse(TestRunnerService.HasOwnedNativeRun, "Waiting for the service semaphore is not native ownership.");
        }

        private static void InvokeJobManager(string method) => typeof(TestJobManager).GetMethod(method, StaticPrivate).Invoke(null, null);

        private void ReloadQueuedJob()
        {
            InvokeJobManager("BeforeAssemblyReload");
            _service.Dispose();
            typeof(TestRunnerService).GetField("_activeRunOwner", StaticPrivate).SetValue(null, null);
            SessionState.SetString(RetiredRunSessionKey, "");
            Jobs.Clear();
            SetCurrent(null);
            InvokeJobManager("TryRestoreFromSessionState");
            _service = new TestRunnerService();
            _api = (TestRunnerApi)typeof(TestRunnerService).GetField("_testRunnerApi", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(_service);
            MCPServiceLocator.Register<ITestRunnerService>(_service);
            InvokeJobManager("RestoreRunningJobCallbacks");
        }

        [Test]
        public void QueuedRun_RepeatedReloadResumesSameJobOnceWithFrozenOptions()
        {
            var gate = (SemaphoreSlim)typeof(TestRunnerService).GetField("_operationLock", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(_service);
            gate.Wait();
            var options = new TestFilterOptions { TestNames = new[] { "Suite.Original" }, CategoryNames = new[] { "OriginalCategory" } };
            string id = TestJobManager.StartJob(TestMode.EditMode, options);
            options.TestNames[0] = "Suite.Changed";
            ReloadQueuedJob();
            Assert.IsFalse(TestRunnerService.HasOwnedNativeRun, "Restoring queued work must not attach an invoked-run callback owner.");
            ReloadQueuedJob();
            int calls = 0;
            SetSchedule(settings =>
            {
                calls++;
                Assert.AreEqual(id, TestJobManager.CurrentJobId);
                Assert.AreEqual("Suite.Original", settings.filters[0].testNames[0]);
                Assert.AreEqual("OriginalCategory", settings.filters[0].categoryNames[0]);
                Assert.AreEqual("executing", (string)JObject.Parse(SessionState.GetString("MCPForUnity.TestJobsV1", ""))["jobs"][0]["run_admission"]["phase"]);
                return "fedcba0987654321fedcba0987654321";
            });
            InvokeJobManager("ResumeQueuedJobsAfterReload");
            InvokeJobManager("RestoreRunningJobCallbacks");
            InvokeJobManager("ResumeQueuedJobsAfterReload");
            Assert.AreEqual(1, calls);
            Assert.AreEqual(id, TestJobManager.CurrentJobId);
            _service.RunFinished(null);
        }

        [Test]
        public void ExecutingRun_ReloadRestoresCallbacksWithoutReplaying()
        {
            int calls = 0;
            SetSchedule(_ =>
            {
                calls++;
                return "fedcba0987654321fedcba0987654321";
            });
            string id = TestJobManager.StartJob(TestMode.EditMode);
            Assert.AreEqual(1, calls);
            Assert.AreEqual("executing", (string)Jobs[id].RunAdmission["phase"]);
            // Simulate teardown of the old managed domain without retiring its native run.
            typeof(TestRunnerService).GetField("_activeRunOwner", StaticPrivate).SetValue(null, null);
            ReloadQueuedJob();
            SetSchedule(_ =>
            {
                calls++;
                return "unexpected";
            });
            InvokeJobManager("ResumeQueuedJobsAfterReload");
            Assert.AreEqual(1, calls);
            Assert.IsTrue(TestRunnerService.HasOwnedNativeRun);
            _service.RunFinished(null);
        }

        [Test]
        public void QueuedRun_FailedFenceWriteBlocksReloadReplay()
        {
            var gate = (SemaphoreSlim)typeof(TestRunnerService).GetField("_operationLock", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(_service);
            gate.Wait();
            string id = TestJobManager.StartJob(TestMode.EditMode);
            // Neither the executing fence nor its known-uninvoked rollback can be confirmed.
            var write = TestJobManager.WriteHistory;
            try
            {
                TestJobManager.WriteHistory = (_, __) => { };
                Assert.Throws<InvalidOperationException>(() => TestJobManager.MarkRunExecuting(id));
            }
            finally
            {
                TestJobManager.WriteHistory = write;
            }
            Assert.AreEqual(id, SessionState.GetString("MCPForUnity.TestAdmissionWriteV1", ""));
            // The last durable history still says queued; the write marker denies replay.
            Jobs.Clear();
            SetCurrent(null);
            InvokeJobManager("TryRestoreFromSessionState");
            int calls = 0;
            SetSchedule(_ =>
            {
                calls++;
                return "unexpected";
            });
            InvokeJobManager("ResumeQueuedJobsAfterReload");
            Assert.AreEqual(0, calls);
        }

        [Test]
        public void QueuedRun_CancelBeforeReloadRemainsCancelledWithoutNativeControl()
        {
            var gate = (SemaphoreSlim)typeof(TestRunnerService).GetField("_operationLock", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(_service);
            gate.Wait();
            string id = TestJobManager.StartJob(TestMode.EditMode);
            TestJobManager.CancelJob(id);
            ReloadQueuedJob();
            int calls = 0;
            SetSchedule(_ =>
            {
                calls++;
                return "unexpected";
            });
            InvokeJobManager("ResumeQueuedJobsAfterReload");
            Assert.AreEqual(0, calls);
            Assert.AreEqual(TestJobStatus.Cancelled, Jobs[id].Status);
            Assert.IsFalse(TestRunnerService.HasOwnedNativeRun);
        }

        [Test]
        public void QueuedRun_OriginalInitializationDeadlineIsNotRenewedByReload()
        {
            var gate = (SemaphoreSlim)typeof(TestRunnerService).GetField("_operationLock", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(_service);
            gate.Wait();
            string id = TestJobManager.StartJob(TestMode.EditMode, initTimeoutMs: 1);
            Jobs[id].StartedUnixMs -= 10000;
            ReloadQueuedJob();
            int calls = 0;
            SetSchedule(_ =>
            {
                calls++;
                return "unexpected";
            });
            InvokeJobManager("ResumeQueuedJobsAfterReload");
            Assert.AreEqual(0, calls);
            Assert.AreEqual(TestJobStatus.Failed, Jobs[id].Status);
            Assert.IsFalse(TestRunnerService.HasOwnedNativeRun);
        }

        [Test]
        public Task PendingRunInitializationTimeout_DoesNotExecuteOrClaimReplacement() => CheckPendingRunRetirement(clear: false);

        [Test]
        public Task PendingRunClearedManually_DoesNotExecuteOrClaimReplacement() => CheckPendingRunRetirement(clear: true);

        private async Task CheckPendingRunRetirement(bool clear)
        {
            var operationLock = (SemaphoreSlim)
                typeof(TestRunnerService).GetField("_operationLock", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(_service);
            operationLock.Wait();
            bool held = true;
            var executed = new List<string>();
            SetSchedule(settings =>
            {
                executed.Add(settings.filters[0].testNames[0]);
                _service.RunFinished(null);
                return "scheduled";
            });
            try
            {
                string retired = TestJobManager.StartJob(TestMode.EditMode, new TestFilterOptions { TestNames = new[] { "retired-filter" } }, initTimeoutMs: 1);
                var retiredRun = _runner.LastRun;
                if (clear)
                    Assert.IsTrue(TestJobManager.ClearStuckJob());
                else
                {
                    Jobs[retired].StartedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 100;
                    Assert.AreEqual(TestJobStatus.Failed, TestJobManager.GetJob(retired).Status);
                }
                await ExpectFailure(retiredRun, clear ? "Job cleared manually" : "Test job failed to initialize");
                Assert.IsFalse(TestRunnerService.HasRetiredRun, "A request that never executed must not quarantine the native Test Runner.");
                Assert.AreEqual(0, executed.Count);
                string replacement = TestJobManager.StartJob(TestMode.EditMode, new TestFilterOptions { TestNames = new[] { "replacement-filter" } });
                var replacementRun = _runner.LastRun;
                operationLock.Release();
                held = false;
                Assert.AreSame(replacementRun, await Task.WhenAny(replacementRun, Task.Delay(2000)));
                await replacementRun;
                CollectionAssert.AreEqual(new[] { "replacement-filter" }, executed);
                Assert.AreEqual(TestJobStatus.Failed, Jobs[retired].Status);
                Assert.AreEqual(TestJobStatus.Succeeded, Jobs[replacement].Status);
            }
            finally
            {
                if (held)
                    operationLock.Release();
            }
        }

        [Test]
        public void RetirementBeforeAdmissionContinuation_DoesNotConsumeReplacementSlot()
        {
            var previous = SynchronizationContext.Current;
            var paused = new PausedContext();
            var operationLock = (SemaphoreSlim)
                typeof(TestRunnerService).GetField("_operationLock", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(_service);
            operationLock.Wait();
            bool held = true;
            try
            {
                SynchronizationContext.SetSynchronizationContext(paused);
                var executed = new List<string>();
                SetSchedule(settings =>
                {
                    executed.Add(settings.filters[0].testNames[0]);
                    _service.RunFinished(null);
                    return "scheduled";
                });
                TestJobManager.StartJob(TestMode.EditMode, new TestFilterOptions { TestNames = new[] { "retired" } });
                var retired = _runner.LastRun;
                TestJobManager.ClearStuckJob();
                TestJobManager.StartJob(TestMode.EditMode, new TestFilterOptions { TestNames = new[] { "replacement" } });
                var replacement = _runner.LastRun;
                operationLock.Release();
                held = false;
                var deadline = System.Diagnostics.Stopwatch.StartNew();
                while ((!retired.IsCompleted || !replacement.IsCompleted) && deadline.ElapsedMilliseconds < 2000)
                {
                    paused.Drain();
                    Thread.Sleep(1);
                }
                StringAssert.Contains("Job cleared manually", ObserveFailure(retired).Message);
                Assert.IsTrue(replacement.IsCompleted);
                replacement.GetAwaiter().GetResult();
                CollectionAssert.AreEqual(new[] { "replacement" }, executed);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
                if (held)
                    operationLock.Release();
            }
        }

        [Test]
        public void RetiredAcquiredAdmission_RejectsEvenWhileManagerIdIsCurrent()
        {
            var previous = SynchronizationContext.Current;
            var paused = new PausedContext();
            var operationLock = (SemaphoreSlim)
                typeof(TestRunnerService).GetField("_operationLock", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(_service);
            operationLock.Wait();
            bool held = true;
            try
            {
                SynchronizationContext.SetSynchronizationContext(paused);
                int executions = 0;
                SetSchedule(_ =>
                {
                    executions++;
                    _service.RunFinished(null);
                    return "unexpected";
                });
                string jobId = TestJobManager.StartJob(TestMode.EditMode);
                var retired = _runner.LastRun;
                operationLock.Release();
                held = false;
                TestRunnerService.RetireJob(jobId, "Retired before admitted continuation");
                Assert.AreEqual(jobId, TestJobManager.CurrentJobId);
                var deadline = System.Diagnostics.Stopwatch.StartNew();
                while (!retired.IsCompleted && deadline.ElapsedMilliseconds < 2000)
                {
                    paused.Drain();
                    Thread.Sleep(1);
                }
                StringAssert.Contains("Retired before admitted continuation", ObserveFailure(retired).Message);
                Assert.AreEqual(0, executions);
                Assert.IsFalse(TestRunnerService.HasRetiredRun);
                Assert.AreEqual(1, operationLock.CurrentCount, "An acquired but retired request must release its own slot.");
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
                if (held)
                    operationLock.Release();
            }
        }

        [Test]
        public async Task UnownedPendingRun_RemainsUnownedWhenManagerStartsAnotherJob()
        {
            var operationLock = (SemaphoreSlim)
                typeof(TestRunnerService).GetField("_operationLock", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(_service);
            operationLock.Wait();
            var executed = new List<string>();
            SetSchedule(settings =>
            {
                var owner = (string)typeof(TestRunnerService).GetField("_trackedJobId", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(_service);
                executed.Add(settings.filters[0].testNames[0] + "/" + owner);
                _service.RunFinished(null);
                return "scheduled";
            });
            var unowned = _service.RunTestsAsync(TestMode.EditMode, new TestFilterOptions { TestNames = new[] { "unowned" } });
            string jobId = TestJobManager.StartJob(TestMode.EditMode, new TestFilterOptions { TestNames = new[] { "owned" } });
            var owned = _runner.LastRun;
            operationLock.Release();
            var both = Task.WhenAll(unowned, owned);
            Assert.AreSame(both, await Task.WhenAny(both, Task.Delay(2000)));
            await both;
            CollectionAssert.AreEqual(new[] { "unowned/", "owned/" + jobId }, executed);
            Assert.AreEqual(TestJobStatus.Succeeded, Jobs[jobId].Status);
        }

        [Test]
        public async Task DisposedPendingAdmission_SettlesWithoutExecutingOrQuarantining()
        {
            var operationLock = (SemaphoreSlim)
                typeof(TestRunnerService).GetField("_operationLock", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(_service);
            operationLock.Wait();
            int executions = 0;
            SetSchedule(_ => "unexpected-" + ++executions);
            TestJobManager.StartJob(TestMode.EditMode);
            var pending = _runner.LastRun;
            _service.Dispose();
            Assert.AreSame(pending, await Task.WhenAny(pending, Task.Delay(2000)));
            Assert.IsInstanceOf<OperationCanceledException>(ObserveFailure(pending));
            Assert.AreEqual(0, executions);
            Assert.IsFalse(TestRunnerService.HasRetiredRun);
            operationLock.Release();
        }

        [Test]
        public void DisposedService_RejectsDiscoveryAndRunsSynchronously()
        {
            _service.Dispose();
            Assert.IsInstanceOf<ObjectDisposedException>(ObserveFailure(_service.GetTestsAsync(TestMode.EditMode)));
            Assert.IsInstanceOf<ObjectDisposedException>(ObserveFailure(_service.RunTestsAsync(TestMode.EditMode)));
        }

        [Test]
        public async Task SynchronousRunFinished_CompletesOriginalRunTask()
        {
            SetSchedule(_ =>
            {
                _service.RunFinished(null);
                return "finished-synchronously";
            });
            var result = await _service.RunTestsAsync(TestMode.EditMode);
            Assert.IsNotNull(result);
            Assert.AreEqual(0, result.Total);
            Assert.IsNull(typeof(TestRunnerService).GetField("_runCompletionSource", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(_service));
        }

        private void SetDiscovery(
            Action<TestMode, Action<ITestAdaptor>> retrieve,
            TimeSpan? timeout = null,
            Action<CancellationTokenSource> observeBudget = null
        )
        {
            _service.Dispose();
            _service = new TestRunnerService(retrieve, timeout ?? TimeSpan.FromSeconds(TestUtilities.TaskWaitSeconds), observeBudget);
            _runner = new CapturingRunner(_service);
            MCPServiceLocator.Register<ITestRunnerService>(_runner);
            _api = (TestRunnerApi)typeof(TestRunnerService).GetField("_testRunnerApi", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(_service);
        }

        private sealed class DiscoveryNode : ITestAdaptor
        {
            public bool Unexpected;
            public int Reads;
            public string Name
            {
                get
                {
                    Reads++;
                    if (Unexpected)
                        throw new InvalidOperationException("A discarded discovery adaptor was traversed.");
                    return "discovered-test";
                }
            }
            public string FullName => Name;
            public string Id => "discovery-id";
            public int TestCaseCount => 1;
            public bool HasChildren => false;
            public bool IsSuite => false;
            public IEnumerable<ITestAdaptor> Children => Array.Empty<ITestAdaptor>();
            public ITestAdaptor Parent => null;
            public int TestCaseTimeout => 0;
            public NUnit.Framework.Interfaces.ITypeInfo TypeInfo => null;
            public NUnit.Framework.Interfaces.IMethodInfo Method => null;
            public object[] Arguments => Array.Empty<object>();
            public string[] Categories => Array.Empty<string>();
            public bool IsTestAssembly => false;
            public RunState RunState => default;
            public string Description => null;
            public string SkipReason => null;
            public string ParentId => null;
            public string ParentFullName => null;
            public string UniqueName => "discovery-id";
            public string ParentUniqueName => null;
            public int ChildIndex => 0;
            public TestMode TestMode => TestMode.EditMode;
        }

        [Test]
        public async Task DirectCaseSelectionKeepsAnIndependentGroupClause()
        {
            SetDiscovery((_, done) => done(new DiscoveryNode()));
            var page = await _service.GetTestPageAsync(
                TestMode.EditMode,
                TimeSpan.FromSeconds(10),
                new MCPForUnity.Editor.Helpers.PaginationRequest { PageSize = 50 },
                null
            );
            var options = new TestFilterOptions
            {
                CaseId = page.Items.Single()["case_id"],
                DiscoverySnapshot = page.Snapshot,
                GroupNames = new[] { @"^Other\.First$", @"^Other\.Second$" },
            };
            Filter scheduled = null;
            SetSchedule(settings =>
            {
                scheduled = settings.filters.Single();
                return "case-group-fixture";
            });
            var run = _service.RunTestsAsync(TestMode.EditMode, options);
            try
            {
                CollectionAssert.AreEqual(new[] { "discovered-test" }, scheduled.testNames);
                CollectionAssert.AreEqual(options.GroupNames, scheduled.groupNames);
            }
            finally
            {
                _service.RunFinished(null);
                await run;
            }
        }

        [Test]
        public async Task UniqueCaseUsesOnlyItsDiscoveredNativeFullName()
        {
            SetDiscovery((_, done) => done(new DiscoveryNode()));
            MCPServiceLocator.Register<ITestRunnerService>(_service);
            var page = await _service.GetTestPageAsync(
                TestMode.EditMode,
                TimeSpan.FromSeconds(10),
                new MCPForUnity.Editor.Helpers.PaginationRequest { PageSize = 50 },
                null
            );
            var mode = new JObject
            {
                ["name"] = "EditMode",
                ["case_id"] = page.Items.Single()["case_id"],
                ["snapshot"] = page.Snapshot,
            };
            _service.SourceAdmissionForTests = (_, _) => Task.FromResult(true);
            string[] scheduled = null;
            SetSchedule(settings =>
            {
                scheduled = settings.filters.Single().testNames;
                return "case-fixture";
            });
            try
            {
                var reply = JObject.FromObject(
                    await MCPForUnity.Editor.Tools.RunTests.HandleCommand(new JObject { ["mode"] = mode, ["source_token"] = new string('a', 64) })
                );
                Assert.IsTrue((bool)reply["success"], reply.ToString());
                CollectionAssert.AreEqual(new[] { "discovered-test" }, scheduled);
            }
            finally
            {
                _service.OnError("Fixture ended the simulated native execution.");
            }
        }

        [Test]
        public async Task ActiveDiscovery_DisposeCancelsAndIgnoresLateCallbacks()
        {
            Action<ITestAdaptor> callback = null;
            int retrievals = 0;
            SetDiscovery(
                (_, received) =>
                {
                    retrievals++;
                    callback = received;
                }
            );
            var discovery = _service.GetTestsAsync(null);
            _service.Dispose();
            Assert.AreSame(discovery, await Task.WhenAny(discovery, Task.Delay(2000)), "Active discovery must settle on disposal without its native callback.");
            Assert.IsInstanceOf<OperationCanceledException>(ObserveFailure(discovery));
            Assert.IsTrue(discovery.IsCanceled);
            var discarded = new DiscoveryNode { Unexpected = true };
            callback(discarded);
            callback(discarded);
            Assert.AreEqual(0, discarded.Reads);
            Assert.AreEqual(1, retrievals, "Disposal must prevent retrieval of the second mode.");
            using var replacement = new TestRunnerService((_, received) => received(new DiscoveryNode()), TimeSpan.FromSeconds(30));
            var results = await replacement.GetTestsAsync(TestMode.EditMode);
            Assert.AreEqual(1, results.Count, "A disposed discovery must not prevent an independent service from being used.");
        }

        [Test]
        public async Task Discovery_CallbackBeforeDisposeSucceedsAndIgnoresDuplicates()
        {
            Action<ITestAdaptor> callback = null;
            var discarded = new DiscoveryNode { Unexpected = true };
            SetDiscovery(
                (_, received) =>
                {
                    callback = received;
                    received(new DiscoveryNode());
                    received(discarded);
                }
            );
            var results = await _service.GetTestsAsync(TestMode.EditMode);
            Assert.AreEqual(1, results.Count);
            Assert.AreEqual("discovered-test", results[0]["full_name"]);
            _service.Dispose();
            callback(discarded);
            Assert.AreEqual(0, discarded.Reads);
        }

        [Test]
        public void Discovery_DisposeAfterCallbackAcceptancePreventsTraversalAndNextMode()
        {
            var previous = SynchronizationContext.Current;
            var paused = new PausedContext();
            try
            {
                SynchronizationContext.SetSynchronizationContext(paused);
                Action<ITestAdaptor> callback = null;
                int retrievals = 0;
                SetDiscovery(
                    (_, received) =>
                    {
                        retrievals++;
                        callback = received;
                    }
                );
                var discovery = _service.GetTestsAsync(null);
                var discarded = new DiscoveryNode { Unexpected = true };
                callback(discarded);
                _service.Dispose();
                var deadline = System.Diagnostics.Stopwatch.StartNew();
                while (!discovery.IsCompleted && deadline.ElapsedMilliseconds < 2000)
                {
                    paused.Drain();
                    Thread.Sleep(1);
                }
                Assert.IsInstanceOf<OperationCanceledException>(ObserveFailure(discovery));
                Assert.IsTrue(discovery.IsCanceled);
                callback(discarded);
                Assert.AreEqual(0, discarded.Reads);
                Assert.AreEqual(1, retrievals);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }
        }

        [Test]
        public async Task Discovery_ExpiredObservationBeforeEntryNeverRetrievesAndAllowsRetry()
        {
            int observations = 0;
            int retrievals = 0;
            SetDiscovery(
                (_, received) =>
                {
                    retrievals++;
                    received(new DiscoveryNode());
                },
                observeBudget: budget =>
                {
                    if (++observations != 1)
                        return;
                    budget.CancelAfter(0);
                    Assert.IsTrue(SpinWait.SpinUntil(() => budget.IsCancellationRequested, TimeSpan.FromSeconds(TestUtilities.TaskWaitSeconds)));
                }
            );
            var expired = _service.GetTestsAsync(TestMode.EditMode);
            Assert.IsInstanceOf<TimeoutException>(ObserveFailure(expired));
            Assert.AreEqual(0, retrievals, "An expired admission must never invoke native retrieval.");
            Assert.AreEqual(1, (await _service.GetTestsAsync(TestMode.EditMode)).Count);
            Assert.AreEqual(1, retrievals);
        }

        [Test]
        public async Task Discovery_BudgetObserverFailureDisposesObservationAndAllowsRetry()
        {
            int observations = 0;
            CancellationTokenSource captured = null;
            SetDiscovery(
                (_, received) => received(new DiscoveryNode()),
                observeBudget: budget =>
                {
                    if (++observations != 1)
                        return;
                    captured = budget;
                    throw new InvalidOperationException("Injected budget observer failure");
                }
            );
            var failed = _service.GetTestsAsync(TestMode.EditMode);
            StringAssert.Contains("Injected budget observer failure", ObserveFailure(failed).Message);
            Assert.Throws<ObjectDisposedException>(() => captured.CancelAfter(0));
            Assert.AreEqual(1, (await _service.GetTestsAsync(TestMode.EditMode)).Count);
        }

        [Test]
        public async Task Discovery_TimeoutIgnoresLateCallbacksAndAllowsRetry()
        {
            Action<ITestAdaptor> callback = null;
            CancellationTokenSource observation = null;
            int retrievals = 0;
            SetDiscovery(
                (_, received) =>
                {
                    retrievals++;
                    if (retrievals == 1)
                        callback = received;
                    else
                        received(new DiscoveryNode());
                },
                observeBudget: budget => observation = budget
            );
            var discovery = _service.GetTestsAsync(TestMode.EditMode);
            Assert.IsNotNull(callback, "The retrieval callback must be captured before expiring its observation.");
            observation.CancelAfter(0);
            Assert.AreSame(discovery, await Task.WhenAny(discovery, Task.Delay(TimeSpan.FromSeconds(TestUtilities.TaskWaitSeconds))));
            Assert.IsInstanceOf<TimeoutException>(ObserveFailure(discovery));
            var discarded = new DiscoveryNode { Unexpected = true };
            callback(discarded);
            callback(discarded);
            Assert.AreEqual(0, discarded.Reads);
            Assert.IsTrue(discovery.IsFaulted);
            var results = await _service.GetTestsAsync(TestMode.EditMode);
            Assert.AreEqual(1, results.Count);
            Assert.AreEqual(2, retrievals);
        }

        [Test]
        public async Task Discovery_StartupFailurePreservesErrorAndAllowsRetry()
        {
            int retrievals = 0;
            SetDiscovery(
                (_, received) =>
                {
                    if (++retrievals == 1)
                        throw new InvalidOperationException("Retrieval startup failed");
                    received(new DiscoveryNode());
                }
            );
            var failed = _service.GetTestsAsync(TestMode.EditMode);
            StringAssert.Contains("Retrieval startup failed", ObserveFailure(failed).Message);
            var results = await _service.GetTestsAsync(TestMode.EditMode);
            Assert.AreEqual(1, results.Count);
            Assert.AreEqual(2, retrievals);
        }

        [Test]
        public async Task Discovery_StartupFailurePreservesErrorAfterCallbackOrCancellationWins()
        {
            foreach (bool cancel in new[] { false, true })
            {
                int retrievals = 0;
                var discarded = new DiscoveryNode { Unexpected = true };
                SetDiscovery(
                    (_, received) =>
                    {
                        if (++retrievals == 1)
                        {
                            if (cancel)
                                _service.Dispose();
                            else
                                received(discarded);
                            throw new InvalidOperationException("Retrieval failed after completion");
                        }
                        received(new DiscoveryNode());
                    }
                );
                var failed = _service.GetTestsAsync(TestMode.EditMode);
                StringAssert.Contains("Retrieval failed after completion", ObserveFailure(failed).Message);
                Assert.IsTrue(failed.IsFaulted, "A synchronous startup failure must retain its original exception.");
                Assert.AreEqual(0, discarded.Reads);
                if (!cancel)
                {
                    var results = await _service.GetTestsAsync(TestMode.EditMode);
                    Assert.AreEqual(1, results.Count, "Startup failure after an accepted callback must release its slot.");
                }
            }
        }

        [Test]
        public void Discovery_AcceptedCallbackWinsTimeoutWhileContinuationIsPaused()
        {
            var previous = SynchronizationContext.Current;
            var paused = new PausedContext();
            try
            {
                SynchronizationContext.SetSynchronizationContext(paused);
                Action<ITestAdaptor> callback = null;
                CancellationTokenSource observation = null;
                SetDiscovery((_, received) => callback = received, observeBudget: budget => observation = budget);
                var discovery = _service.GetTestsAsync(TestMode.EditMode);
                Assert.IsNotNull(callback, "The retrieval callback must be captured before expiring its observation.");
                callback(new DiscoveryNode());
                observation.CancelAfter(0);
                Assert.IsTrue(
                    SpinWait.SpinUntil(() => observation.IsCancellationRequested, TimeSpan.FromSeconds(TestUtilities.TaskWaitSeconds)),
                    "The real observation timer must fire while its accepted continuation is paused."
                );
                var deadline = System.Diagnostics.Stopwatch.StartNew();
                while (!discovery.IsCompleted && deadline.Elapsed.TotalSeconds < TestUtilities.TaskWaitSeconds)
                {
                    paused.Drain();
                    Thread.Sleep(1);
                }
                Assert.IsTrue(discovery.IsCompleted);
                Assert.AreEqual(1, discovery.GetAwaiter().GetResult().Count, "A timeout must not replace an already accepted root.");
                var discarded = new DiscoveryNode { Unexpected = true };
                callback(discarded);
                Assert.AreEqual(0, discarded.Reads);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }
        }

        [Test]
        public void Discovery_DelayedFirstContinuationCannotStartSecondModeAfterBudget()
        {
            var previous = SynchronizationContext.Current;
            var paused = new PausedContext();
            try
            {
                SynchronizationContext.SetSynchronizationContext(paused);
                Action<ITestAdaptor> callback = null;
                CancellationTokenSource observation = null;
                int calls = 0;
                SetDiscovery(
                    (_, received) =>
                    {
                        calls++;
                        callback = received;
                    },
                    observeBudget: budget => observation = budget
                );
                var discovery = _service.GetTestsAsync(null);
                Assert.IsNotNull(callback, "The first-mode retrieval must enter before expiring the shared observation.");
                callback(new DiscoveryNode());
                observation.CancelAfter(0);
                Assert.IsTrue(
                    SpinWait.SpinUntil(() => observation.IsCancellationRequested, TimeSpan.FromSeconds(TestUtilities.TaskWaitSeconds)),
                    "The real shared observation timer must fire before the first continuation resumes."
                );
                var watchdog = System.Diagnostics.Stopwatch.StartNew();
                while (!discovery.IsCompleted && watchdog.Elapsed.TotalSeconds < TestUtilities.TaskWaitSeconds)
                {
                    paused.Drain();
                    Thread.Sleep(1);
                }
                Assert.IsTrue(discovery.IsCompleted);
                Assert.Throws<TimeoutException>(() => discovery.GetAwaiter().GetResult());
                Assert.AreEqual(1, calls, "No second-mode retrieval may begin after the shared deadline.");
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }
        }

        private static void SetCurrent(string id) => typeof(TestJobManager).GetField("_currentJobId", StaticPrivate).SetValue(null, id);

        private static Exception ObserveFailure(Task task)
        {
            Assert.IsTrue(task.IsCompleted, "A startup exception must complete synchronously without pumping Editor updates.");
            try
            {
                task.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                return ex;
            }
            Assert.Fail("Expected the injected scheduling failure.");
            return null;
        }
    }
}

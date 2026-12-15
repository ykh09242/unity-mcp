using System;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Services.Transport;
using NUnit.Framework;
using UnityEditor;

namespace MCPForUnityTests.Editor.Services
{
    /// <summary>
    /// Tests for the HTTP reload-resume flag semantics (#1229): the flag must survive
    /// multi-pass compile boundaries and only be consumed on success, cancel, or exhaustion.
    /// Uses fake transports and a zero-delay retry schedule so every path completes
    /// synchronously (UTF 1.1 cannot run async tests).
    /// </summary>
    public class HttpBridgeReloadHandlerTests : TransportPreferenceTestBase
    {
        private static readonly TimeSpan[] ZeroSchedule = { TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero };

        private FakeTransportClient _fakeClient;
        private TransportManager _manager;
        private bool _savedResumeFlag;
        private bool _savedUseHttpTransport;
        private string _savedResumeStatus;
        private string _savedIdentity;
        private bool _savedLatch;

        [SetUp]
        public void SetUp()
        {
            if (Environment.GetEnvironmentVariable("UNITY_MCP_OWNED_TRANSPORT_TESTS") == "1")
                UnityEngine.Debug.Log("Owned lifecycle test: " + TestContext.CurrentContext.Test.FullName);

            _savedLatch = SessionState.GetBool(HttpAutoStartHandler.SessionInitKey, false);
            _savedIdentity = SessionState.GetString(HttpBridgeReloadHandler.DestinationKey, "");
            _savedResumeFlag = SessionState.GetBool(HttpBridgeReloadHandler.ResumeSessionKey, false);
            _savedResumeStatus = HttpBridgeReloadHandler.ResumeStatus;
            _savedUseHttpTransport = EditorPrefs.GetBool(EditorPrefKeys.UseHttpTransport, true);

            SessionState.EraseBool(HttpBridgeReloadHandler.ResumeSessionKey);

            _fakeClient = new FakeTransportClient();
            _manager = new TransportManager();
            _manager.Configure(() => _fakeClient, () => _fakeClient);
            MCPServiceLocator.Register(_manager);

            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, true);
            EditorConfigurationCache.Instance.Refresh();
        }

        [TearDown]
        public void TearDown()
        {
            HttpBridgeReloadHandler.CancelPendingResume();
            // Stored-false and absent are indistinguishable: every read uses GetBool(key, false).
            SessionState.SetBool(HttpAutoStartHandler.SessionInitKey, _savedLatch);
            SessionState.SetString(HttpBridgeReloadHandler.DestinationKey, _savedIdentity);
            SessionState.SetBool(HttpBridgeReloadHandler.ResumeSessionKey, _savedResumeFlag);
            SessionState.SetString(HttpBridgeReloadHandler.ResumeStatusSessionKey, _savedResumeStatus);
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, _savedUseHttpTransport);
            EditorConfigurationCache.Instance.Refresh();
            // Register retires the previous owner; a saved instance cannot be restored.
            MCPServiceLocator.Register(new TransportManager());
        }

        private static bool ResumeFlagSet => SessionState.GetBool(HttpBridgeReloadHandler.ResumeSessionKey, false);

        private void StartBridge()
        {
            Task<bool> start = _manager.StartAsync(TransportMode.Http);
            Assert.IsTrue(start.IsCompleted && start.Result, "fake bridge should start synchronously");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ChangedDestinationCancelsPendingConnection(bool duringRetry)
        {
            SessionState.SetBool(HttpAutoStartHandler.SessionInitKey, false);
            StartBridge();
            HttpBridgeReloadHandler.OnBeforeAssemblyReloadCore(_manager);
            if (duringRetry)
                Assert.IsTrue(HttpBridgeReloadHandler.OnAfterAssemblyReloadCore());
            SessionState.SetString(HttpBridgeReloadHandler.DestinationKey, "previous-endpoint");
            if (duringRetry)
                HttpBridgeReloadHandler.ResumeHttpWithRetriesAsync(ZeroSchedule, () => false).GetAwaiter().GetResult();
            else
                Assert.IsFalse(HttpBridgeReloadHandler.OnAfterAssemblyReloadCore());
            Assert.IsFalse(ResumeFlagSet);
            Assert.AreEqual(HttpAutoStartHandler.TickDecision.Skip, HttpAutoStartHandler.TickCore(false));
            Assert.AreEqual(1, _fakeClient.StartCalls);
        }

        [Test]
        public void BeforeReloadCore_BridgeRunning_SetsFlagAndForceStops()
        {
            StartBridge();

            HttpBridgeReloadHandler.OnBeforeAssemblyReloadCore(_manager);

            Assert.IsTrue(ResumeFlagSet, "flag should be set when the bridge was running");
            Assert.IsFalse(_manager.IsRunning(TransportMode.Http), "bridge should be force-stopped before reload");
        }

        [Test]
        public void BeforeReloadCore_DisconnectedAfterStart_PreservesReconnectIntent()
        {
            var client = new DisconnectedHttpClient();
            var manager = new TransportManager();
            manager.Configure(() => client, () => client);
            Task<bool> start = manager.StartAsync(TransportMode.Http);
            Assert.IsTrue(start.IsCompleted, "BeforeReload disconnected: fake start did not complete synchronously");
            Assert.IsTrue(start.Result);
            Assert.IsFalse(manager.IsRunning(TransportMode.Http));
            bool savedLatch = SessionState.GetBool(HttpAutoStartHandler.SessionInitKey, false);
            try
            {
                SessionState.SetBool(HttpAutoStartHandler.SessionInitKey, true);
                HttpBridgeReloadHandler.OnBeforeAssemblyReloadCore(manager);
                Assert.IsTrue(ResumeFlagSet);
                Assert.IsFalse(manager.HasConnectionIntent(TransportMode.Http));
                Assert.IsTrue(HttpBridgeReloadHandler.OnAfterAssemblyReloadCore(), "the auto-start latch must not suppress reload resume");
            }
            finally
            {
                SessionState.SetBool(HttpAutoStartHandler.SessionInitKey, savedLatch);
            }
        }

        [Test]
        public void BeforeReloadCore_ExplicitStop_DoesNotRestoreConnection()
        {
            StartBridge();
            Task stop = _manager.StopAsync(TransportMode.Http);
            Assert.IsTrue(stop.IsCompleted, "BeforeReload explicit stop: fake stop did not complete synchronously");
            stop.GetAwaiter().GetResult();
            HttpBridgeReloadHandler.OnBeforeAssemblyReloadCore(_manager);
            Assert.IsFalse(ResumeFlagSet);
        }

        [Test]
        public void BeforeReloadCore_Connecting_PreservesIntentAndRetiresStart()
        {
            var client = new ConnectingHttpClient();
            var manager = new TransportManager();
            manager.Configure(() => client, () => client);
            Task<bool> pending = manager.StartAsync(TransportMode.Http);
            HttpBridgeReloadHandler.OnBeforeAssemblyReloadCore(manager);
            Assert.IsTrue(ResumeFlagSet);
            client.Pending.SetResult(true);
            Assert.IsTrue(pending.IsCompleted, "BeforeReload connecting: retired start continuation was deferred");
            Assert.IsFalse(pending.Result);
            Assert.IsFalse(manager.HasConnectionIntent(TransportMode.Http));
        }

        private sealed class ConnectingHttpClient : IMcpTransportClient
        {
            public readonly TaskCompletionSource<bool> Pending = new TaskCompletionSource<bool>();
            public bool IsConnected => false;
            public string TransportName => "http";
            public TransportState State => TransportState.Disconnected("http");

            public Task<bool> StartAsync() => Pending.Task;

            public Task StopAsync() => Task.CompletedTask;

            public Task<bool> VerifyAsync() => Task.FromResult(false);

            public Task ReregisterToolsAsync() => Task.CompletedTask;
        }

        private sealed class DisconnectedHttpClient : IMcpTransportClient
        {
            public bool IsConnected => false;
            public string TransportName => "http";
            public TransportState State => TransportState.Disconnected("http", "reconnecting");

            public Task<bool> StartAsync() => Task.FromResult(true);

            public Task StopAsync() => Task.CompletedTask;

            public Task<bool> VerifyAsync() => Task.FromResult(false);

            public Task ReregisterToolsAsync() => Task.CompletedTask;
        }

        [Test]
        public void BeforeReloadCore_BridgeNotRunning_PreservesPendingFlag()
        {
            HttpBridgeReloadHandler.RecordResume(HttpEndpointUtility.ConnectionIdentity());

            HttpBridgeReloadHandler.OnBeforeAssemblyReloadCore(_manager);

            Assert.IsTrue(ResumeFlagSet, "a pending resume must survive a reload boundary where the bridge is down (#1229 multi-pass compile)");
        }

        [Test]
        public void AfterReloadCore_NoFlag_DoesNotResume()
        {
            Assert.IsFalse(HttpBridgeReloadHandler.OnAfterAssemblyReloadCore());
        }

        [Test]
        public void AfterReloadCore_FlagSetHttpSelected_ResumesAndKeepsFlag()
        {
            HttpBridgeReloadHandler.RecordResume(HttpEndpointUtility.ConnectionIdentity());

            Assert.IsTrue(HttpBridgeReloadHandler.OnAfterAssemblyReloadCore());
            Assert.IsTrue(ResumeFlagSet, "flag is only consumed when the resume actually succeeds");
        }

        [Test]
        public void AfterReloadCore_FlagSetStdioSelected_ClearsFlagAndSkips()
        {
            HttpBridgeReloadHandler.RecordResume(HttpEndpointUtility.ConnectionIdentity());
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, false);
            EditorConfigurationCache.Instance.Refresh();

            Assert.IsFalse(HttpBridgeReloadHandler.OnAfterAssemblyReloadCore());
            Assert.IsFalse(ResumeFlagSet, "switching transports cancels the pending resume");
        }

        [Test]
        public void Resume_Success_ConnectsAndClearsFlag()
        {
            HttpBridgeReloadHandler.RecordResume(HttpEndpointUtility.ConnectionIdentity());

            Task resume = HttpBridgeReloadHandler.ResumeHttpWithRetriesAsync(ZeroSchedule, () => false);

            Assert.IsTrue(resume.IsCompleted, "resume should complete synchronously with fakes");
            Assert.IsTrue(_manager.IsRunning(TransportMode.Http));
            Assert.AreEqual(1, _fakeClient.StartCalls);
            Assert.IsFalse(ResumeFlagSet);
        }

        [Test]
        public void Resume_Exhaustion_ClearsFlagAfterAllAttempts()
        {
            _fakeClient.StartResult = false;
            HttpBridgeReloadHandler.RecordResume(HttpEndpointUtility.ConnectionIdentity());

            Task resume = HttpBridgeReloadHandler.ResumeHttpWithRetriesAsync(ZeroSchedule, () => false);

            Assert.IsTrue(resume.IsCompleted, "resume should complete synchronously with fakes");
            Assert.AreEqual(ZeroSchedule.Length, _fakeClient.StartCalls);
            Assert.IsFalse(ResumeFlagSet, "exhaustion erases the flag so later reload boundaries don't replay the failure loop");
            StringAssert.Contains("Resume failed after 3 attempts", HttpBridgeReloadHandler.ResumeStatus);
            StringAssert.Contains("reconnect manually", HttpBridgeReloadHandler.ResumeStatus);
        }

        [Test]
        public void Resume_EditorBecomesBusy_DefersWithoutConsumingFlag()
        {
            // Given a pending connection and a newly started compilation/import.
            HttpBridgeReloadHandler.RecordResume(HttpEndpointUtility.ConnectionIdentity());
            // When recovery attempts to run while the editor is busy.
            Task resume = HttpBridgeReloadHandler.ResumeHttpWithRetriesAsync(ZeroSchedule, () => true);
            // Then no connection is attempted and the next editor tick retains the work.
            Assert.IsTrue(resume.IsCompleted);
            Assert.AreEqual(0, _fakeClient.StartCalls);
            Assert.IsTrue(ResumeFlagSet);
            StringAssert.Contains("compilation or asset import", HttpBridgeReloadHandler.ResumeStatus);
            HttpBridgeReloadHandler.CancelPendingResume();
        }

        [Test]
        public void Resume_FlagErasedMidLoop_StopsRetrying()
        {
            _fakeClient.StartResult = false;
            // Simulates End Session / transport switch cancelling while a retry is in flight.
            _fakeClient.OnStart = () => SessionState.EraseBool(HttpBridgeReloadHandler.ResumeSessionKey);
            HttpBridgeReloadHandler.RecordResume(HttpEndpointUtility.ConnectionIdentity());

            Task resume = HttpBridgeReloadHandler.ResumeHttpWithRetriesAsync(ZeroSchedule, () => false);

            Assert.IsTrue(resume.IsCompleted, "resume should complete synchronously with fakes");
            Assert.AreEqual(1, _fakeClient.StartCalls, "erasing the flag must abort the retry loop");
        }

        [Test]
        public void Resume_BridgeAlreadyRunning_ClearsFlagWithoutRestart()
        {
            StartBridge();
            HttpBridgeReloadHandler.RecordResume(HttpEndpointUtility.ConnectionIdentity());

            Task resume = HttpBridgeReloadHandler.ResumeHttpWithRetriesAsync(ZeroSchedule, () => false);

            Assert.IsTrue(resume.IsCompleted, "resume should complete synchronously with fakes");
            Assert.AreEqual(1, _fakeClient.StartCalls, "a session established while the resume waited must not be bounced");
            Assert.IsFalse(ResumeFlagSet);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Resume_FinalRetiredFaultPreservesNewPendingIntent(bool replaceOwner)
        {
            // Given a final resume attempt suspended at a controlled transport boundary.
            var client = new ConnectingHttpClient();
            var manager = new TransportManager();
            manager.Configure(() => client, () => client);
            MCPServiceLocator.Register(manager);
            SynchronizationContext saved = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            try
            {
                HttpBridgeReloadHandler.RecordResume(HttpEndpointUtility.ConnectionIdentity());
                Task resume = HttpBridgeReloadHandler.ResumeHttpWithRetriesAsync(new[] { TimeSpan.Zero }, () => false);
                Assert.IsFalse(resume.IsCompleted);
                if (replaceOwner)
                    MCPServiceLocator.Register(new TransportManager());
                else
                    HttpBridgeReloadHandler.CancelPendingResume();
                HttpBridgeReloadHandler.RecordResume(HttpEndpointUtility.ConnectionIdentity());
                SessionState.SetString(HttpBridgeReloadHandler.ResumeStatusSessionKey, "new-owner-intent");

                // When the retired final attempt faults after newer pending intent is recorded.
                client.Pending.SetException(new InvalidOperationException("retired-start-failure"));

                // Then completion preserves the newer flag and status instead of exhausting them.
                Assert.IsTrue(resume.IsCompleted);
                resume.GetAwaiter().GetResult();
                Assert.IsTrue(ResumeFlagSet);
                Assert.AreEqual("new-owner-intent", HttpBridgeReloadHandler.ResumeStatus);
            }
            finally
            {
                HttpBridgeReloadHandler.CancelPendingResume();
                client.Pending.TrySetResult(false);
                SynchronizationContext.SetSynchronizationContext(saved);
            }
        }

        [Test]
        public void Scenario_MultiPassCompile_ResumesAtSecondBoundary()
        {
            // Pass 1 begins: bridge running when the first reload hits.
            StartBridge();
            HttpBridgeReloadHandler.OnBeforeAssemblyReloadCore(_manager);
            Assert.IsTrue(ResumeFlagSet);
            Assert.IsFalse(_manager.IsRunning(TransportMode.Http));

            // After pass 1: still compiling, so the resume tick defers — flag must not be consumed.
            Assert.IsTrue(HttpBridgeReloadHandler.OnAfterAssemblyReloadCore());
            Assert.IsTrue(ResumeFlagSet);

            // Pass 2 begins with the bridge down. The old code deleted the flag at this
            // boundary, which is exactly how #1229 lost the resume permanently.
            HttpBridgeReloadHandler.OnBeforeAssemblyReloadCore(_manager);
            Assert.IsTrue(ResumeFlagSet);

            // After pass 2: editor idle, resume runs and reconnects.
            Assert.IsTrue(HttpBridgeReloadHandler.OnAfterAssemblyReloadCore());
            Task resume = HttpBridgeReloadHandler.ResumeHttpWithRetriesAsync(ZeroSchedule, () => false);
            Assert.IsTrue(resume.IsCompleted, "resume should complete synchronously with fakes");
            Assert.IsTrue(_manager.IsRunning(TransportMode.Http));
            Assert.IsFalse(ResumeFlagSet);
        }
    }
}

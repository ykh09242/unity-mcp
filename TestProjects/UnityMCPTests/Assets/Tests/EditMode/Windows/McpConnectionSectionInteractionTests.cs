using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Clients.Configurators;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Services.Transport;
using MCPForUnity.Editor.Windows;
using MCPForUnity.Editor.Windows.Components.Connection;
using MCPForUnityTests.Editor.Helpers;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace MCPForUnityTests.Editor.Windows
{
    public class McpConnectionDisplayTests
    {
        [Test]
        public void LocalServerSummaryTracksAvailabilityWithoutStartingOrStoppingAServer()
        {
            // Render synthetic observations only. The normal constructor also reads connection preferences and schedules probes.
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var type = typeof(McpConnectionSection);
            var section = (McpConnectionSection)FormatterServices.GetUninitializedObject(type);
            var root = AssetDatabase
                .LoadAssetAtPath<VisualTreeAsset>("Packages/com.ykh09242.unity-mcp/Editor/Windows/Components/Connection/McpConnectionSection.uxml")
                .CloneTree();
            type.GetField("<Root>k__BackingField", flags).SetValue(section, root);
            type.GetMethod("CacheUIElements", flags).Invoke(section, null);
            var state = root.Q<Label>("local-server-state");
            var details = root.Q<Label>("local-server-status");
            var indicator = root.Q("local-server-indicator");
            var button = root.Q<Button>("start-http-server-button");
            void Show(LocalHttpServerState? observed, bool allowed = true, string failure = null)
            {
                type.GetField("localProbeHasResult", flags).SetValue(section, observed.HasValue);
                type.GetField("lastLocalServerState", flags).SetValue(section, observed ?? LocalHttpServerState.Unavailable);
                type.GetMethod("ShowLocalServerAvailability", flags).Invoke(section, new object[] { allowed, allowed ? null : "Invalid URL", failure });
            }

            Show(null);
            Assert.AreEqual("Checking…", state.text);
            Assert.IsFalse(button.enabledSelf);
            Show(LocalHttpServerState.Unavailable, allowed: false);
            Assert.IsFalse(button.enabledSelf);
            Assert.AreEqual("URL blocked", state.text);
            Assert.IsTrue(indicator.ClassListContains("warning"));
            Show(LocalHttpServerState.Unavailable, failure: "Launcher exited.");
            Assert.AreEqual("Launch failed", state.text);
            Assert.AreEqual("Launcher exited.", details.text);
            Assert.IsFalse(details.ClassListContains("hidden"));
            Assert.IsTrue(button.ClassListContains("primary-button"));
            Show(LocalHttpServerState.OwnedServer);
            Assert.AreEqual("Running", state.text);
            Assert.AreEqual("Stop Server", button.text);
            Assert.IsFalse(button.ClassListContains("primary-button"));
            Assert.IsTrue(indicator.ClassListContains("connected"));
            Assert.IsFalse(indicator.ClassListContains("warning"));
            Assert.IsTrue(details.ClassListContains("hidden"));
            Show(LocalHttpServerState.ExternalServer);
            Assert.AreEqual(DisplayStyle.None, button.style.display.value);
            StringAssert.Contains("managed elsewhere", details.text);
            Show(LocalHttpServerState.Unavailable);
            Assert.AreEqual("Not running", state.text);
            Assert.IsTrue(details.ClassListContains("hidden"));
            Assert.IsFalse(indicator.ClassListContains("connected"));
            Assert.AreEqual("Start Server", button.text);
            Assert.AreEqual(DisplayStyle.Flex, button.style.display.value);
            Assert.IsTrue(button.enabledSelf);
            Assert.IsTrue(button.ClassListContains("primary-button"));
        }
    }

    [TestFixture]
    [Parallelizable(ParallelScope.None)]
    public class McpConnectionSectionInteractionTests : MCPForUnityTests.Editor.TemporaryTransportTestBase
    {
        private const BindingFlags InstanceFlags = BindingFlags.Instance | BindingFlags.NonPublic;
        private const BindingFlags StaticFlags = BindingFlags.Static | BindingFlags.NonPublic;
        private readonly Dictionary<string, object> services = new();
        private readonly Dictionary<string, (bool exists, string value)> stringPrefs = new();
        private readonly Dictionary<string, (bool exists, bool value)> sessionPrefs = new();
        private bool hadPort;
        private int previousPort;
        private bool previousHttp;
        private bool hadHttp;
        private bool wasPinned;
        private int previousGeneration;
        private FakeBridge bridge;
        private FakeServer server;
        private RemoteKeyStorageTestScope credentialScope;

        [SetUp]
        public void SetUp()
        {
            credentialScope = new RemoteKeyStorageTestScope();
            foreach (string name in new[] { "_bridgeService", "_serverManagementService" })
                services[name] = typeof(MCPServiceLocator).GetField(name, StaticFlags).GetValue(null);
            foreach (string key in new[] { EditorPrefKeys.HttpBaseUrl, EditorPrefKeys.HttpRemoteBaseUrl, EditorPrefKeys.HttpTransportScope })
                stringPrefs[key] = (EditorPrefs.HasKey(key), EditorPrefs.GetString(key));
            hadHttp = EditorPrefs.HasKey(EditorPrefKeys.UseHttpTransport);
            previousHttp = EditorPrefs.GetBool(EditorPrefKeys.UseHttpTransport, true);
            wasPinned = SessionState.GetBool("MCPForUnity.ForceStdioForSession", false);
            hadPort = EditorPrefs.HasKey(EditorPrefKeys.UnitySocketPort);
            previousPort = EditorPrefs.GetInt(EditorPrefKeys.UnitySocketPort);
            previousGeneration = (int)typeof(McpConnectionSection).GetField("autoStartGeneration", StaticFlags).GetValue(null);
            typeof(McpConnectionSection).GetField("autoStartGeneration", StaticFlags).SetValue(null, 0);
            foreach (
                string key in new[]
                {
                    "MCPForUnity.ResumeHttpAfterReload",
                    HttpAutoStartHandler.SessionInitKey,
                    "HttpAutoStartHandler.ConnectPending",
                    "MCPForUnity.ResumeHttpAfterReload.Migrated",
                    StdioBridgeReloadHandler.ResumeSessionKey,
                    StdioBridgeReloadHandler.ResumeSessionKey + ".Migrated",
                }
            )
            {
                bool value = SessionState.GetBool(key, false);
                sessionPrefs[key] = (value == SessionState.GetBool(key, true), value);
            }
            bridge = new FakeBridge();
            server = new FakeServer();
            MCPServiceLocator.Register<IBridgeControlService>(bridge);
            MCPServiceLocator.Register<IServerManagementService>(server);
            UseTemporaryTransport();
            EditorConfigurationCache.Instance.UnpinStdioForSession();
            EditorConfigurationCache.Instance.SetUseHttpTransport(false);
            EditorConfigurationCache.Instance.SetHttpTransportScope("local");
            EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://127.0.0.1:8080");
            EditorPrefs.SetString(EditorPrefKeys.HttpRemoteBaseUrl, "https://server-a.example");
            credentialScope.Preferences[EditorPrefKeys.ApiKey] = "memory-key";
            EditorPrefs.SetInt(EditorPrefKeys.UnitySocketPort, 1234);
            SessionState.EraseBool(StdioBridgeReloadHandler.ResumeSessionKey);
        }

        [TearDown]
        public void TearDown()
        {
            credentialScope.Dispose();
            EditorConfigurationCache.Instance.SetUseHttpTransport(previousHttp);
            if (!hadHttp)
                EditorPrefs.DeleteKey(EditorPrefKeys.UseHttpTransport);
            foreach (var pref in stringPrefs)
            {
                if (pref.Value.exists)
                    EditorPrefs.SetString(pref.Key, pref.Value.value);
                else
                    EditorPrefs.DeleteKey(pref.Key);
            }
            if (hadPort)
                EditorPrefs.SetInt(EditorPrefKeys.UnitySocketPort, previousPort);
            else
                EditorPrefs.DeleteKey(EditorPrefKeys.UnitySocketPort);
            if (wasPinned)
                EditorConfigurationCache.Instance.PinStdioForSession();
            EditorConfigurationCache.Instance.Refresh();
            typeof(McpConnectionSection).GetField("autoStartGeneration", StaticFlags).SetValue(null, previousGeneration);
            foreach (var pref in sessionPrefs)
            {
                if (pref.Value.exists)
                    SessionState.SetBool(pref.Key, pref.Value.value);
                else
                    SessionState.EraseBool(pref.Key);
            }
            foreach (var service in services)
                typeof(MCPServiceLocator).GetField(service.Key, StaticFlags).SetValue(null, service.Value);
            services.Clear();
            stringPrefs.Clear();
            sessionPrefs.Clear();
        }

        [Test]
        public void StatusPoll_PreservesTypedPortUntilCommit()
        {
            var section = CreateSection();
            var field = Get<TextField>(section, "unityPortField");
            ChangePort(field, "9876");
            Assert.IsTrue(Get<bool>(section, "unityPortDirty"));
            section.UpdateConnectionStatus();
            section.UpdateConnectionStatus();
            Assert.AreEqual("9876", field.value);
            Assert.AreEqual(1234, EditorPrefs.GetInt(EditorPrefKeys.UnitySocketPort));
        }

        [TestCase("")]
        [TestCase("invalid")]
        [TestCase("0")]
        [TestCase("-1")]
        public void InvalidPortCommit_RevertsAndClearsDirtyState(string draft)
        {
            var section = CreateSection();
            var field = Get<TextField>(section, "unityPortField");
            ChangePort(field, draft);
            Invoke(section, "PersistUnityPortFromField");
            Assert.AreEqual(bridge.CurrentPort.ToString(), field.value);
            Assert.IsFalse(Get<bool>(section, "unityPortDirty"));
            Assert.AreEqual(1234, EditorPrefs.GetInt(EditorPrefKeys.UnitySocketPort));
        }

        [Test]
        public void RunningBridgePort_OverridesDraftWithoutMarkingItDirty()
        {
            var section = CreateSection();
            var field = Get<TextField>(section, "unityPortField");
            ChangePort(field, "9876");
            bridge.Running = true;
            section.UpdateConnectionStatus();
            Assert.AreEqual(bridge.CurrentPort.ToString(), field.value);
            Assert.IsFalse(field.enabledSelf);
            Assert.IsFalse(Get<bool>(section, "unityPortDirty"));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void StatusPoll_KeepsConnectionActionDisabledWhileBusy(bool running)
        {
            var section = CreateSection();
            bridge.Running = running;
            Set(section, "connectionToggleInProgress", true);
            section.UpdateConnectionStatus();
            Assert.IsFalse(Get<Button>(section, "connectionToggleButton").enabledSelf);
            Set(section, "connectionToggleInProgress", false);
            section.UpdateConnectionStatus();
            Assert.IsTrue(Get<Button>(section, "connectionToggleButton").enabledSelf);
        }

        [UnityTest]
        public IEnumerator PendingLocalLaunch_DoesNotConnectAfterContextChanges()
        {
            foreach (string change in new[] { "stdio", "remote", "url", "generation" })
            {
                var section = CreateSection();
                UseHttp("local");
                HttpEndpointUtility.SaveLocalBaseUrl("http://127.0.0.1:8080");
                server.Reachable = false;
                Task pending = (Task)Invoke(section, "TryAutoStartSessionAsync");
                ChangeContext(section, change);
                server.Reachable = true;
                yield return Complete(pending);
                Assert.AreEqual(0, bridge.StartCalls, change);
                Assert.AreEqual(0, bridge.StopCalls);
                Assert.AreEqual(0, server.StopCalls);
            }
        }

        [Test]
        public void StdioResumeCanBeCanceledBeforeListenerConnects()
        {
            var section = CreateSection();
            SessionState.SetBool(StdioBridgeReloadHandler.ResumeSessionKey, true);
            section.UpdateConnectionStatus();
            var toggle = Get<Button>(section, "connectionToggleButton");
            Assert.IsTrue(toggle.enabledSelf);
            Assert.AreEqual("Stop Reconnecting", toggle.text);
            Invoke(section, "OnConnectionToggleClicked");
            Assert.AreEqual(1, bridge.StopCalls);
            Assert.Zero(bridge.StartCalls);
            Assert.IsFalse(StdioBridgeReloadHandler.IsResumePending);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void PendingHttpRecoveryCanBeCanceledBeforeAConnectionExists(bool reload)
        {
            var section = CreateSection();
            UseHttp("local");
            var protocol = typeof(McpConnectionSection).GetNestedType("TransportProtocol", BindingFlags.NonPublic);
            Get<EnumField>(section, "transportDropdown").SetValueWithoutNotify((Enum)Enum.Parse(protocol, "HTTPLocal"));
            SessionState.SetBool(reload ? HttpBridgeReloadHandler.ResumeSessionKey : HttpAutoStartHandler.ConnectPendingKey, true);
            section.UpdateConnectionStatus();
            var toggle = Get<Button>(section, "connectionToggleButton");
            Assert.AreEqual(DisplayStyle.Flex, toggle.style.display.value);
            Assert.AreEqual("Stop Reconnecting", toggle.text);
            Assert.IsTrue(toggle.enabledSelf);
            Invoke(section, "OnConnectionToggleClicked");
            Assert.AreEqual(1, bridge.StopCalls);
            Assert.Zero(bridge.StartCalls);
            Assert.IsFalse(HttpBridgeReloadHandler.IsResumePending);
            Assert.IsFalse(SessionState.GetBool(HttpAutoStartHandler.ConnectPendingKey, false));
        }

        [TestCase("auto-start")]
        [TestCase("http-resume")]
        [TestCase("stdio-resume")]
        [TestCase("disconnect")]
        [TestCase("end-session")]
        [TestCase("connect")]
        [TestCase("start-session")]
        public void StaleSessionButtonNeverPerformsTheOppositeAction(string action)
        {
            bool stdio = action is "stdio-resume" or "end-session" or "start-session";
            var section = stdio ? CreateSection() : CreateLocalSection();
            server.Reachable = true;
            bridge.Running = action is "disconnect" or "end-session";
            if (action == "auto-start")
                SessionState.SetBool(HttpAutoStartHandler.ConnectPendingKey, true);
            if (action == "http-resume")
                SessionState.SetBool(HttpBridgeReloadHandler.ResumeSessionKey, true);
            if (action == "stdio-resume")
                SessionState.SetBool(StdioBridgeReloadHandler.ResumeSessionKey, true);
            section.UpdateConnectionStatus();
            var button = Get<Button>(section, "connectionToggleButton");
            string displayed = button.text;
            Assert.IsTrue(button.enabledSelf);
            Assert.AreEqual(DisplayStyle.Flex, button.style.display.value);

            // A pass or exhaustion between the last UI poll and the actual click.
            HttpAutoStartHandler.CancelPendingReconnect();
            HttpBridgeReloadHandler.CancelPendingResume();
            StdioBridgeReloadHandler.CancelPendingResume();
            bridge.Running = action is "connect" or "start-session";
            Invoke(section, "OnConnectionToggleClicked");
            Assert.AreEqual(0, bridge.StartCalls);
            Assert.AreEqual(0, bridge.StopCalls);
            Assert.AreNotEqual(displayed, button.text);

            bool stopping = bridge.Running;
            Invoke(section, "OnConnectionToggleClicked");
            Assert.AreEqual(stopping ? 0 : 1, bridge.StartCalls);
            Assert.AreEqual(stopping ? 1 : 0, bridge.StopCalls);
        }

        private static McpConnectionSection CreateLocalSection()
        {
            var section = CreateSection();
            UseHttp("local");
            var dropdown = Get<EnumField>(section, "transportDropdown");
            dropdown.SetValueWithoutNotify((Enum)Enum.Parse(dropdown.value.GetType(), "HTTPLocal"));
            Set(section, "startHttpServerButton", new Button());
            return section;
        }

        [UnityTest]
        public IEnumerator PublicStopDuringInitialServerInspectionPreventsLaunchAndConnect()
        {
            var section = CreateLocalSection();
            var client = new RetiringHttpClient();
            client.StopGate.SetResult(true);
            InstallClients(client, client);
            MCPServiceLocator.Register<IBridgeControlService>(new BridgeControlService());
            var gate = new TaskCompletionSource<LocalHttpServerState>();
            server.Inspection = gate.Task;
            server.LaunchSucceeds = true;
            Invoke(section, "OnHttpServerToggleClicked");
            Assert.IsTrue(Get<bool>(section, "httpServerToggleInProgress"));
            yield return Complete(MCPServiceLocator.Bridge.StopAsync());
            server.Inspection = null;
            gate.SetResult(LocalHttpServerState.Unavailable);
            double deadline = EditorApplication.timeSinceStartup + 3;
            while (Get<bool>(section, "httpServerToggleInProgress") && EditorApplication.timeSinceStartup < deadline)
                yield return null;
            Assert.IsFalse(Get<bool>(section, "httpServerToggleInProgress"));
            Assert.IsNull(server.StartedEndpoint);
            Assert.AreEqual(0, client.StartCalls);
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void OnlyASuccessfulManualLaunchTakesOverPendingRecovery(bool reload, bool succeeds)
        {
            var section = CreateLocalSection();
            string key = reload ? HttpBridgeReloadHandler.ResumeSessionKey : HttpAutoStartHandler.ConnectPendingKey;
            SessionState.SetBool(key, true);
            server.LaunchSucceeds = succeeds;
            Invoke(section, "OnHttpServerToggleClicked");
            Assert.AreEqual(HttpEndpointUtility.GetLocalBaseUrl(), server.StartedEndpoint);
            Assert.AreEqual(!succeeds, SessionState.GetBool(key, false));
            Assert.AreEqual(succeeds ? 1 : 0, bridge.StartCalls);
            Assert.Zero(bridge.StopCalls);
        }

        private static readonly string[] FirstConnectionOutcomes = { "failed", "faulted", "connected", "stopped" };
        private static readonly string[] LaunchRaceOwners = { "auto", "reload", "stop", "manual" };
        private static readonly string[] SecondLaunchResults = { "failed", "external", "double" };
        private static readonly string[] ReloadOwners = { "manual", "auto", "stopped" };

        [UnityTest]
        public IEnumerator SecondStartCannotDisplaceAPendingLaunch([ValueSource(nameof(SecondLaunchResults))] string result)
        {
            var section = CreateLocalSection();
            var other = CreateLocalSection();
            HttpBridgeReloadHandler.RecordResume(HttpEndpointUtility.ConnectionIdentity());
            var first = new TaskCompletionSource<LocalHttpServerState>();
            server.AfterLaunchInspection = first.Task;
            server.LaunchSucceeds = true;
            Invoke(section, "OnHttpServerToggleClicked");
            server.AfterLaunchInspection = null;
            server.State = result == "external" ? LocalHttpServerState.ExternalServer : LocalHttpServerState.Unavailable;
            server.LaunchSucceeds = result == "double";
            Invoke(other, "OnHttpServerToggleClicked");
            server.State = LocalHttpServerState.ExternalServer;
            first.SetResult(LocalHttpServerState.ExternalServer);
            double deadline = EditorApplication.timeSinceStartup + 2;
            while (HttpAutoStartHandler.IsConnectPending && EditorApplication.timeSinceStartup < deadline)
                yield return null;
            Assert.AreEqual(1, server.LaunchCalls);
            Assert.AreEqual(1, bridge.StartCalls);
            Assert.IsFalse(HttpAutoStartHandler.IsConnectPending || HttpBridgeReloadHandler.IsResumePending);
        }

        [UnityTest]
        public IEnumerator LaunchHandoffRetainsTheOriginalReloadPolicy([ValueSource(nameof(ReloadOwners))] string owner)
        {
            var section = CreateLocalSection();
            var client = new RetiringHttpClient();
            client.StopGate.SetResult(true);
            var manager = InstallClients(client, client);
            MCPServiceLocator.Register<IBridgeControlService>(new BridgeControlService());
            if (owner == "auto")
                SessionState.SetBool(HttpAutoStartHandler.ConnectPendingKey, true);
            else
                HttpBridgeReloadHandler.RecordResume(HttpEndpointUtility.ConnectionIdentity());
            server.LaunchSucceeds = true;
            server.AfterLaunchInspection = Task.FromResult(LocalHttpServerState.PortOccupied);
            Invoke(section, "OnHttpServerToggleClicked");
            try
            {
                Assert.AreEqual(1, server.LaunchCalls);
                if (owner == "stopped")
                    yield return Complete(MCPServiceLocator.Bridge.StopAsync());
                HttpBridgeReloadHandler.OnBeforeAssemblyReloadCore(manager);
                Assert.AreEqual(owner == "manual", HttpBridgeReloadHandler.OnAfterAssemblyReloadCore());
                Assert.AreEqual(owner == "auto", HttpAutoStartHandler.IsConnectPending);
                if (owner == "manual")
                    yield return Complete(HttpBridgeReloadHandler.ResumeHttpWithRetriesAsync(new[] { TimeSpan.Zero }, () => false));
                Assert.AreEqual(owner == "manual" ? 1 : 0, client.StartCalls);
            }
            finally
            {
                HttpBridgeReloadHandler.CancelPendingResume();
                HttpAutoStartHandler.CancelPendingReconnect();
            }
        }

        [UnityTest]
        public IEnumerator ManualLaunchLosingThePortRetainsExistingRecovery([ValueSource(nameof(LaunchRaceOwners))] string owner)
        {
            var section = CreateLocalSection();
            if (owner == "reload")
                HttpBridgeReloadHandler.RecordResume(HttpEndpointUtility.ConnectionIdentity());
            else if (owner != "manual")
                SessionState.SetBool(HttpAutoStartHandler.ConnectPendingKey, true);
            var first = new TaskCompletionSource<LocalHttpServerState>();
            server.AfterLaunchInspection = first.Task;
            server.LaunchSucceeds = true;
            server.Alive = false;
            server.LogPath = "fixture-launch.log";
            Invoke(section, "OnHttpServerToggleClicked");
            Assert.AreEqual(HttpEndpointUtility.GetLocalBaseUrl(), server.StartedEndpoint);
            double release = EditorApplication.timeSinceStartup + 1.1;
            while (EditorApplication.timeSinceStartup < release)
                yield return null;
            server.AfterLaunchInspection = null;
            first.SetResult(LocalHttpServerState.PortOccupied);
            yield return null;
            if (owner == "stop")
            {
                var otherWindow = CreateLocalSection();
                otherWindow.UpdateConnectionStatus();
                var toggle = Get<Button>(otherWindow, "connectionToggleButton");
                Assert.AreEqual(DisplayStyle.Flex, toggle.style.display.value);
                Assert.AreEqual("Stop Reconnecting", toggle.text);
                Invoke(otherWindow, "OnConnectionToggleClicked");
                Assert.AreEqual(1, bridge.StopCalls);
            }
            double deadline = EditorApplication.timeSinceStartup + 2;
            while (bridge.StartCalls == 0 && server.LaunchFailures == 0 && EditorApplication.timeSinceStartup < deadline)
                yield return null;
            Assert.AreEqual(owner is "auto" or "reload" ? 1 : 0, bridge.StartCalls);
            Assert.AreEqual(owner == "manual" ? 1 : 0, server.LaunchFailures);
            Assert.IsFalse(HttpAutoStartHandler.IsConnectPending || HttpBridgeReloadHandler.IsResumePending);
        }

        [UnityTest]
        public IEnumerator ManualLaunchWaitsForAnInFlightReloadConnection([ValueSource(nameof(FirstConnectionOutcomes))] string outcome)
        {
            var section = CreateLocalSection();
            var http = new RetiringHttpClient { FirstStart = new TaskCompletionSource<bool>() };
            var stdio = new RetiringHttpClient();
            http.StopGate.SetResult(true);
            stdio.StopGate.SetResult(true);
            var manager = InstallClients(http, stdio);
            MCPServiceLocator.Register<IBridgeControlService>(new BridgeControlService());
            HttpBridgeReloadHandler.RecordResume(HttpEndpointUtility.ConnectionIdentity());
            Task resume = HttpBridgeReloadHandler.ResumeHttpWithRetriesAsync(new[] { TimeSpan.Zero }, () => false);
            Assert.IsFalse(resume.IsCompleted);
            server.LaunchSucceeds = true;
            Invoke(section, "OnHttpServerToggleClicked");
            Assert.AreEqual(HttpEndpointUtility.GetLocalBaseUrl(), server.StartedEndpoint);
            Assert.AreEqual(1, http.StartCalls);
            if (outcome == "stopped")
                yield return Complete(MCPServiceLocator.Bridge.StopAsync());
            if (outcome == "faulted")
                http.FirstStart.SetException(new InvalidOperationException("Interrupted registration"));
            else
                http.FirstStart.SetResult(outcome == "connected");
            yield return Complete(resume);
            double deadline = EditorApplication.timeSinceStartup + 3;
            while (HttpAutoStartHandler.IsConnectPending && EditorApplication.timeSinceStartup < deadline)
                yield return null;
            Assert.IsFalse(HttpAutoStartHandler.IsConnectPending);
            Assert.AreEqual(outcome is "failed" or "faulted" ? 2 : 1, http.StartCalls);
            Assert.AreEqual(outcome != "stopped", manager.IsRunning(TransportMode.Http));
            Assert.IsFalse(HttpBridgeReloadHandler.IsResumePending);
        }

        [Test]
        public void LocalLaunch_UnchangedContextConnectsWithoutRequiringAttachedWindow()
        {
            var section = CreateSection();
            UseHttp("local");
            server.Reachable = true;
            int updates = 0;
            section.SetHealthStatusUpdateCallback((healthy, status) => updates++);
            AssertCompleted((Task)Invoke(section, "TryAutoStartSessionAsync"));
            Assert.AreEqual(1, bridge.StartCalls);
            Assert.AreEqual(1, bridge.VerifyCalls);
            Assert.AreEqual(1, updates);
            Assert.AreEqual(0, bridge.StopCalls);
            Assert.AreEqual(0, server.StopCalls);
        }

        [UnityTest]
        public IEnumerator LocalLaunch_OldControllerDoesNotReviveNewControllersExplicitDisconnect()
        {
            var oldSection = CreateSection();
            UseHttp("local");
            Task pending = (Task)Invoke(oldSection, "TryAutoStartSessionAsync");
            var newSection = CreateSection();
            Invoke(newSection, "OnConnectionToggleClicked");
            Invoke(newSection, "OnConnectionToggleClicked");
            Assert.AreEqual(1, bridge.StartCalls);
            Assert.AreEqual(1, bridge.StopCalls);
            server.Reachable = true;
            yield return Complete(pending);
            Assert.AreEqual(1, bridge.StartCalls, "The detached controller must not reconnect after the new controller disconnects.");
            Assert.AreEqual(1, bridge.StopCalls);
            Assert.IsFalse(bridge.IsRunning);
        }

        [UnityTest]
        public IEnumerator LocalLaunch_FallbackStillConnectsForUnchangedContext()
        {
            var section = CreateSection();
            UseHttp("local");
            server.Alive = false;
            yield return Complete((Task)Invoke(section, "TryAutoStartSessionAsync"));
            Assert.AreEqual(1, bridge.StartCalls);
            Assert.AreEqual(1, bridge.VerifyCalls);
        }

        [Test]
        public void LocalLaunch_StartCompletionForOldScopeDoesNotVerify()
        {
            var section = CreateSection();
            UseHttp("local");
            server.Reachable = true;
            bridge.StartPending = new TaskCompletionSource<bool>();
            Task pending = (Task)Invoke(section, "TryAutoStartSessionAsync");
            UseHttp("remote");
            bridge.StartPending.SetResult(true);
            AssertCompleted(pending);
            Assert.AreEqual(1, bridge.StartCalls);
            Assert.AreEqual(0, bridge.VerifyCalls);
            Assert.AreEqual(0, bridge.StopCalls);
        }

        [TestCase("stdio")]
        [TestCase("remote")]
        [TestCase("url")]
        [TestCase("generation")]
        public void PendingVerification_DoesNotPublishOldContextHealth(string change)
        {
            var section = CreateSection();
            UseHttp("local");
            bridge.Running = true;
            bridge.VerifyPending = new TaskCompletionSource<BridgeVerificationResult>();
            int updates = 0;
            section.SetHealthStatusUpdateCallback((healthy, status) => updates++);
            Task pending = section.VerifyBridgeConnectionAsync();
            ChangeContext(section, change);
            bridge.VerifyPending.SetResult(FakeBridge.Healthy());
            AssertCompleted(pending);
            Assert.AreEqual(0, updates);
            Assert.IsNull(Get<string>(section, "lastHealthStatus"));
        }

        [TestCase("url")]
        [TestCase("stdio")]
        [TestCase("local")]
        public void LoginResponse_ForOldEndpointOrScopeIsNotReturnedOrCached(string change)
        {
            var section = CreateSection();
            UseHttp("remote");
            var response = new TaskCompletionSource<string>();
            Set(section, "loginUrlFetcher", new Func<string, Task<string>>(_ => response.Task));
            Task<string> pending = (Task<string>)Invoke(section, "GetLoginUrlAsync");
            if (change == "url")
                HttpEndpointUtility.SaveRemoteBaseUrl("https://server-b.example");
            else if (change == "stdio")
                EditorConfigurationCache.Instance.SetUseHttpTransport(false);
            else
                UseHttp("local");
            response.SetResult("memory-login-a");
            AssertCompleted(pending);
            Assert.IsNull(pending.Result);
            Assert.IsNull(Get<string>(section, "cachedLoginUrl"));
        }

        [Test]
        public void LoginCache_IsReusedOnlyForTheSameEndpoint()
        {
            var section = CreateSection();
            UseHttp("remote");
            int fetches = 0;
            Set(
                section,
                "loginUrlFetcher",
                new Func<string, Task<string>>(url =>
                {
                    fetches++;
                    return Task.FromResult(url + "/memory-login");
                })
            );
            var firstFetch = (Task<string>)Invoke(section, "GetLoginUrlAsync");
            AssertCompleted(firstFetch);
            string first = firstFetch.Result;
            Assert.AreEqual(first, ((Task<string>)Invoke(section, "GetLoginUrlAsync")).Result);
            Assert.AreEqual(1, fetches);
            HttpEndpointUtility.SaveRemoteBaseUrl("https://server-b.example");
            var secondFetch = (Task<string>)Invoke(section, "GetLoginUrlAsync");
            AssertCompleted(secondFetch);
            string second = secondFetch.Result;
            Assert.AreNotEqual(first, second);
            Assert.AreEqual(2, fetches);
        }

        [TestCase("file:///tmp/login")]
        [TestCase("custom://login")]
        [TestCase("//example.com/login")]
        [TestCase("https://user@example.com/login")]
        [TestCase("https://example.com\\@evil.example/login")]
        [TestCase("https://example.com/\nlogin")]
        [TestCase("https:///example.com")]
        public void UnsafeLoginUrl_IsNotCached(string url)
        {
            var section = CreateSection();
            UseHttp("remote");
            int fetches = 0;
            int opens = 0;
            Set(
                section,
                "loginUrlFetcher",
                new Func<string, Task<string>>(_ =>
                {
                    fetches++;
                    return Task.FromResult(url);
                })
            );
            Set(section, "loginUrlOpener", new Action<string>(_ => opens++));
            Set(section, "loginDialog", new Action<string, string, string>((title, message, button) => { }));
            Invoke(section, "OnGetApiKeyClicked");
            Assert.IsNull(((Task<string>)Invoke(section, "GetLoginUrlAsync")).Result);
            Assert.IsNull(Get<string>(section, "cachedLoginUrl"));
            Assert.AreEqual(2, fetches);
            Assert.AreEqual(0, opens);
        }

        [Test]
        public void LoginUrl_OnDifferentHttpsHostIsOpenedAndCached()
        {
            var section = CreateSection();
            UseHttp("remote");
            const string url = "https://identity.example/authorize?state=abc";
            string opened = null;
            Set(section, "loginUrlFetcher", new Func<string, Task<string>>(_ => Task.FromResult(url)));
            Set(section, "loginUrlOpener", new Action<string>(value => opened = value));
            Invoke(section, "OnGetApiKeyClicked");
            Assert.AreEqual(url, opened);
            Assert.AreEqual(url, Get<string>(section, "cachedLoginUrl"));
        }

        [Test]
        public void LoginFailure_ForOldEndpointDoesNotFaultOrPopulateCache()
        {
            var section = CreateSection();
            UseHttp("remote");
            var response = new TaskCompletionSource<string>();
            Set(section, "loginUrlFetcher", new Func<string, Task<string>>(_ => response.Task));
            Task<string> pending = (Task<string>)Invoke(section, "GetLoginUrlAsync");
            HttpEndpointUtility.SaveRemoteBaseUrl("https://server-b.example");
            response.SetException(new InvalidOperationException("synthetic failure"));
            AssertCompleted(pending);
            Assert.IsNull(pending.Result);
            Assert.IsNull(Get<string>(section, "cachedLoginUrl"));
        }

        [Test]
        public void PersistedUrl_OnlyInvalidatesLaunchGenerationWhenChanged()
        {
            var section = CreateSection();
            UseHttp("local");
            Invoke(section, "SyncUrlFieldToScope");
            var field = Get<TextField>(section, "httpUrlField");
            field.SetValueWithoutNotify(HttpEndpointUtility.GetBaseUrl());
            Invoke(section, "PersistHttpUrlFromField");
            Assert.AreEqual(0, Get<int>(section, "autoStartGeneration"));
            field.SetValueWithoutNotify("http://127.0.0.1:9090");
            Invoke(section, "PersistHttpUrlFromField");
            Assert.AreEqual(1, Get<int>(section, "autoStartGeneration"));
        }

        [TestCase("local", "remote", "HTTPRemote", "https://server-a.example", "https://replacement.example")]
        [TestCase("remote", "local", "HTTPLocal", "http://127.0.0.1:8080", "http://127.0.0.1:9090")]
        public void EditorPreferencesScopeSave_RebindsOpenConnectionUrlBeforeFocusOut(
            string originalScope,
            string newScope,
            string expectedProtocol,
            string expectedUrl,
            string editedUrl
        )
        {
            const string localUrl = "http://127.0.0.1:8080";
            const string remoteUrl = "https://server-a.example";
            UseHttp(originalScope);
            var connection = ScriptableObject.CreateInstance<InputWindow>();
            var preferences = ScriptableObject.CreateInstance<EditorPrefsWindow>();
            try
            {
                connection.ShowUtility();
                var section = CreateSection(connection.rootVisualElement);
                var dropdown = Get<EnumField>(section, "transportDropdown");
                var urlField = Get<TextField>(section, "httpUrlField");
                var nextField = new TextField();
                connection.rootVisualElement.Add(dropdown);
                connection.rootVisualElement.Add(urlField);
                connection.rootVisualElement.Add(nextField);
                int urlFocusOuts = 0;
                urlField.RegisterCallback<FocusOutEvent>(_ => urlFocusOuts++);

                // Exercise the Preferences window's normal save and cache invalidation.
                preferences.CreateGUI();
                connection.Focus();
                urlField.Focus();
                urlField.value = originalScope == "local" ? "http://127.0.0.1:6060" : "https://discarded.example";
                var item = new EditorPrefItem
                {
                    Key = EditorPrefKeys.HttpTransportScope,
                    Value = originalScope,
                    Type = EditorPrefType.String,
                    IsKnown = true,
                };
                typeof(EditorPrefsWindow).GetMethod("SavePref", InstanceFlags).Invoke(preferences, new object[] { item, newScope, item.Type });

                Assert.AreEqual(expectedProtocol, dropdown.value.ToString());
                Assert.AreEqual(expectedUrl, urlField.value);
                int beforeFocusOut = urlFocusOuts;
                nextField.Focus();
                Assert.Greater(urlFocusOuts, beforeFocusOut, "Moving focus must run the URL field's focus-out callback.");
                Assert.AreEqual(localUrl, HttpEndpointUtility.GetLocalBaseUrl());
                Assert.AreEqual(remoteUrl, HttpEndpointUtility.GetRemoteBaseUrl());

                urlField.Focus();
                urlField.value = editedUrl;
                nextField.Focus();
                Assert.AreEqual(newScope == "local" ? editedUrl : localUrl, HttpEndpointUtility.GetLocalBaseUrl());
                Assert.AreEqual(newScope == "remote" ? editedUrl : remoteUrl, HttpEndpointUtility.GetRemoteBaseUrl());
            }
            finally
            {
                connection.Close();
                UnityEngine.Object.DestroyImmediate(preferences);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ApplyingHttpDestination_RetiresOldSessionBeforeDisplayingNewSettings(bool scopeChange)
        {
            var section = CreateSection();
            UseHttp("local");
            Invoke(section, "SyncUrlFieldToScope");
            var dropdown = Get<EnumField>(section, "transportDropdown");
            Type protocol = typeof(McpConnectionSection).GetNestedType("TransportProtocol", BindingFlags.NonPublic);
            dropdown.SetValueWithoutNotify((Enum)Enum.Parse(protocol, "HTTPLocal"));
            var client = new RetiringHttpClient();
            var manager = InstallClients(client, client);
            MCPServiceLocator.Register<IBridgeControlService>(new BridgeControlService());
            try
            {
                Assert.IsTrue(manager.StartAsync(TransportMode.Http).Result);
                section.UpdateConnectionStatus();
                StringAssert.StartsWith("Session Active", Get<Label>(section, "connectionStatusLabel").text);
                if (scopeChange)
                {
                    var window = ScriptableObject.CreateInstance<InputWindow>();
                    try
                    {
                        window.ShowUtility();
                        window.rootVisualElement.Add(dropdown);
                        dropdown.value = (Enum)Enum.Parse(protocol, "HTTPRemote");
                    }
                    finally
                    {
                        dropdown.RemoveFromHierarchy();
                        window.Close();
                    }
                }
                else
                {
                    Get<TextField>(section, "httpUrlField").SetValueWithoutNotify("http://127.0.0.1:9090");
                    Invoke(section, "PersistHttpUrlFromField");
                }
                Assert.IsFalse(manager.HasConnectionIntent(TransportMode.Http));
                Assert.AreEqual(1, client.StopCalls);
                Assert.IsTrue(client.IsConnected, "Physical teardown is still held by the test gate.");
                Assert.AreEqual("No Session", Get<Label>(section, "connectionStatusLabel").text);
                Assert.AreEqual(1, client.StartCalls, "New settings require an explicit reconnect.");
            }
            finally
            {
                client.StopGate.TrySetResult(true);
                manager.StopAsync().GetAwaiter().GetResult();
            }
        }

        [UnityTest]
        public IEnumerator LocalProbe_SameEndpointReplacementDrainsPreviousObservation()
        {
            var section = CreateSection();
            UseHttp("local");
            var protocol = typeof(McpConnectionSection).GetNestedType("TransportProtocol", BindingFlags.NonPublic);
            Get<EnumField>(section, "transportDropdown").SetValueWithoutNotify((Enum)Enum.Parse(protocol, "HTTPLocal"));
            Set(section, "startHttpServerButton", new Button());
            var service = new ServerManagementService();
            var probes = new List<TaskCompletionSource<(bool, string)>>();
            Func<Uri, CancellationToken, Task<(bool, string)>> probe = (_, _) =>
            {
                var completion = new TaskCompletionSource<(bool, string)>();
                probes.Add(completion);
                return completion.Task;
            };
            typeof(ServerManagementService).GetField("_probeEndpoint", InstanceFlags).SetValue(service, probe);
            MCPServiceLocator.Register<IServerManagementService>(service);
            bridge.Running = true;
            section.UpdateConnectionStatus();
            var original = Get<Task<LocalHttpServerState>>(section, "localProbe");
            Set(section, "consecutiveServerDownPolls", 2);
            var replacement = new FakeBridge { Running = true };
            MCPServiceLocator.Register<IBridgeControlService>(replacement);
            section.UpdateConnectionStatus();
            Assert.AreEqual(1, probes.Count);
            probes[0].SetResult((false, null));
            yield return Complete(original);
            section.UpdateConnectionStatus();
            Assert.Zero(replacement.StopCalls);
            Assert.Zero(Get<int>(section, "consecutiveServerDownPolls"));
            Assert.AreEqual(2, probes.Count);
            probes[1].SetResult((true, "fresh"));
            yield return Complete(Get<Task<LocalHttpServerState>>(section, "localProbe"));
        }

        [UnityTest]
        public IEnumerator LocalProbe_DelayedEndpointChangeSharesWorkAndCountsOnlyFreshFailures()
        {
            var section = CreateSection();
            // Script import from a preceding test can keep the host busy until
            // the whole run finishes. Exercise both states on this section only.
            bool busy = true;
            Set(section, "editorBusyOverride", new Func<bool>(() => busy));
            UseHttp("local");
            var protocol = typeof(McpConnectionSection).GetNestedType("TransportProtocol", BindingFlags.NonPublic);
            Get<EnumField>(section, "transportDropdown").SetValueWithoutNotify((Enum)Enum.Parse(protocol, "HTTPLocal"));
            Set(section, "startHttpServerButton", new Button());
            var probes = new List<TaskCompletionSource<(bool, string)>>();
            var cancellations = new List<CancellationToken>();
            var service = new ServerManagementService();
            Func<Uri, CancellationToken, Task<(bool, string)>> probe = (_, cancellation) =>
            {
                var completion = new TaskCompletionSource<(bool, string)>();
                probes.Add(completion);
                cancellations.Add(cancellation);
                return completion.Task;
            };
            typeof(ServerManagementService).GetField("_probeEndpoint", InstanceFlags).SetValue(service, probe);
            MCPServiceLocator.Register<IServerManagementService>(service);
            bridge.Running = true;
            section.UpdateConnectionStatus();
            Task launch = (Task)Invoke(section, "TryAutoStartSessionAsync");
            section.UpdateConnectionStatus();
            yield return null;
            section.UpdateConnectionStatus();
            Assert.AreEqual(1, probes.Count, "Editor ticks and launch polling must share the pending observation.");
            Assert.IsFalse(launch.IsCompleted);

            HttpEndpointUtility.SaveLocalBaseUrl("http://127.0.0.1:9090");
            section.UpdateConnectionStatus();
            Assert.AreEqual(2, probes.Count);
            Assert.IsTrue(cancellations[0].IsCancellationRequested);
            probes[0].SetResult((true, "old-server"));
            yield return Complete(launch);
            Assert.AreEqual(0, bridge.StartCalls, "The late old endpoint must not connect or enable Stop Server.");
            Assert.AreEqual(LocalHttpServerState.Unavailable, Get<LocalHttpServerState>(section, "lastLocalServerState"));
            for (int failure = 0; failure <= 3; failure++)
            {
                busy = failure == 0;
                Assert.AreEqual(failure + 2, probes.Count);
                var sample = Get<Task<LocalHttpServerState>>(section, "localProbe");
                Assert.IsNotNull(sample);
                // Advancing the endpoint's task can queue the outer probe continuation.
                // Keep the poll cadence under fixture control while waiting for that sample.
                Set(section, "lastLocalServerRunningPollTime", double.PositiveInfinity);
                probes[failure + 1].SetResult((false, null));
                yield return Complete(sample);
                Assert.AreEqual(LocalHttpServerState.Unavailable, sample.Result);

                section.UpdateConnectionStatus();
                if (failure < 3)
                {
                    section.UpdateConnectionStatus();
                    Assert.AreEqual(failure, Get<int>(section, "consecutiveServerDownPolls"));
                    Assert.AreEqual(0, bridge.StopCalls);
                    Set(section, "lastLocalServerRunningPollTime", double.NegativeInfinity);
                    section.UpdateConnectionStatus();
                }
            }
            Assert.AreEqual(1, bridge.StopCalls);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void StdioOnlyConfiguration_PreservesHttpUntilExplicitBridgeSwitch(bool bulk)
        {
            var section = CreateSection();
            UseHttp("local");
            var protocol = typeof(McpConnectionSection).GetNestedType("TransportProtocol", BindingFlags.NonPublic);
            var dropdown = Get<EnumField>(section, "transportDropdown");
            dropdown.SetValueWithoutNotify((Enum)Enum.Parse(protocol, "HTTPLocal"));
            var http = new RetiringHttpClient();
            var stdio = new RetiringHttpClient();
            http.StopGate.SetResult(true);
            stdio.StopGate.SetResult(true);
            var manager = InstallClients(http, stdio);
            MCPServiceLocator.Register<IBridgeControlService>(new BridgeControlService());
            Assert.IsTrue(manager.StartAsync(TransportMode.Http).Result);
            var client = new MemoryClaudeDesktop();
            var service = new ClientConfigurationService(
                new[] { client },
                () => EditorConfigurationCache.Instance.UseHttpTransport,
                value => EditorConfigurationCache.Instance.SetUseHttpTransport(value),
                () => { },
                _ => { }
            );
            if (bulk)
            {
                var summary = service.ConfigureAllDetectedClients();
                Assert.AreEqual(1, summary.SuccessCount);
                StringAssert.Contains("Switch to stdio and connect", summary.Messages[0]);
            }
            else
                service.ConfigureClient(client);
            Assert.IsTrue(manager.IsRunning(TransportMode.Http));
            Assert.AreEqual(0, http.StopCalls);
            Assert.AreEqual(0, stdio.StartCalls);

            var banner = new VisualElement();
            var switchButton = new Button();
            Set(section, "transportMismatchWarning", banner);
            Set(section, "transportMismatchText", new Label());
            Set(section, "switchStdioBridgeButton", switchButton);
            section.UpdateSelectedClientTransportWarning(client, client.ConfiguredTransport);
            Assert.IsTrue(banner.ClassListContains("visible"));
            Assert.IsFalse(switchButton.ClassListContains("hidden"));
            Assert.IsTrue(EditorConfigurationCache.Instance.UseHttpTransport);
            var window = ScriptableObject.CreateInstance<InputWindow>();
            try
            {
                window.ShowUtility();
                window.rootVisualElement.Add(dropdown);
                Invoke(section, "SwitchToStdioAndConnect");
                Assert.IsFalse(manager.HasConnectionIntent(TransportMode.Http));
                Assert.IsFalse(EditorConfigurationCache.Instance.UseHttpTransport);
                Assert.IsTrue(manager.IsRunning(TransportMode.Stdio));
                Assert.AreEqual(1, stdio.StartCalls);
            }
            finally
            {
                dropdown.RemoveFromHierarchy();
                window.Close();
            }
        }

        private static TransportManager InstallClients(RetiringHttpClient http, RetiringHttpClient stdio)
        {
            var manager = new TransportManager();
            manager.Configure(() => http, () => stdio);
            MCPServiceLocator.Register(WithFixtureStdio(manager));
            return manager;
        }

        private sealed class MemoryClaudeDesktop : ClaudeDesktopConfigurator
        {
            public override bool IsInstalled => true;

            public override McpStatus CheckStatus(bool attemptAutoRewrite = true) => Status;

            public override void Configure()
            {
                // Drive the same descriptor-aware JSON builder as the on-disk writer without touching client settings.
                string json = ConfigJsonBuilder.BuildManualConfigJson("uvx", Client);
                StringAssert.Contains("\"command\"", json);
                client.configuredTransport = ConfiguredTransport.Stdio;
                client.SetStatus(McpStatus.Configured);
            }
        }

        [TestCase("local", "HTTPLocal")]
        [TestCase("remote", "HTTPRemote")]
        public void DroppedHttpSession_ExposesStopUntilExplicitReconnect(string scope, string protocolName)
        {
            var section = CreateSection();
            UseHttp(scope);
            var protocol = typeof(McpConnectionSection).GetNestedType("TransportProtocol", BindingFlags.NonPublic);
            Get<EnumField>(section, "transportDropdown").SetValueWithoutNotify((Enum)Enum.Parse(protocol, protocolName));
            var client = new RetiringHttpClient();
            client.StopGate.SetResult(true);
            var manager = InstallClients(client, client);
            MCPServiceLocator.Register<IBridgeControlService>(new BridgeControlService());
            Assert.IsTrue(manager.StartAsync(TransportMode.Http).Result);
            client.DropConnection();
            server.Reachable = false;
            section.UpdateConnectionStatus();
            var button = Get<Button>(section, "connectionToggleButton");
            Assert.AreEqual("Reconnecting…", Get<Label>(section, "connectionStatusLabel").text);
            Assert.AreEqual("Stop Reconnecting", button.text);
            Assert.AreEqual(DisplayStyle.Flex, button.style.display.value);
            Assert.IsTrue(button.enabledSelf);

            Invoke(section, "OnConnectionToggleClicked");
            Assert.AreEqual(1, client.StopCalls);
            Assert.IsFalse(manager.HasConnectionIntent(TransportMode.Http));
            server.Reachable = true;
            section.UpdateConnectionStatus();
            Assert.AreEqual("No Session", Get<Label>(section, "connectionStatusLabel").text);
            Assert.AreEqual(1, client.StartCalls);
            Assert.IsTrue(manager.StartAsync(TransportMode.Http).Result);
            section.UpdateConnectionStatus();
            StringAssert.StartsWith("Session Active", Get<Label>(section, "connectionStatusLabel").text);
            Assert.AreEqual(2, client.StartCalls);
        }

        [Test]
        public void LocalHealthMissesDoNotCancelAnOwnedWebSocket()
        {
            var section = CreateSection();
            UseHttp("local");
            var protocol = typeof(McpConnectionSection).GetNestedType("TransportProtocol", BindingFlags.NonPublic);
            Get<EnumField>(section, "transportDropdown").SetValueWithoutNotify((Enum)Enum.Parse(protocol, "HTTPLocal"));
            Set(section, "startHttpServerButton", new Button());
            Set(section, "editorBusyOverride", (Func<bool>)(() => false));
            var client = new RetiringHttpClient();
            client.StopGate.SetResult(true);
            var manager = InstallClients(client, client);
            MCPServiceLocator.Register<IBridgeControlService>(new BridgeControlService());
            Assert.IsTrue(manager.StartAsync(TransportMode.Http).Result);
            server.Reachable = false;
            for (int poll = 0; poll < 3; poll++)
            {
                Set(section, "lastLocalServerRunningPollTime", double.NegativeInfinity);
                section.UpdateConnectionStatus();
            }
            Assert.AreEqual(3, Get<int>(section, "consecutiveServerDownPolls"));
            Assert.AreEqual(0, client.StopCalls);
            Assert.IsTrue(manager.HasConnectionIntent(TransportMode.Http));
            client.DropConnection();
            section.UpdateConnectionStatus();
            Assert.AreEqual("Stop Reconnecting", Get<Button>(section, "connectionToggleButton").text);
        }

        private sealed class RetiringHttpClient : IMcpTransportClient
        {
            public readonly TaskCompletionSource<bool> StopGate = new();
            public TaskCompletionSource<bool> FirstStart;
            public int StartCalls;
            public int StopCalls;
            public bool IsConnected => State.IsConnected;
            public string TransportName => "controlled-http";
            public TransportState State { get; private set; } = TransportState.Disconnected("controlled-http");

            public void DropConnection() => State = TransportState.Disconnected(TransportName);

            public async Task<bool> StartAsync()
            {
                StartCalls++;
                if (StartCalls == 1 && FirstStart != null && !await FirstStart.Task)
                    return false;
                State = TransportState.Connected(TransportName, sessionId: "old-endpoint");
                return true;
            }

            public async Task StopAsync()
            {
                StopCalls++;
                await StopGate.Task;
                State = TransportState.Disconnected(TransportName);
            }

            public Task<bool> VerifyAsync() => Task.FromResult(IsConnected);

            public Task ReregisterToolsAsync() => Task.CompletedTask;
        }

        private static void UseHttp(string scope)
        {
            EditorConfigurationCache.Instance.SetUseHttpTransport(true);
            EditorConfigurationCache.Instance.SetHttpTransportScope(scope);
        }

        private static void ChangeContext(McpConnectionSection section, string change)
        {
            if (change == "stdio")
                EditorConfigurationCache.Instance.SetUseHttpTransport(false);
            else if (change == "remote")
                UseHttp("remote");
            else if (change == "url")
                HttpEndpointUtility.SaveLocalBaseUrl("http://127.0.0.1:9090");
            else
                Set(section, "autoStartGeneration", Get<int>(section, "autoStartGeneration") + 1);
        }

        private static IEnumerator Complete(Task pending)
        {
            double deadline = EditorApplication.timeSinceStartup + 3;
            while (!pending.IsCompleted && EditorApplication.timeSinceStartup < deadline)
                yield return null;
            AssertCompleted(pending);
        }

        private static void AssertCompleted(Task pending)
        {
            Assert.IsTrue(pending.IsCompleted, "Controlled operation did not finish.");
            pending.GetAwaiter().GetResult();
        }

        private sealed class InputWindow : EditorWindow { }

        private static void ChangePort(TextField field, string value)
        {
            var window = ScriptableObject.CreateInstance<InputWindow>();
            try
            {
                window.ShowUtility();
                window.rootVisualElement.Add(field);
                field.value = value;
            }
            finally
            {
                field.RemoveFromHierarchy();
                window.Close();
            }
        }

        private static McpConnectionSection CreateSection(VisualElement root = null)
        {
            // Bypass initialization and provide controls/services without creating a real window.
            var section = (McpConnectionSection)FormatterServices.GetUninitializedObject(typeof(McpConnectionSection));
            Set(section, "<Root>k__BackingField", root);
            var protocol = typeof(McpConnectionSection).GetNestedType("TransportProtocol", BindingFlags.NonPublic);
            var dropdown = new EnumField();
            dropdown.Init((Enum)Enum.Parse(protocol, "Stdio"));
            Set(section, "transportDropdown", dropdown);
            foreach (string name in new[] { "httpUrlRow", "httpServerControlRow", "unitySocketPortRow", "statusIndicator" })
                Set(section, name, new VisualElement());
            Set(section, "connectionStatusLabel", new Label());
            foreach (string name in new[] { "unityPortField", "httpUrlField", "apiKeyField" })
                Set(section, name, new TextField());
            Set(section, "connectionToggleButton", new Button());
            Set(section, "getApiKeyButton", new Button());
            Set(section, "bindLegacyApiKeyButton", new Button());
            if (root != null)
            {
                dropdown.SetValueWithoutNotify((Enum)Enum.Parse(protocol, HttpEndpointUtility.IsRemoteScope() ? "HTTPRemote" : "HTTPLocal"));
                Invoke(section, "SyncUrlFieldToScope");
            }
            Invoke(section, "RegisterCallbacks");
            return section;
        }

        [Test]
        public void LegacyKeyBindingNamesTheOriginAndUrlChangeDoesNotCopyTheOldField()
        {
            string a = "https://ui-" + Guid.NewGuid().ToString("N") + ".example.test";
            string b = "https://ui-" + Guid.NewGuid().ToString("N") + ".example.test";
            string prefA = EditorPrefKeys.RemoteApiKeyPrefix + HttpEndpointUtility.GetRemoteOrigin(a);
            string prefB = EditorPrefKeys.RemoteApiKeyPrefix + HttpEndpointUtility.GetRemoteOrigin(b);
            try
            {
                var section = CreateSection();
                UseHttp("remote");
                HttpEndpointUtility.SaveRemoteBaseUrl(a);
                Invoke(section, "RefreshApiKeyUi");
                var field = Get<TextField>(section, "apiKeyField");
                var bind = Get<Button>(section, "bindLegacyApiKeyButton");
                Assert.IsEmpty(field.value, "An unbound legacy key must not appear as approved for the current server.");
                StringAssert.Contains(HttpEndpointUtility.GetRemoteOrigin(a), bind.text);
                Assert.IsTrue(bind.enabledSelf);
                Invoke(section, "BindLegacyApiKey");
                Assert.AreEqual("memory-key", field.value);
                Assert.AreEqual("memory-key", HttpEndpointUtility.GetRemoteApiKey(a));
                Assert.IsFalse(HttpEndpointUtility.HasLegacyApiKey);

                // A programmatic URL change can arrive before focus-out of the old API key field.
                HttpEndpointUtility.SaveRemoteBaseUrl(b);
                Invoke(section, "PersistApiKeyFromField");
                Assert.IsEmpty(HttpEndpointUtility.GetRemoteApiKey(b));
                Assert.IsEmpty(field.value);
                HttpEndpointUtility.SaveRemoteBaseUrl(a);
                Invoke(section, "RefreshApiKeyUi");
                Assert.AreEqual("memory-key", field.value);
            }
            finally
            {
                credentialScope.Preferences.Remove(prefA);
                credentialScope.Preferences.Remove(prefB);
            }
        }

        [Test]
        public void PolicyChangeRefreshesTheSavedKeyWithoutReopeningTheWindow()
        {
            const string pref = EditorPrefKeys.AllowInsecureRemoteHttp;
            bool previous = EditorPrefs.GetBool(pref);
            bool exists = EditorPrefs.HasKey(pref);
            try
            {
                UseHttp("remote");
                const string url = "http://synthetic.example.test";
                EditorPrefs.SetBool(pref, true);
                HttpEndpointUtility.SaveRemoteBaseUrl(url);
                HttpEndpointUtility.SaveRemoteApiKey(url, "synthetic-policy");
                EditorPrefs.SetBool(pref, false);
                var section = CreateSection(new VisualElement());
                Invoke(section, "RefreshApiKeyUi");
                var field = Get<TextField>(section, "apiKeyField");
                var toggle = Get<Button>(section, "connectionToggleButton");
                var fix = new Button();
                Set(section, "connectionFixButton", fix);
                foreach (bool allowed in new[] { false, true, false, true })
                {
                    EditorPrefs.SetBool(pref, allowed);
                    section.UpdateConnectionStatus();
                    Assert.AreEqual(allowed, field.enabledSelf);
                    Assert.AreEqual(allowed, toggle.enabledSelf);
                    Assert.AreEqual(allowed, fix.ClassListContains("hidden"));
                    if (!allowed)
                    {
                        Assert.AreEqual("Review URL", fix.text);
                        Assert.AreSame(Get<TextField>(section, "httpUrlField"), Get<VisualElement>(section, "blockedField"));
                    }
                    Assert.AreEqual(allowed ? "synthetic-policy" : string.Empty, field.value);
                    int reads = credentialScope.Secure.Reads;
                    section.UpdateConnectionStatus();
                    Assert.AreEqual(reads, credentialScope.Secure.Reads);
                }
            }
            finally
            {
                if (exists)
                    EditorPrefs.SetBool(pref, previous);
                else
                    EditorPrefs.DeleteKey(pref);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RemoteStatusPollingDoesNotReopenTheStore(bool fail)
        {
            UseHttp("remote");
            credentialScope.Secure.FailReads = fail;
            var section = CreateSection(new VisualElement());
            var fix = new Button();
            Set(section, "connectionFixButton", fix);
            Invoke(section, "RefreshApiKeyUi");
            section.UpdateConnectionStatus();
            Assert.AreEqual(fail, fix.ClassListContains("hidden"), "A disabled credential field cannot be a recovery target.");
            if (!fail)
                Assert.AreEqual("Enter API key", fix.text);
            int reads = credentialScope.Secure.Reads;
            Assert.Greater(reads, 0);
            section.UpdateConnectionStatus();
            Assert.AreEqual(reads, credentialScope.Secure.Reads);
            Assert.IsFalse(Get<Button>(section, "connectionToggleButton").enabledSelf);
            credentialScope.Secure.FailReads = false;
            HttpEndpointUtility.SaveRemoteApiKey(HttpEndpointUtility.GetRemoteBaseUrl(), "synthetic-current");
            section.UpdateConnectionStatus();
            Assert.IsTrue(Get<Button>(section, "connectionToggleButton").enabledSelf);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SecureStorageFailureShowsRecoveryAndPreservesCredentialState(bool clear)
        {
            const string url = "https://ui-storage.example.test";
            var section = CreateSection();
            UseHttp("remote");
            HttpEndpointUtility.SaveRemoteBaseUrl(url);
            HttpEndpointUtility.SaveRemoteApiKey(url, "synthetic-existing");
            Invoke(section, "RefreshApiKeyUi");
            var field = Get<TextField>(section, "apiKeyField");
            var status = Get<Label>(section, "connectionStatusLabel");
            status.text = "Existing connection state";
            string message = null;
            Set(section, "loginDialog", (Action<string, string, string>)((title, text, button) => message = text));
            int updates = 0;
            section.OnManualConfigUpdateRequested += () => updates++;
            if (clear)
                credentialScope.Secure.FailDeletes = true;
            else
            {
                field.SetValueWithoutNotify("synthetic-replacement");
                credentialScope.Secure.FailWrites = true;
            }

            Assert.DoesNotThrow(() => Invoke(section, clear ? "OnClearApiKeyClicked" : "PersistApiKeyFromField"));

            StringAssert.Contains("secure store", message);
            StringAssert.Contains("retry", message);
            StringAssert.DoesNotContain("synthetic", message);
            Assert.AreEqual("synthetic-existing", HttpEndpointUtility.GetRemoteApiKey(url));
            Assert.IsTrue(HttpEndpointUtility.HasLegacyApiKey);
            Assert.AreEqual(clear ? "synthetic-existing" : "synthetic-replacement", field.value);
            Assert.AreEqual("Existing connection state", status.text);
            Assert.AreEqual(0, updates);
        }

        [Test]
        public void ExplicitClearRemovesOriginAndUnboundLegacyCredentialsThroughInjectedStorage()
        {
            const string url = "https://clear.example.test";
            HttpEndpointUtility.SaveRemoteApiKey(url, "synthetic-existing");
            credentialScope.Preferences[EditorPrefKeys.RemoteApiKeyPrefix + HttpEndpointUtility.GetRemoteOrigin(url)] = "synthetic-legacy";
            HttpEndpointUtility.ClearRemoteApiKey(url);
            Assert.IsEmpty(HttpEndpointUtility.GetRemoteApiKey(url));
            Assert.IsFalse(HttpEndpointUtility.HasLegacyApiKey);
            Assert.IsEmpty(credentialScope.Preferences);
        }

        private static T Get<T>(McpConnectionSection section, string name)
        {
            var field = typeof(McpConnectionSection).GetField(name, InstanceFlags | StaticFlags);
            return (T)field.GetValue(field.IsStatic ? null : section);
        }

        private static void Set(McpConnectionSection section, string name, object value)
        {
            var field = typeof(McpConnectionSection).GetField(name, InstanceFlags | StaticFlags);
            field.SetValue(field.IsStatic ? null : section, value);
        }

        private static object Invoke(McpConnectionSection section, string name) =>
            typeof(McpConnectionSection).GetMethod(name, InstanceFlags).Invoke(section, null);

        private sealed class FakeBridge : IBridgeControlService
        {
            public bool Running;
            public int StartCalls,
                StopCalls,
                VerifyCalls;
            public TaskCompletionSource<bool> StartPending;
            public TaskCompletionSource<BridgeVerificationResult> VerifyPending;
            public bool IsRunning => Running;
            public int CurrentPort => 1234;
            public bool IsAutoConnectMode => false;
            public TransportMode? ActiveMode => TransportMode.Http;

            public Task<bool> StartAsync()
            {
                StartCalls++;
                Running = true;
                return StartPending?.Task ?? Task.FromResult(true);
            }

            public Task StopAsync()
            {
                StopCalls++;
                Running = false;
                return Task.CompletedTask;
            }

            public BridgeVerificationResult Verify(int port) => Healthy();

            public Task<BridgeVerificationResult> VerifyAsync()
            {
                VerifyCalls++;
                return VerifyPending?.Task ?? Task.FromResult(Healthy());
            }

            public static BridgeVerificationResult Healthy() =>
                new()
                {
                    Success = true,
                    PingSucceeded = true,
                    HandshakeValid = true,
                    Message = "memory-only",
                };
        }

        [Test]
        public void LocalSummaryHighlightsStartThenConnectAndPublishesOnlySessionChanges()
        {
            UseHttp("local");
            var root = AssetDatabase
                .LoadAssetAtPath<VisualTreeAsset>("Packages/com.ykh09242.unity-mcp/Editor/Windows/Components/Connection/McpConnectionSection.uxml")
                .CloneTree();
            var section = (McpConnectionSection)FormatterServices.GetUninitializedObject(typeof(McpConnectionSection));
            Set(section, "<Root>k__BackingField", root);
            Invoke(section, "CacheUIElements");
            var protocol = typeof(McpConnectionSection).GetNestedType("TransportProtocol", BindingFlags.NonPublic);
            root.Q<EnumField>("transport-dropdown").Init((Enum)Enum.Parse(protocol, "HTTPLocal"));
            var start = root.Q<Button>("start-http-server-button");
            var connect = root.Q<Button>("connection-toggle");
            var serverState = root.Q<Label>("local-server-state");
            var changes = new List<bool>();
            section.OnSessionStatusChanged += (status, active) =>
            {
                Assert.AreEqual(section.SessionStatus, status);
                Assert.AreEqual(section.SessionActive, active);
                changes.Add(active);
            };

            section.UpdateConnectionStatus();
            Assert.AreEqual("Not running", serverState.text);
            Assert.IsTrue(start.ClassListContains("primary-button"));
            Assert.AreEqual(DisplayStyle.None, connect.style.display.value);
            Assert.IsFalse(connect.ClassListContains("primary-button"));
            Assert.IsTrue(root.Q("local-server-status").ClassListContains("hidden"));

            server.State = LocalHttpServerState.OwnedServer;
            Set(section, "lastLocalServerRunningPollTime", double.NegativeInfinity);
            section.UpdateConnectionStatus();
            Assert.AreEqual("Running", serverState.text);
            Assert.IsFalse(start.ClassListContains("primary-button"));
            Assert.AreEqual("Stop Server", start.text);
            Assert.IsTrue(connect.ClassListContains("primary-button"));
            Assert.AreEqual(DisplayStyle.Flex, connect.style.display.value);

            bridge.Running = true;
            section.UpdateConnectionStatus();
            section.UpdateConnectionStatus();
            Assert.AreEqual("Disconnect", connect.text);
            Assert.IsFalse(connect.ClassListContains("primary-button"));
            Assert.AreEqual("Session active", section.SessionStatus);
            CollectionAssert.AreEqual(new[] { false, true }, changes);
            Assert.Zero(bridge.StartCalls);
            Assert.Zero(bridge.StopCalls);
            Assert.IsNull(server.StartedEndpoint);
        }

        [TestCase(LocalHttpServerState.PortOccupied, false, false)]
        [TestCase(LocalHttpServerState.ExternalServer, false, true)]
        [TestCase(LocalHttpServerState.ExternalServer, true, true)]
        [TestCase(LocalHttpServerState.OwnedServer, true, true)]
        public void LocalServerControls_PreserveSessionUntilOwnershipIsVerified(LocalHttpServerState state, bool connected, bool sessionControl)
        {
            var section = CreateSection();
            UseHttp("local");
            var protocol = typeof(McpConnectionSection).GetNestedType("TransportProtocol", BindingFlags.NonPublic);
            Get<EnumField>(section, "transportDropdown").SetValueWithoutNotify((Enum)Enum.Parse(protocol, "HTTPLocal"));
            var button = new Button();
            Set(section, "startHttpServerButton", button);
            Set(section, "localServerStatus", new Label());
            server.State = state;
            bridge.Running = connected;
            section.UpdateConnectionStatus();
            bool owned = state == LocalHttpServerState.OwnedServer;
            Assert.AreEqual(owned ? DisplayStyle.Flex : DisplayStyle.None, button.style.display.value);
            Assert.AreEqual(sessionControl ? DisplayStyle.Flex : DisplayStyle.None, Get<Button>(section, "connectionToggleButton").style.display.value);
            if (owned)
                Assert.AreEqual("Stop Server", button.text);
            else
                StringAssert.Contains(
                    state == LocalHttpServerState.PortOccupied ? "Port in use" : "managed elsewhere",
                    Get<Label>(section, "localServerStatus").text
                );
            // Even if the last display said "Stop Server", the process may have changed before the click.
            Invoke(section, "OnHttpServerToggleClicked");
            Assert.AreEqual(0, bridge.StopCalls);
            Assert.AreEqual(0, server.StopCalls);
            Assert.AreEqual(connected, bridge.IsRunning);
        }

        [Test]
        public void PreBindLaunch_PanelShowsLogAndCancellationUntilExit()
        {
            var section = CreateSection();
            UseHttp("local");
            var protocol = typeof(McpConnectionSection).GetNestedType("TransportProtocol", BindingFlags.NonPublic);
            Get<EnumField>(section, "transportDropdown").SetValueWithoutNotify((Enum)Enum.Parse(protocol, "HTTPLocal"));
            var button = new Button();
            var status = new Label();
            Set(section, "startHttpServerButton", button);
            Set(section, "localServerStatus", status);
            server.Pending = PendingLaunchState.Cancellable;
            section.UpdateConnectionStatus();
            Assert.AreEqual("Cancel Launch", button.text);
            Assert.IsTrue(button.enabledSelf);
            StringAssert.Contains("fixture-launch.log", status.text);
            Invoke(section, "OnHttpServerToggleClicked");
            Assert.AreEqual(1, server.CancelCalls);
            Assert.AreEqual("Retry Cancellation", button.text);
            Assert.AreEqual(0, bridge.StopCalls);
            Assert.AreEqual(0, server.StopCalls);
            server.Pending = PendingLaunchState.None;
            Set(section, "lastLocalServerRunningPollTime", double.NegativeInfinity);
            section.UpdateConnectionStatus();
            Assert.AreEqual("Start Server", button.text);
            Assert.IsTrue(button.enabledSelf);
        }

        [Test]
        public void PreBindLaunch_ExitWithoutListenerKeepsItsFailureAndLogBesideRetry()
        {
            UseHttp("local");
            var section = CreateSection();
            var dropdown = Get<EnumField>(section, "transportDropdown");
            dropdown.SetValueWithoutNotify((Enum)Enum.Parse(dropdown.value.GetType(), "HTTPLocal"));
            var start = new Button();
            var logButton = new Button();
            var status = new Label();
            string shownLog = null;
            string revealedPath = null;
            Set(section, "startHttpServerButton", start);
            Set(section, "showLaunchLog", logButton);
            Set(section, "localServerStatus", status);
            Set(section, "showLaunchLogDialog", (Action<string>)(text => shownLog = text));
            Set(section, "revealLaunchLog", (Action<string>)(path => revealedPath = path));
            server.LogPath = System.IO.Path.GetTempFileName();
            server.LaunchEndpoint = HttpEndpointUtility.GetLocalBaseUrl();
            try
            {
                server.Pending = PendingLaunchState.Waiting;
                section.UpdateConnectionStatus();
                Assert.AreEqual("Starting…", start.text);
                Assert.IsFalse(logButton.ClassListContains("hidden"));
                Invoke(section, "OnShowLaunchLogClicked");
                Assert.AreEqual(server.LogPath, revealedPath);
                Assert.IsNull(shownLog);

                server.Alive = false;
                server.Pending = PendingLaunchState.None;
                Set(section, "lastLocalServerRunningPollTime", double.NegativeInfinity);
                section.UpdateConnectionStatus();
                Assert.AreEqual("Start Server", start.text);
                Assert.IsTrue(start.enabledSelf);
                StringAssert.Contains("exited before", status.text);
                Assert.IsFalse(logButton.ClassListContains("hidden"));
                revealedPath = null;
                Invoke(section, "OnShowLaunchLogClicked");
                Assert.AreEqual(server.LogPath, revealedPath);
                Assert.IsNull(shownLog);

                System.IO.File.Delete(server.LogPath);
                section.UpdateConnectionStatus();
                Assert.IsFalse(logButton.ClassListContains("hidden"));
                revealedPath = null;
                Invoke(section, "OnShowLaunchLogClicked");
                Assert.AreEqual(FakeServer.RedactedLog, shownLog);
                Assert.IsNull(revealedPath);
                section.UpdateConnectionStatus();
                Assert.AreEqual(1, server.LaunchFailures);

                server.State = LocalHttpServerState.ExternalServer;
                System.IO.File.WriteAllText(server.LogPath, "full launch output");
                Set(section, "lastLocalServerRunningPollTime", double.NegativeInfinity);
                section.UpdateConnectionStatus();
                StringAssert.Contains("managed elsewhere", status.text);
                Assert.IsTrue(logButton.ClassListContains("hidden"));
                Assert.AreEqual(DisplayStyle.None, start.style.display.value);
                Assert.AreEqual(0, server.StopCalls);
                shownLog = null;
                Invoke(section, "OnShowLaunchLogClicked");
                Assert.IsNull(revealedPath);
                Assert.IsNull(shownLog);

                server.State = LocalHttpServerState.Unavailable;
                HttpEndpointUtility.SaveLocalBaseUrl("http://127.0.0.2:8080");
                section.UpdateConnectionStatus();
                Assert.IsTrue(logButton.ClassListContains("hidden"));
                Assert.IsEmpty(status.text);
                Invoke(section, "OnShowLaunchLogClicked");
                Assert.IsNull(revealedPath);
                Assert.IsNull(shownLog);
            }
            finally
            {
                System.IO.File.Delete(server.LogPath);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ChangingPortsRetainsOriginalLaunchControlsUntilRetired(bool ready)
        {
            UseHttp("local");
            var section = CreateSection();
            var dropdown = Get<EnumField>(section, "transportDropdown");
            dropdown.SetValueWithoutNotify((Enum)Enum.Parse(dropdown.value.GetType(), "HTTPLocal"));
            var start = new Button();
            var status = new Label();
            Set(section, "startHttpServerButton", start);
            Set(section, "localServerStatus", status);
            string oldEndpoint = "http://127.0.0.1:19011";
            server.Other = new OtherLocalLaunch(oldEndpoint, "owner", ready ? PendingLaunchState.Waiting : PendingLaunchState.Cancellable, ready);
            string selected = "http://127.0.0.1:19012";
            HttpEndpointUtility.SaveLocalBaseUrl(selected);
            section.UpdateConnectionStatus();
            Assert.That(status.text, Does.Contain(oldEndpoint));
            Assert.AreEqual(ready ? "Stop Server" : "Cancel Launch", start.text);
            Invoke(section, "OnHttpServerToggleClicked");
            Assert.AreEqual(oldEndpoint, server.RetiredEndpoint);
            Assert.AreEqual(selected, HttpEndpointUtility.GetLocalBaseUrl());
            Assert.AreEqual(0, bridge.StopCalls);
            Assert.AreEqual("Start Server", start.text);
            Assert.IsTrue(start.enabledSelf);
            Invoke(section, "OnHttpServerToggleClicked");
            Assert.AreEqual(selected, server.StartedEndpoint);
        }

        private sealed class FakeServer
            : IServerManagementService,
                ILocalHttpServerStatus,
                IPendingLocalHttpLaunch,
                ILocalHttpLaunchDiagnostics,
                IOtherLocalHttpLaunch
        {
            public OtherLocalLaunch Other;
            public string RetiredEndpoint,
                StartedEndpoint;

            public Task<OtherLocalLaunch> InspectOtherLaunchAsync(string selectedUrl) => Task.FromResult(Other);

            public Task<bool> RetireOtherLaunchAsync(OtherLocalLaunch launch)
            {
                RetiredEndpoint = launch.Endpoint;
                Other = default;
                return Task.FromResult(true);
            }

            public bool Reachable;
            public bool Alive = true;
            public Task<LocalHttpServerState> Inspection;
            public Task<LocalHttpServerState> AfterLaunchInspection;
            public bool LaunchSucceeds;
            public int LaunchCalls;
            public int StopCalls;
            public LocalHttpServerState? State;
            public PendingLaunchState Pending;
            public int CancelCalls;
            private string failedEndpoint;
            public string LogPath;
            public string LaunchEndpoint;
            public int LaunchFailures;
            public const string RedactedLog = "The process stopped with an error. ***REDACTED***";

            public PendingLaunchState GetPendingLaunchState(string localUrl) => Pending;

            public Task<bool> CancelPendingLaunchAsync(string localUrl)
            {
                CancelCalls++;
                Pending = PendingLaunchState.Cancelling;
                return Task.FromResult(true);
            }

            public Task<LocalHttpServerState> InspectLocalHttpServerAsync(string url) =>
                (StartedEndpoint == null ? Inspection : AfterLaunchInspection)
                ?? Task.FromResult(State ?? (Reachable ? LocalHttpServerState.ExternalServer : LocalHttpServerState.Unavailable));

            public bool VerifyListenerOwnership(string url) => false;

            public bool HasManagedServerLaunchHandle => true;

            public bool ClearUvxCache() => false;

            public bool StartLocalHttpServer(bool quiet = false)
            {
                LaunchCalls++;
                StartedEndpoint = HttpEndpointUtility.GetLocalBaseUrl();
                if (LaunchSucceeds)
                    Reachable = true;
                return LaunchSucceeds;
            }

            public string GetLocalHttpServerLaunchLogPath() => LogPath ?? "fixture-launch.log";

            public (string Reason, string Log) GetLastLaunchFailure(string localUrl) =>
                failedEndpoint == localUrl ? ("The launcher exited before the server became reachable.", RedactedLog) : default;

            public string GetCurrentLaunchLogPath(string localUrl) =>
                LaunchEndpoint == null || LaunchEndpoint == localUrl ? GetLocalHttpServerLaunchLogPath() : null;

            public bool IsManagedServerLaunchProcessAlive() => Alive;

            public void LogLocalHttpServerLaunchFailure()
            {
                if (LogPath == null)
                    throw new InvalidOperationException("Unexpected launch failure path.");
                LaunchFailures++;
                failedEndpoint = HttpEndpointUtility.GetLocalBaseUrl();
            }

            public bool StopLocalHttpServer()
            {
                StopCalls++;
                return true;
            }

            public bool StopManagedLocalHttpServer()
            {
                StopCalls++;
                return true;
            }

            public bool IsLocalHttpServerRunning() => Reachable;

            public bool IsLocalHttpServerReachable() => Reachable;

            public bool TryGetLocalHttpServerCommand(out string command, out string error)
            {
                command = null;
                error = "memory-only";
                return false;
            }

            public bool IsLocalUrl() => true;

            public bool CanStartLocalServer() => true;
        }
    }
}

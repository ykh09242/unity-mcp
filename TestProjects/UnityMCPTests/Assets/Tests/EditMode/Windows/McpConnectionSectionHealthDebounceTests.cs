using System;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Services.Transport;
using MCPForUnity.Editor.Windows;
using MCPForUnity.Editor.Windows.Components.Advanced;
using MCPForUnity.Editor.Windows.Components.Connection;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace MCPForUnityTests.Editor.Windows
{
    [Parallelizable(ParallelScope.None)]
    public class McpConnectionHealthSessionTests : TemporaryTransportTestBase
    {
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;

        private sealed class SessionClient : IMcpTransportClient
        {
            public string TransportName => "fixture";
            public TransportState State { get; private set; } = TransportState.Disconnected("fixture");
            public bool IsConnected => State.IsConnected;
            public TaskCompletionSource<bool> Pending;
            public int Probes;

            public Task<bool> StartAsync()
            {
                State = TransportState.Connected(TransportName, port: 1234, sessionId: "private-session", details: "private-endpoint");
                return Task.FromResult(true);
            }

            public Task StopAsync()
            {
                State = TransportState.Disconnected(TransportName);
                return Task.CompletedTask;
            }

            public Task<bool> VerifyAsync()
            {
                Probes++;
                return Pending?.Task ?? Task.FromResult(true);
            }

            public Task ReregisterToolsAsync() => Task.CompletedTask;
        }

        [Test]
        public void ReconnectAtSameAddressRejectsLateProbeAndExportsOnlyExistingCheck()
        {
            var client = new SessionClient();
            var manager = new TransportManager();
            manager.Configure(() => client, () => new SessionClient());
            UseTemporaryTransport(manager);
            var config = EditorConfigurationCache.Instance;
            var force = typeof(EditorConfigurationCache).GetField("_forceStdioForSession", Instance);
            var http = typeof(EditorConfigurationCache).GetField("_useHttpTransport", Instance);
            var scope = typeof(EditorConfigurationCache).GetField("_httpTransportScope", Instance);
            var original = (force.GetValue(config), http.GetValue(config), scope.GetValue(config));
            var bridge = typeof(MCPServiceLocator).GetField("_bridgeService", BindingFlags.NonPublic | BindingFlags.Static);
            var previous = bridge.GetValue(null);
            var owner = ScriptableObject.CreateInstance<MCPForUnityEditorWindow>();
            try
            {
                // Isolate only the in-memory selection for this synchronous test. Never write EditorPrefs or launch a real client.
                force.SetValue(config, false);
                http.SetValue(config, true);
                scope.SetValue(config, "local");
                bridge.SetValue(null, new BridgeControlService());
                var section = (McpConnectionSection)FormatterServices.GetUninitializedObject(typeof(McpConnectionSection));
                typeof(MCPForUnityEditorWindow).GetField("guiCreated", Instance).SetValue(owner, true);
                typeof(MCPForUnityEditorWindow).GetField("connectionSection", Instance).SetValue(owner, section);
                var advanced = (McpAdvancedSection)FormatterServices.GetUninitializedObject(typeof(McpAdvancedSection));
                var context = new Label();
                var dot = new VisualElement();
                typeof(McpAdvancedSection).GetField("healthContext", Instance).SetValue(advanced, context);
                typeof(McpAdvancedSection).GetField("healthIndicator", Instance).SetValue(advanced, dot);
                typeof(MCPForUnityEditorWindow).GetField("advancedSection", Instance).SetValue(owner, advanced);
                int updates = 0;
                section.SetHealthStatusUpdateCallback((_, _) => updates++);

                JToken Export()
                {
                    int probes = client.Probes;
                    typeof(MCPForUnityEditorWindow).GetMethod("RefreshLastCheck", Instance).Invoke(owner, null);
                    var capture = typeof(MCPForUnityEditorWindow).GetMethod("CaptureDiagnosticInput", Instance);
                    var input = (JObject)capture.Invoke(owner, new object[] { McpDiagnosticBundle.Connection });
                    var report = McpDiagnosticBundle.Build(input, McpDiagnosticBundle.Connection, DateTimeOffset.UtcNow);
                    StringAssert.DoesNotContain("private-", report.ToString());
                    Assert.AreEqual(probes, client.Probes);
                    return report["connection"]["last_check"];
                }

                Assert.AreEqual(JTokenType.Null, Export().Type);
                Assert.IsNull(manager.GetClient(TransportMode.Http));
                Assert.IsTrue(manager.StartAsync(TransportMode.Http).Result);
                section.VerifyBridgeConnectionAsync().GetAwaiter().GetResult();
                typeof(McpConnectionSection).GetField("checkedAt", Instance).SetValue(section, EditorApplication.timeSinceStartup - 42);
                var first = Export();
                Assert.AreEqual("Healthy", first.Value<string>("status"));
                Assert.IsTrue(first.Value<bool>("current_session"));
                Assert.GreaterOrEqual(first.Value<long>("age_seconds"), 42);
                StringAssert.Contains("Current session", context.text);
                Assert.IsTrue(dot.ClassListContains("healthy"));
                scope.SetValue(config, "remote");
                Assert.IsFalse(Export().Value<bool>("current_session"));
                Assert.IsFalse(dot.ClassListContains("healthy"));
                StringAssert.Contains("Previous session", context.text);
                scope.SetValue(config, "local");

                var delayed = client.Pending = new TaskCompletionSource<bool>();
                var old = section.VerifyBridgeConnectionAsync();
                Assert.IsFalse(old.IsCompleted);
                section.VerifyBridgeConnectionAsync().GetAwaiter().GetResult();
                Assert.AreEqual(2, client.Probes);
                client.StopAsync().GetAwaiter().GetResult();
                Assert.IsFalse(Export().Value<bool>("current_session"));
                // Automatic WebSocket reconnect reuses the client, manager intent and even session ID.
                Assert.IsTrue(client.StartAsync().Result);
                Assert.IsFalse(Export().Value<bool>("current_session"));
                client.Pending = null;
                section.VerifyBridgeConnectionAsync().GetAwaiter().GetResult();
                Assert.AreEqual(3, client.Probes);
                Assert.IsTrue(Export().Value<bool>("current_session"));
                delayed.SetResult(false);
                Assert.IsTrue(old.IsCompleted);
                old.GetAwaiter().GetResult();
                Assert.AreEqual(2, updates);
                Assert.AreEqual("Healthy", Export().Value<string>("status"));
                Assert.IsTrue(manager.StartAsync(TransportMode.Http).Result);
                Assert.IsFalse(Export().Value<bool>("current_session"));
            }
            finally
            {
                bridge.SetValue(null, previous);
                force.SetValue(config, original.Item1);
                http.SetValue(config, original.Item2);
                scope.SetValue(config, original.Item3);
                UnityEngine.Object.DestroyImmediate(owner);
            }
        }
    }

    /// <summary>
    /// Regression tests for the stdio health-verification debounce: a domain reload briefly
    /// rebinds the bridge listener (the port can hop, e.g. 6402 -> 6403), during which a single
    /// VerifyAsync() ping transiently fails with "Bridge not running" even though the bridge
    /// recovers on its own. The health indicator must not flash "broken" on that lone miss —
    /// mirroring the #1207 orphaned-session debounce.
    /// </summary>
    public class McpConnectionSectionHealthDebounceTests
    {
        private static readonly int Threshold = McpConnectionSection.UnhealthyVerificationThreshold;

        [Test]
        public void SingleVerifyMiss_DoesNotReportUnhealthy()
        {
            // The lone transient miss during a reload rebind must be tolerated.
            Assert.IsFalse(McpConnectionSection.ShouldReportUnhealthy(1));
        }

        [Test]
        public void BelowThreshold_DoesNotReportUnhealthy()
        {
            Assert.IsFalse(McpConnectionSection.ShouldReportUnhealthy(Threshold - 1));
        }

        [Test]
        public void AtThreshold_ReportsUnhealthy()
        {
            Assert.IsTrue(McpConnectionSection.ShouldReportUnhealthy(Threshold));
        }

        [Test]
        public void PastThreshold_ReportsUnhealthy()
        {
            Assert.IsTrue(McpConnectionSection.ShouldReportUnhealthy(Threshold + 3));
        }

        [Test]
        public void Threshold_RequiresMoreThanOneFailure()
        {
            // The whole point of the debounce: a single miss must never be enough.
            Assert.GreaterOrEqual(Threshold, 2);
        }
    }
}

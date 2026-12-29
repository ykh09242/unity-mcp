using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Services.Transport;
using MCPForUnity.Editor.Services.Transport.Transports;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;

namespace MCPForUnityTests.Editor.Services
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    [TestFixture]
    public class WebSocketTransportClientTests
    {
        [Test]
        public async Task ResumeClockRegistrationPublishesEditorClockSample()
        {
            RequireOwnedProgressEditor();
            using var peer = new ProgressWirePeer();
            using var client = peer.CreateClient();
            long before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            try
            {
                Assert.IsTrue(await client.StartAsync());
                var registration = await peer.Negotiate(false);
                CollectionAssert.Contains(registration["capabilities"].Values<string>().ToArray(), CommandResumeJournal.ClockCapability);
                Assert.AreEqual(JTokenType.Integer, registration["resume_clock_unix_ms"].Type);
                Assert.That(registration.Value<long>("resume_clock_unix_ms"), Is.InRange(before, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                peer.AssertHealthy();
            }
            finally
            {
                await client.StopAsync();
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task EditorStateClockRequestIsScopedToMatchingExecuteFrame(bool bound)
        {
            RequireOwnedProgressEditor();
            using var peer = new ProgressWirePeer();
            using var client = peer.CreateClient();
            try
            {
                Assert.IsTrue(await client.StartAsync());
                await peer.Negotiate(false);
                var target = ProjectIdentityUtility.CaptureEditorTarget();
                string firstId = Guid.NewGuid().ToString("D");
                foreach (string id in new[] { firstId, Guid.NewGuid().ToString("D") })
                {
                    peer.Send(
                        new JObject
                        {
                            ["type"] = "execute",
                            ["name"] = "get_editor_state",
                            ["params"] = bound ? new JObject { ["expected_editor_generation"] = target["generation"] } : new JObject(),
                            ["id"] = id,
                            ["editor_clock_request"] = firstId,
                        }
                    );
                    var reply = await peer.Result(id);
                    var state = (JObject)reply.SelectToken("result.result.data");
                    Assert.IsNotNull(state);
                    if (bound)
                        Assert.IsTrue(JToken.DeepEquals(target, state["editor_target"]));
                    Assert.IsNotNull(state["observed_at_unix_ms"]);
                    Assert.AreEqual(id == firstId ? firstId : null, (string)state.SelectToken("_editor_clock.request_id"));
                }
                peer.AssertHealthy();
            }
            finally
            {
                await client.StopAsync();
            }
        }

        [Test]
        public async Task FailedInitialConnection_PreservesReasonThroughCleanupUntilExplicitStop()
        {
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var options = new WebSocketTransportClient.OwnedConnectionOptions(
                new Uri($"ws://127.0.0.1:{port}/hub/plugin"),
                "synthetic-launch-token",
                "FailureFixture",
                "failure-fixture",
                "FailureFixture/Project",
                "6000.0.0f1"
            );
            using var client = new WebSocketTransportClient(null, options);
            UnityEngine.TestTools.LogAssert.Expect(UnityEngine.LogType.Error, new System.Text.RegularExpressions.Regex(@"\[WebSocket\] Connection failed\."));
            Assert.IsFalse(await client.StartAsync());
            Assert.IsFalse(client.IsConnected);
            StringAssert.Contains("Connection failed", client.State.Error);
            await client.StopAsync();
            Assert.IsNull(client.State.Error, "An explicit stop clears the previous failed-start diagnostic.");
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task PhaseDiagnostics_RealPeerNegotiationPreservesImportAndResult(bool negotiated)
        {
            RequireOwnedProgressEditor();
            string asset = "Assets/__PhaseDiagnostic_" + Guid.NewGuid().ToString("N") + ".txt";
            string correlation = Guid.NewGuid().ToString("N");
            var logType = typeof(WebSocketTransportClient).Assembly.GetType("MCPForUnity.Editor.Helpers.McpLogRecord");
            var cached = logType.GetField("_isEnabledCached", BindingFlags.Static | BindingFlags.NonPublic);
            bool previous = (bool)cached.GetValue(null);
            const string child = "__next15_import";
            using var handlers = new ProgressHandlerScope();
            using var settings = NativeProgressProbe.EnableTools("batch_execute");
            int calls = 0;
            handlers.Set(
                child,
                new MCPForUnity.Editor.Tools.HandlerInfo(
                    child,
                    _ =>
                    {
                        calls++;
                        return MCPForUnity.Editor.Tools.ManageAsset.HandleCommand(new JObject { ["action"] = "import", ["path"] = asset });
                    },
                    null
                )
            );
            using var peer = new ProgressWirePeer();
            using var client = peer.CreateClient();
            try
            {
                System.IO.File.WriteAllText(asset, "owned diagnostic fixture");
                cached.SetValue(null, true); // Restore the in-memory switch; never change user preferences.
                Assert.IsTrue(await client.StartAsync());
                var registration = await peer.Negotiate(false, negotiated);
                CollectionAssert.Contains(registration["capabilities"].Values<string>().ToArray(), "phase_timing_v1");
                Assert.AreEqual(negotiated, GetField(client, "_phaseTimingNegotiated"));
                string id = Guid.NewGuid().ToString("D");
                peer.Send(
                    new JObject
                    {
                        ["type"] = "execute",
                        ["id"] = id,
                        ["name"] = "batch_execute",
                        ["timeout"] = 30,
                        ["params"] = new JObject { ["commands"] = new JArray(new JObject { ["tool"] = child }), ["private"] = "secret/path" },
                        ["diagnostics"] = new JObject { ["correlation"] = correlation },
                    }
                );
                var result = await peer.Result(id);
                Assert.AreEqual(1, calls);
                Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<UnityEngine.TextAsset>(asset));
                CollectionAssert.AreEquivalent(new[] { "type", "id", "result" }, result.Properties().Select(property => property.Name));
                await peer.Barrier();
                JObject row = null;
                string root = System.IO.Path.GetFullPath(System.IO.Path.Combine(UnityEngine.Application.dataPath, "../Library/MCPForUnity/Logs"));
                for (int attempt = 0; attempt < 100; attempt++)
                {
                    logType.GetMethod("Flush", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { 2000 });
                    if (System.IO.Directory.Exists(root))
                        foreach (string file in System.IO.Directory.GetFiles(root))
                        {
                            using var stream = new System.IO.FileStream(
                                file,
                                System.IO.FileMode.Open,
                                System.IO.FileAccess.Read,
                                System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete
                            );
                            using var reader = new System.IO.StreamReader(stream);
                            while (reader.ReadLine() is string line)
                                if (line.Contains(correlation))
                                    row = JObject.Parse(line);
                        }
                    if (row != null || !negotiated)
                        break;
                    await Task.Delay(10);
                }
                if (negotiated)
                {
                    Assert.IsNotNull(row, "Actual command must emit a joined record after execution and delivery settle.");
                    Assert.AreEqual("server", row.Value<string>("correlation_source"));
                    Assert.GreaterOrEqual(row.Value<double>("import_ms"), 0d);
                    Assert.IsNotNull(row["import_ms"]);
                    Assert.AreEqual("sent", row.Value<string>("delivery"));
                    Assert.IsFalse(row.ToString().Contains(asset));
                    Assert.IsFalse(row.ToString().Contains("secret"));
                }
                else
                    Assert.IsNull(row, "Old peers cannot inject a correlation.");
                peer.AssertHealthy();
            }
            finally
            {
                try
                {
                    await StopOwnedProgressClient(client);
                }
                finally
                {
                    cached.SetValue(null, previous);
                    AssetDatabase.DeleteAsset(asset);
                    if (System.IO.File.Exists(asset))
                        System.IO.File.Delete(asset);
                }
            }
        }

        private sealed class TimingSerializationProbe
        {
            internal int Reads;
            internal string Value = new string('x', 100000);
            public string Payload
            {
                get
                {
                    Reads++;
                    return Value;
                }
            }
        }

        private static WebSocketTransportClient CreateTimingClient(bool compression) =>
            new WebSocketTransportClient(
                null,
                new WebSocketTransportClient.OwnedConnectionOptions(
                    new Uri("ws://127.0.0.1:1"),
                    Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
                    "core13",
                    "core13",
                    "core13-memory-only",
                    "fixture",
                    compression
                )
            );

        [TestCase(32, false, false)]
        [TestCase(300000, true, false)]
        [TestCase(400000, true, true)]
        public async Task TimedSuccessfulWriterPreservesEveryFrameAndSerializesOnce(int characters, bool negotiated, bool compression)
        {
            using var client = CreateTimingClient(compression);
            using var current = new CancellationTokenSource();
            SetField(client, "_connectionCts", current);
            SetField(client, "_largeResultNegotiated", negotiated);
            SetField(client, "_compressionNegotiated", compression);
            var expected = new List<Tuple<WebSocketMessageType, byte[]>>();
            var actual = new List<Tuple<WebSocketMessageType, byte[]>>();
            Task Record(List<Tuple<WebSocketMessageType, byte[]>> frames, ArraySegment<byte> bytes, WebSocketMessageType type)
            {
                var copy = new byte[bytes.Count];
                Buffer.BlockCopy(bytes.Array, bytes.Offset, copy, 0, bytes.Count);
                frames.Add(Tuple.Create(type, copy));
                return Task.CompletedTask;
            }
            string id = "f88b3f2a-ef07-4ad4-a9a6-1b9bdb5b9cb0";
            string value = new string('\u6f22', characters) + "\ud83d\ude80";
            string baseline = Newtonsoft.Json.JsonConvert.SerializeObject(
                new
                {
                    type = "command_result",
                    id,
                    result = new { Payload = value },
                }
            );
            await LargeResultWriter.SendJsonAsync(
                id,
                baseline,
                negotiated,
                (bytes, type, _) => Record(expected, bytes, type),
                current.Token,
                compression,
                compression
            );
            JObject row = null;
            var timing = new CommandPhaseTiming(() => 10, 1000, item => row = item, CommandPhaseTiming.Transport.WebSocket);
            var probe = new TimingSerializationProbe { Value = value };
            Func<ArraySegment<byte>, WebSocketMessageType, CancellationToken, Task> writer = (bytes, type, _) => Record(actual, bytes, type);
            try
            {
                var send = typeof(WebSocketTransportClient).GetMethod("SendOwnedCommandResultCoreAsync", BindingFlags.Instance | BindingFlags.NonPublic);
                await (Task)send.Invoke(client, new object[] { id, probe, current.Token, current.Token, timing, writer });
                timing.ExecutionDone();
                timing.DeliveryDone(CommandPhaseTiming.Delivery.Sent);
                Assert.AreEqual(1, probe.Reads);
                Assert.AreEqual(expected.Count, actual.Count);
                for (int i = 0; i < expected.Count; i++)
                {
                    Assert.AreEqual(expected[i].Item1, actual[i].Item1);
                    CollectionAssert.AreEqual(expected[i].Item2, actual[i].Item2);
                }
                if (compression)
                    Assert.AreEqual("gzip", JObject.Parse(Encoding.UTF8.GetString(actual[0].Item2)).Value<string>("encoding"));
                if (negotiated)
                    Assert.Greater(actual.Count, 1);
                else
                    Assert.AreEqual(1, actual.Count);
                Assert.AreEqual("sent", row.Value<string>("delivery"));
                Assert.IsNotNull(row["send_ms"]);
                StringAssert.DoesNotContain(id, row.ToString());
                StringAssert.DoesNotContain("Payload", row.ToString());
            }
            finally
            {
                client.ForceStop();
            }
        }

        [Test]
        public void TimedResponseSerializesOnceAndCannotWriteToReplacementConnection()
        {
            using var client = CreateTimingClient(false);
            using var obsolete = new CancellationTokenSource();
            using var current = new CancellationTokenSource();
            using var replacement = new ClientWebSocket();
            SetField(client, "_connectionCts", current);
            SetField(client, "_socket", replacement);
            Newtonsoft.Json.Linq.JObject row = null;
            var timing = new MCPForUnity.Editor.Services.Transport.CommandPhaseTiming(
                () => 0,
                1000,
                value => row = value,
                MCPForUnity.Editor.Services.Transport.CommandPhaseTiming.Transport.WebSocket
            );
            var probe = new TimingSerializationProbe();
            try
            {
                var send = typeof(WebSocketTransportClient).GetMethod("SendTimedCommandResultAsync", BindingFlags.Instance | BindingFlags.NonPublic);
                var error = Assert.Throws<TargetInvocationException>(() =>
                    send.Invoke(client, new object[] { "private-opaque-request", probe, obsolete.Token, timing })
                );
                Assert.IsInstanceOf<OperationCanceledException>(error.InnerException);
                timing.ExecutionDone();
                timing.DeliveryDone(MCPForUnity.Editor.Services.Transport.CommandPhaseTiming.Delivery.Canceled);
                Assert.AreEqual(1, probe.Reads, "Timing must not add a second result serialization.");
                Assert.AreEqual(WebSocketState.None, replacement.State);
                StringAssert.DoesNotContain("private-opaque-request", row.ToString());
                StringAssert.DoesNotContain("Payload", row.ToString());
                Assert.IsNull(row["send_ms"]);
            }
            finally
            {
                client.ForceStop();
            }
        }

        [Test]
        public async Task BoundedFinalDeliveryCannotWriteToReplacementConnectionAfterWriterWait()
        {
            using var client = CreateTimingClient(false);
            using var original = new CancellationTokenSource();
            using var delivery = CancellationTokenSource.CreateLinkedTokenSource(original.Token);
            using var replacement = new CancellationTokenSource();
            using var originalSocket = new ClientWebSocket();
            using var replacementSocket = new ClientWebSocket();
            SetField(client, "_connectionCts", original);
            SetField(client, "_socket", originalSocket);
            var writer = (SemaphoreSlim)GetField(client, "_sendLock");
            await writer.WaitAsync();
            bool held = true;
            try
            {
                var send = typeof(WebSocketTransportClient).GetMethod("SendOwnedCommandResultAsync", BindingFlags.Instance | BindingFlags.NonPublic);
                var pending = (Task)send.Invoke(client, new object[] { "owned-generation-result", new { done = true }, original.Token, delivery.Token, null });
                Assert.IsFalse(pending.IsCompleted);
                Assert.AreEqual(1, GetField(client, "_activeSends"));
                SetField(client, "_connectionCts", replacement);
                SetField(client, "_socket", replacementSocket);
                writer.Release();
                held = false;
                try
                {
                    await pending;
                    Assert.Fail("The old generation must not send after its writer wait.");
                }
                catch (OperationCanceledException) { }
                Assert.AreEqual(WebSocketState.None, originalSocket.State);
                Assert.AreEqual(WebSocketState.None, replacementSocket.State);
                Assert.IsFalse(replacement.IsCancellationRequested);
                Assert.AreEqual(0, GetField(client, "_activeSends"));
            }
            finally
            {
                if (held)
                    writer.Release();
                client.ForceStop();
            }
        }

        [Test]
        public async Task PartialChunkedResultStopsAtReplacementGeneration()
        {
            RequireOwnedProgressEditor();
            using var originalPeer = new ProgressWirePeer();
            using var replacementPeer = new ProgressWirePeer();
            using var originalSocket = await originalPeer.ConnectBare();
            using var replacementSocket = await replacementPeer.ConnectBare();
            using var client = CreateTimingClient(false);
            using var original = new CancellationTokenSource();
            using var replacement = new CancellationTokenSource();
            using var delivery = CancellationTokenSource.CreateLinkedTokenSource(original.Token);
            SetField(client, "_connectionCts", original);
            SetField(client, "_socket", originalSocket);
            SetField(client, "_largeResultNegotiated", true);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var frame = typeof(WebSocketTransportClient).GetMethod("SendOwnedFrameAsync", flags);
            int sent = 0;
            async Task WriteThenReplace(ArraySegment<byte> bytes, WebSocketMessageType type, CancellationToken sendToken)
            {
                await (Task)frame.Invoke(client, new object[] { bytes, type, original.Token, sendToken, null });
                if (++sent == 2)
                {
                    SetField(client, "_connectionCts", replacement);
                    SetField(client, "_socket", replacementSocket);
                }
            }
            try
            {
                string id = Guid.NewGuid().ToString("D");
                Func<ArraySegment<byte>, WebSocketMessageType, CancellationToken, Task> writer = WriteThenReplace;
                var send = typeof(WebSocketTransportClient).GetMethod("SendOwnedCommandResultCoreAsync", flags);
                var pending = (Task)
                    send.Invoke(client, new object[] { id, new { payload = new string('x', 512 * 1024) }, original.Token, delivery.Token, null, writer });
                try
                {
                    await pending;
                    Assert.Fail("Later chunks must reject the replaced generation.");
                }
                catch (OperationCanceledException) { }
                Assert.AreEqual(2, sent, "The original peer received only the descriptor and first binary message.");
                await originalPeer.Message(message => message.Value<string>("type") == "result_start" && message.Value<string>("id") == id);
                var result = typeof(WebSocketTransportClient).GetMethod("SendTimedCommandResultAsync", flags);
                string next = Guid.NewGuid().ToString("D");
                await (Task)result.Invoke(client, new object[] { next, new { done = true }, replacement.Token, null });
                Assert.IsTrue((await replacementPeer.Result(next))["result"].Value<bool>("done"));
                originalPeer.AssertHealthy();
                replacementPeer.AssertHealthy();
            }
            finally
            {
                client.ForceStop();
            }
        }

        [TestCase("legacy")]
        [TestCase("2026-07-28")]
        [Explicit("Requires the fixed owned production HTTP server and concurrent real SDK owner.")]
        public async Task CommandProgress_RealSdkNotificationReleasesOwnedNativeSecondItem(string mode)
        {
            Assert.AreEqual("1", Environment.GetEnvironmentVariable("UNITY_MCP_OWNED_TRANSPORT_TESTS"));
            Assert.IsTrue(UnityEngine.Application.isBatchMode);
            Assert.IsFalse(StdioBridgeHost.IsRunning, "Never share another active host.");
            string root = Environment.GetEnvironmentVariable("UNITY_MCP_COMMAND_PROGRESS_SDK_ROOT");
            string endpointPath = Environment.GetEnvironmentVariable("UNITY_MCP_COMMAND_PROGRESS_WS_ENDPOINT");
            Assert.IsTrue(!string.IsNullOrEmpty(root) && System.IO.Path.IsPathRooted(root) && System.IO.Directory.Exists(root));
            Assert.AreEqual(System.IO.Path.Combine(System.IO.Path.GetFullPath(root), "ws-server.json"), System.IO.Path.GetFullPath(endpointPath));
            JObject server = await StdioBridgeReconnectTests.AwaitSdkCheckpoint(endpointPath, 1000);
            Assert.AreEqual("core06-owned-ws-server-v1", server.Value<string>("protocol"));
            var http = new Uri(server.Value<string>("http_url"));
            Assert.AreEqual("http", http.Scheme);
            Assert.AreEqual("127.0.0.1", http.Host);
            Assert.AreEqual("/", http.AbsolutePath);
            Assert.IsEmpty(http.UserInfo);
            Assert.IsEmpty(http.Query);
            Assert.IsEmpty(http.Fragment);
            string token = server.Value<string>("token");
            Assert.That(token.Length, Is.InRange(32, 256));
            string folder = System.IO.Path.Combine(System.IO.Path.GetFullPath(root), "ws", mode);
            Assert.IsFalse(System.IO.Directory.Exists(folder), "Never overwrite an earlier native/SDK attempt.");
            System.IO.Directory.CreateDirectory(folder);
            const string first = "__core06_ws_sdk_first",
                second = "__core06_ws_sdk_second",
                hash = "d0c0f006";
            int firstCalls = 0,
                secondCalls = 0;
            var release = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var settled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var handlers = new ProgressHandlerScope();
            using var enabled = NativeProgressProbe.EnableTools("batch_execute");
            handlers.Set(
                first,
                new MCPForUnity.Editor.Tools.HandlerInfo(
                    first,
                    _ =>
                    {
                        firstCalls++;
                        return new { done = true };
                    },
                    null
                )
            );
            handlers.Set(second, new MCPForUnity.Editor.Tools.HandlerInfo(second, null, async _ =>
                {
                    secondCalls++;
                    entered.TrySetResult(true);
                    try
                    {
                        return await release.Task.ConfigureAwait(true);
                    }
                    finally
                    {
                        settled.TrySetResult(true);
                    }
                }));
            NativeProgressProbe.RequireBatchCapacity(new JObject { ["commands"] = new JArray(new JObject(), new JObject()) });
            using var client = new WebSocketTransportClient(
                MCPServiceLocator.ToolDiscovery,
                new WebSocketTransportClient.OwnedConnectionOptions(
                    new Uri("ws://127.0.0.1:" + http.Port + "/hub/plugin"),
                    token,
                    "Core06Progress",
                    hash,
                    "core06-owned-memory-project",
                    UnityEngine.Application.unityVersion
                )
            );
            try
            {
                Task<bool> start = client.StartAsync();
                await NativeProgressProbe.AwaitOwned(start);
                Assert.IsTrue(await start);
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var session = typeof(WebSocketTransportClient).GetField("_sessionId", BindingFlags.NonPublic | BindingFlags.Instance);
                var negotiated = typeof(WebSocketTransportClient).GetField("_commandProgressNegotiated", BindingFlags.NonPublic | BindingFlags.Instance);
                while (string.IsNullOrEmpty((string)session.GetValue(client)) && clock.ElapsedMilliseconds < 5000)
                    await Task.Delay(10);
                Assert.IsNotEmpty((string)session.GetValue(client), "The real PluginHub must register this native client before SDK dispatch.");
                Assert.IsTrue((bool)negotiated.GetValue(client));
                var registrationField = typeof(WebSocketTransportClient).GetField("_registrationTask", BindingFlags.NonPublic | BindingFlags.Instance);
                while (registrationField.GetValue(client) == null && clock.ElapsedMilliseconds < 5000)
                    await Task.Delay(10);
                var registration = (Task)registrationField.GetValue(client);
                Assert.IsNotNull(registration);
                await NativeProgressProbe.AwaitOwned(registration);
                Assert.IsTrue(client.IsConnected, "Actual tool registration must complete on the same live native connection.");
                using (
                    var manifest = new System.IO.StreamWriter(
                        new System.IO.FileStream(System.IO.Path.Combine(folder, "endpoint.json"), System.IO.FileMode.CreateNew, System.IO.FileAccess.Write),
                        new UTF8Encoding(false)
                    )
                )
                    manifest.Write(
                        new JObject
                        {
                            ["protocol"] = "core06-owned-ws-probe-v1",
                            ["mode"] = mode,
                            ["http_url"] = http.GetLeftPart(UriPartial.Authority),
                            ["token"] = token,
                            ["unity_instance"] = hash,
                            ["session_id"] = (string)session.GetValue(client),
                            ["first"] = first,
                            ["second"] = second,
                        }.ToString(Newtonsoft.Json.Formatting.None)
                    );
                var observed = await StdioBridgeReconnectTests.AwaitSdkCheckpoint(System.IO.Path.Combine(folder, "progress-observed.json"), 15000);
                Assert.AreEqual("core06-owned-ws-probe-v1", observed.Value<string>("protocol"));
                Assert.AreEqual(mode, observed.Value<string>("mode"));
                Assert.AreEqual(1, observed.Value<int>("completed"));
                Assert.AreEqual(2, observed.Value<int>("total"));
                Assert.IsTrue(observed.Value<bool>("call_pending"));
                Assert.IsTrue(entered.Task.IsCompleted);
                Assert.IsFalse(settled.Task.IsCompleted, "Only the actual SDK progress callback releases this native handler.");
                Assert.AreEqual(1, firstCalls);
                Assert.AreEqual(1, secondCalls);
                release.TrySetResult(new { done = true });
                await NativeProgressProbe.AwaitOwned(settled.Task);
                var final = await StdioBridgeReconnectTests.AwaitSdkCheckpoint(System.IO.Path.Combine(folder, "final-result.json"), 5000);
                Assert.AreEqual(mode, final.Value<string>("mode"));
                Assert.AreEqual(2, final.Value<int>("attempted"));
                Assert.AreEqual(0, final.Value<int>("not_run"));
                Assert.IsFalse(final.Value<bool>("sdk_is_error"));
                Assert.IsTrue(final.Value<bool>("same_session_healthy"));
                Assert.IsTrue(final.Value<bool>("no_late_progress"));
                Assert.AreEqual(1, firstCalls);
                Assert.AreEqual(1, secondCalls);
            }
            finally
            {
                release.TrySetResult(new { done = true });
                try
                {
                    if (entered.Task.IsCompleted)
                        await NativeProgressProbe.AwaitOwned(settled.Task);
                }
                finally
                {
                    await StopOwnedProgressClient(client);
                }
            }
        }

        private const string CandidateBuilderMethodName = "BuildConnectionCandidateUris";
        private const string WebSocketTransportClientTypeName = "MCPForUnity.Editor.Services.Transport.Transports.WebSocketTransportClient";
        private static readonly MethodInfo BuildConnectionCandidateUrisMethod = ResolveCandidateBuilderMethod();

        [Test]
        public void CommandDeadline_UsesEarliestLimitAndAccountsForAdmissionTime()
        {
            const long now = 100000;
            Assert.AreEqual(33000, WebSocketTransportClient.CommandDeadlineRemainingMilliseconds(35, 2000, now + 40000, now));
            Assert.AreEqual(5000, WebSocketTransportClient.CommandDeadlineRemainingMilliseconds(35, 2000, now + 5000, now));
            Assert.AreEqual(33000, WebSocketTransportClient.CommandDeadlineRemainingMilliseconds(35, 2000, null, now));
            Assert.AreEqual(0, WebSocketTransportClient.CommandDeadlineRemainingMilliseconds(35, 35001, now + 40000, now));
            Assert.AreEqual(0, WebSocketTransportClient.CommandDeadlineRemainingMilliseconds(35, 0, now - 1, now));
            Assert.AreEqual(2147483000, WebSocketTransportClient.CommandDeadlineRemainingMilliseconds(int.MaxValue, 0, long.MaxValue, now));
            Assert.AreEqual(0, WebSocketTransportClient.CommandDeadlineRemainingMilliseconds(35, 0, long.MinValue, now));
        }

        [Test]
        public void CommandDeadline_CancelsExpiredAndPreservesCallerCancellation()
        {
            using var caller = new CancellationTokenSource();
            using var expired = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
            WebSocketTransportClient.ScheduleCommandDeadline(expired, 35, 35000, null, 100000);
            Assert.IsTrue(expired.IsCancellationRequested);

            using var active = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
            WebSocketTransportClient.ScheduleCommandDeadline(active, 35, 0, 140000, 100000);
            Assert.IsFalse(active.IsCancellationRequested);
            caller.Cancel();
            Assert.IsTrue(active.IsCancellationRequested);
        }

        [Test]
        public void SendFrameAsync_ObsoleteConnection_DoesNotUseReplacementSocket()
        {
            using var client = new WebSocketTransportClient();
            using var obsolete = new CancellationTokenSource();
            using var current = new CancellationTokenSource();
            using var replacement = new ClientWebSocket();
            SetField(client, "_connectionCts", current);
            SetField(client, "_socket", replacement);
            try
            {
                var send = typeof(WebSocketTransportClient).GetMethod("SendFrameAsync", BindingFlags.Instance | BindingFlags.NonPublic);
                var result = (Task)send.Invoke(client, new object[] { new ArraySegment<byte>(new byte[] { 1 }), WebSocketMessageType.Text, obsolete.Token });
                Assert.IsTrue(result.IsCanceled, "A stale sender must be canceled before touching the replacement socket.");
                Assert.AreEqual(WebSocketState.None, replacement.State);
                Assert.IsFalse(current.IsCancellationRequested);
            }
            finally
            {
                client.ForceStop();
            }
        }

        [Test]
        public void AttemptReconnectAsync_CanceledOldLifecycle_DoesNotStopNewConnection()
        {
            using var client = new WebSocketTransportClient();
            using var oldLifecycle = new CancellationTokenSource();
            using var newLifecycle = new CancellationTokenSource();
            using var newConnection = new CancellationTokenSource();
            oldLifecycle.Cancel();
            SetField(client, "_lifecycleCts", newLifecycle);
            SetField(client, "_connectionCts", newConnection);
            SetField(client, "_isReconnectingFlag", 1);
            try
            {
                var reconnect = typeof(WebSocketTransportClient).GetMethod("AttemptReconnectAsync", BindingFlags.Instance | BindingFlags.NonPublic);
                var args = reconnect.GetParameters().Length == 1 ? new object[] { oldLifecycle.Token } : new object[] { oldLifecycle.Token, oldLifecycle };
                ((Task)reconnect.Invoke(client, args)).GetAwaiter().GetResult();
                Assert.IsFalse(newConnection.IsCancellationRequested, "A stale reconnect worker must not stop the replacement connection.");
                Assert.AreSame(newConnection, GetField(client, "_connectionCts"));
                Assert.AreEqual(1, GetField(client, "_isReconnectingFlag"), "An old reconnect must not clear the new session's guard.");
            }
            finally
            {
                client.ForceStop();
            }
        }

        [Test]
        public async Task HandleSocketClosureAsync_CanceledDuringLoopStop_ReportsDisconnected()
        {
            using var client = new WebSocketTransportClient();
            using var lifecycle = new CancellationTokenSource();
            using var connection = new CancellationTokenSource();
            using var registration = connection.Token.Register(() => lifecycle.Cancel());
            SetField(client, "_lifecycleCts", lifecycle);
            SetField(client, "_connectionCts", connection);
            SetField(client, "_isConnected", true);
            SetField(client, "_state", TransportState.Connected("websocket", sessionId: "old-session"));
            try
            {
                var closure = typeof(WebSocketTransportClient).GetMethod("HandleSocketClosureAsync", BindingFlags.Instance | BindingFlags.NonPublic);
                await (Task)closure.Invoke(client, new object[] { "Server closed connection", connection.Token });
                await AwaitControlCondition(() => (int)GetField(client, "_isReconnectingFlag") == 0);
                Assert.IsFalse(client.IsConnected);
                Assert.IsFalse(client.State.IsConnected, "A reconnecting transport must not publish a connected state snapshot.");
                Assert.AreEqual("Server closed connection", client.State.Error);
                Assert.AreEqual(0, GetField(client, "_isReconnectingFlag"), "Canceled reconnect scheduling must release its guard.");
            }
            finally
            {
                client.ForceStop();
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ReplacementClosureAtReconnectPublication_RetiresGenerationAndPreservesRetry(bool closeBeforePublication)
        {
            using var client = new WebSocketTransportClient();
            using var lifecycle = new CancellationTokenSource();
            using var connection = CancellationTokenSource.CreateLinkedTokenSource(lifecycle.Token);
            using var admission = QueuedAdmissionFixture.NewAdmission();
            var receive = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var registeredConnection = connection.Token;
            var ack = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ack.SetResult(true);
            SetField(client, "_registrationAck", ack);
            SetField(client, "_lifecycleCts", lifecycle);
            SetField(client, "_connectionCts", connection);
            SetField(client, "_commandAdmission", admission);
            SetField(client, "_receiveTask", receive.Task);
            SetField(client, "_endpointUri", new Uri("ws://127.0.0.1/"));
            SetField(client, "_isReconnectingFlag", 1);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var closure = typeof(WebSocketTransportClient).GetMethod("HandleSocketClosureAsync", flags);
            var publish = typeof(WebSocketTransportClient).GetMethod("TryPublishConnected", flags);
            Task Close() => (Task)closure.Invoke(client, new object[] { "replacement closed", registeredConnection });
            bool PublishRegisterSend()
            {
                lock (GetField(client, "_ownershipLock"))
                    return (bool)publish.Invoke(client, new object[] { registeredConnection, true });
            }
            try
            {
                if (closeBeforePublication)
                {
                    await Close();
                    Assert.IsFalse(PublishRegisterSend(), "A successful register send cannot publish a closed connection.");
                    Assert.IsFalse(registeredConnection.IsCancellationRequested, "The existing worker must own the next retry.");
                }
                else
                {
                    Assert.IsTrue(PublishRegisterSend());
                    Assert.AreEqual(0, GetField(client, "_isReconnectingFlag"), "Publishing must release the previous worker in the same handoff.");
                    await Close();
                    await AwaitControlCondition(() => registeredConnection.IsCancellationRequested);
                }
                Assert.IsTrue(QueuedAdmissionFixture.Token(admission).IsCancellationRequested);
                Assert.IsFalse(client.IsConnected);
                Assert.IsFalse(client.State.IsConnected);
                Assert.AreEqual("replacement closed", client.State.Error);
                Assert.AreEqual(1, GetField(client, "_isReconnectingFlag"));
            }
            finally
            {
                lifecycle.Cancel();
                receive.TrySetResult(true);
                await client.StopAsync();
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void HandleSocketClosureAsync_OldConnectionError_PreservesReplacementSession(bool cancelOldConnection)
        {
            using var client = new WebSocketTransportClient();
            using var oldConnection = new CancellationTokenSource();
            using var newLifecycle = new CancellationTokenSource();
            using var newConnection = new CancellationTokenSource();
            using var registration = newConnection.Token.Register(() => newLifecycle.Cancel());
            if (cancelOldConnection)
                oldConnection.Cancel();
            SetField(client, "_lifecycleCts", newLifecycle);
            SetField(client, "_connectionCts", newConnection);
            SetField(client, "_isConnected", true);
            SetField(client, "_state", TransportState.Connected("websocket", sessionId: "new-session"));
            try
            {
                var closure = typeof(WebSocketTransportClient).GetMethod("HandleSocketClosureAsync", BindingFlags.Instance | BindingFlags.NonPublic);
                ((Task)closure.Invoke(client, new object[] { "Old socket was disposed", oldConnection.Token })).GetAwaiter().GetResult();
                Assert.AreSame(newConnection, GetField(client, "_connectionCts"));
                Assert.IsFalse(newConnection.IsCancellationRequested, "An old socket error must not cancel the replacement connection.");
                Assert.IsFalse(newLifecycle.IsCancellationRequested);
                Assert.IsTrue(client.IsConnected);
                Assert.AreEqual("new-session", client.State.SessionId);
                Assert.AreEqual(0, GetField(client, "_isReconnectingFlag"));
            }
            finally
            {
                client.ForceStop();
            }
        }

        [Test]
        public void HandleSocketClosureAsync_ForceStopAndRestartAfterValidation_PreservesReplacementSession()
        {
            using var client = new WebSocketTransportClient();
            using var oldLifecycle = new CancellationTokenSource();
            using var oldConnection = new CancellationTokenSource();
            using var newLifecycle = new CancellationTokenSource();
            using var newConnection = new CancellationTokenSource();
            using var reachedLog = new ManualResetEventSlim();
            using var resumeClosure = new ManualResetEventSlim();
            using var registration = newConnection.Token.Register(() => newLifecycle.Cancel());
            var logField = typeof(MCPForUnity.Editor.Helpers.McpLog).GetField("_debugEnabled", BindingFlags.Static | BindingFlags.NonPublic);
            bool previousDebug = (bool)logField.GetValue(null);
            logField.SetValue(null, true);
            SetField(client, "_lifecycleCts", oldLifecycle);
            SetField(client, "_connectionCts", oldConnection);
            SetField(client, "_isConnected", true);
            SetField(client, "_state", TransportState.Connected("websocket", sessionId: "old-session"));
            UnityEngine.Application.LogCallback pauseClosure = (message, trace, type) =>
            {
                if (!message.Contains("HandleSocketClosureAsync called. Reason: overlap-old"))
                    return;
                reachedLog.Set();
                resumeClosure.Wait(TimeSpan.FromSeconds(5));
            };
            UnityEngine.Application.logMessageReceivedThreaded += pauseClosure;
            Task closureTask = null;
            try
            {
                var closure = typeof(WebSocketTransportClient).GetMethod("HandleSocketClosureAsync", BindingFlags.Instance | BindingFlags.NonPublic);
                var oldToken = oldConnection.Token;
                closureTask = Task.Run(async () => await (Task)closure.Invoke(client, new object[] { "overlap-old", oldToken }));
                Assert.IsTrue(reachedLog.Wait(TimeSpan.FromSeconds(5)), "Pause the actual background callback after its ownership validation.");
                client.ForceStop();
                var restartLock = typeof(WebSocketTransportClient).GetField("_ownershipLock", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(client)
                    ?? new object();
                lock (restartLock)
                {
                    SetField(client, "_lifecycleCts", newLifecycle);
                    SetField(client, "_connectionCts", newConnection);
                    SetField(client, "_isConnected", true);
                    SetField(client, "_state", TransportState.Connected("websocket", sessionId: "new-session"));
                }
                resumeClosure.Set();
                Assert.IsTrue(SpinWait.SpinUntil(() => closureTask.IsCompleted, TimeSpan.FromSeconds(5)));
                closureTask.GetAwaiter().GetResult();
                Assert.AreSame(newConnection, GetField(client, "_connectionCts"));
                Assert.AreSame(newLifecycle, GetField(client, "_lifecycleCts"));
                Assert.IsFalse(newConnection.IsCancellationRequested);
                Assert.IsFalse(newLifecycle.IsCancellationRequested);
                Assert.IsTrue(client.IsConnected);
                Assert.AreEqual("new-session", client.State.SessionId);
            }
            finally
            {
                resumeClosure.Set();
                if (closureTask != null)
                    SpinWait.SpinUntil(() => closureTask.IsCompleted, TimeSpan.FromSeconds(5));
                UnityEngine.Application.logMessageReceivedThreaded -= pauseClosure;
                logField.SetValue(null, previousDebug);
                client.ForceStop();
            }
        }

        [TestCase("welcome")]
        [TestCase("registered")]
        public void HandleMessageAsync_ObsoleteConnection_PreservesCurrentSessionAndNegotiatedIntervals(string messageType)
        {
            using var client = new WebSocketTransportClient();
            using var oldConnection = new CancellationTokenSource();
            using var newLifecycle = new CancellationTokenSource();
            using var newConnection = new CancellationTokenSource();
            var previousCallbacks = EditorApplication.delayCall?.GetInvocationList() ?? Array.Empty<Delegate>();
            SetField(client, "_lifecycleCts", newLifecycle);
            SetField(client, "_connectionCts", newConnection);
            SetField(client, "_endpointUri", new Uri("ws://127.0.0.1:9100/hub/plugin"));
            SetField(client, "_sessionId", "new-session");
            SetField(client, "_state", TransportState.Connected("websocket", sessionId: "new-session"));
            try
            {
                var payload = new JObject
                {
                    ["type"] = messageType,
                    ["session_id"] = "old-session",
                    ["keepAliveInterval"] = 90,
                    ["serverTimeout"] = 120,
                };
                var handler = typeof(WebSocketTransportClient).GetMethod("HandleMessageAsync", BindingFlags.Instance | BindingFlags.NonPublic);
                ((Task)handler.Invoke(client, new object[] { payload.ToString(), oldConnection.Token })).GetAwaiter().GetResult();
                Assert.AreEqual("new-session", GetField(client, "_sessionId"));
                Assert.AreEqual("new-session", client.State.SessionId);
                Assert.AreEqual(TimeSpan.FromSeconds(15), GetField(client, "_keepAliveInterval"));
                Assert.AreEqual(TimeSpan.FromSeconds(15), GetField(client, "_socketKeepAliveInterval"));
                CollectionAssert.AreEqual(
                    previousCallbacks,
                    EditorApplication.delayCall?.GetInvocationList() ?? Array.Empty<Delegate>(),
                    "An obsolete registration must not enqueue a session preference write."
                );
            }
            finally
            {
                RemoveAddedDelayCallbacks(previousCallbacks);
                client.ForceStop();
            }
        }

        [Test]
        public void RegisteredSession_RestartBeforeDeferredPersistence_PreservesReplacementPreference()
        {
            using var client = new WebSocketTransportClient();
            using var oldLifecycle = new CancellationTokenSource();
            using var oldConnection = new CancellationTokenSource();
            using var newLifecycle = new CancellationTokenSource();
            using var newConnection = new CancellationTokenSource();
            string preferenceKey = $"{EditorPrefKeys.SessionId}_{ProjectIdentityUtility.GetProjectHash()}";
            bool hadPreference = EditorPrefs.HasKey(preferenceKey);
            string previousPreference = EditorPrefs.GetString(preferenceKey, string.Empty);
            var previousCallbacks = EditorApplication.delayCall?.GetInvocationList() ?? Array.Empty<Delegate>();
            SetField(client, "_lifecycleCts", oldLifecycle);
            SetField(client, "_connectionCts", oldConnection);
            SetField(client, "_endpointUri", new Uri("ws://127.0.0.1:9000/hub/plugin"));
            try
            {
                var registered = typeof(WebSocketTransportClient).GetMethod("HandleRegisteredAsync", BindingFlags.Instance | BindingFlags.NonPublic);
                (
                    (Task)
                        registered.Invoke(
                            client,
                            new object[]
                            {
                                new JObject { ["session_id"] = "old-session" },
                                oldConnection.Token,
                            }
                        )
                )
                    .GetAwaiter()
                    .GetResult();
                var callbacks = (EditorApplication.delayCall?.GetInvocationList() ?? Array.Empty<Delegate>()).Except(previousCallbacks).ToArray();
                Assert.AreEqual(1, callbacks.Length);
                Assert.AreEqual("old-session", client.State.SessionId, "The current owner must still publish registration.");
                client.ForceStop();
                lock (GetField(client, "_ownershipLock"))
                {
                    SetField(client, "_lifecycleCts", newLifecycle);
                    SetField(client, "_connectionCts", newConnection);
                    SetField(client, "_sessionId", "new-session");
                }
                EditorPrefs.SetString(preferenceKey, "new-session");
                foreach (var callback in callbacks)
                    ((EditorApplication.CallbackFunction)callback)();
                Assert.AreEqual("new-session", EditorPrefs.GetString(preferenceKey));
            }
            finally
            {
                RemoveAddedDelayCallbacks(previousCallbacks);
                if (hadPreference)
                    EditorPrefs.SetString(preferenceKey, previousPreference);
                else
                    EditorPrefs.DeleteKey(preferenceKey);
                client.ForceStop();
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void TryPublishConnectedEndpoint_RequiresExactCurrentConnection(bool currentOwner)
        {
            using var client = new WebSocketTransportClient();
            using var oldConnection = new CancellationTokenSource();
            using var newConnection = new CancellationTokenSource();
            var currentEndpoint = new Uri("ws://localhost:9100/hub/plugin");
            var oldFallback = new Uri("ws://127.0.0.1:9000/hub/plugin");
            SetField(client, "_connectionCts", newConnection);
            SetField(client, "_endpointUri", currentEndpoint);
            var publish = typeof(WebSocketTransportClient).GetMethod("TryPublishConnectedEndpoint", BindingFlags.Instance | BindingFlags.NonPublic);
            bool published = (bool)publish.Invoke(client, new object[] { currentOwner ? newConnection.Token : oldConnection.Token, oldFallback });
            Assert.AreEqual(currentOwner, published);
            Assert.AreEqual(currentOwner ? oldFallback : currentEndpoint, GetField(client, "_endpointUri"));
        }

        private static void RemoveAddedDelayCallbacks(Delegate[] previousCallbacks)
        {
            var callbacks = EditorApplication.delayCall?.GetInvocationList() ?? Array.Empty<Delegate>();
            foreach (var callback in callbacks.Except(previousCallbacks))
                EditorApplication.delayCall -= (EditorApplication.CallbackFunction)callback;
        }

        [TestCase("release")]
        [TestCase("expire")]
        [TestCase("cancel")]
        [TestCase("timer_lag")]
        [TestCase("cancel_lag")]
        [TestCase("retired")]
        public async Task CompletedCommandDeliveryUsesOriginalDeadlineAcrossWriterWait(string transition)
        {
            RequireOwnedProgressEditor();
            using var handlers = new ProgressHandlerScope();
            using var peer = new ProgressWirePeer();
            using var client = peer.CreateClient();
            string payload = new string('x', 2 * 1024 * 1024);
            const string name = "__slow_final_delivery";
            int calls = 0;
            handlers.Set(
                name,
                new MCPForUnity.Editor.Tools.HandlerInfo(
                    name,
                    _ =>
                    {
                        calls++;
                        return new { payload };
                    },
                    null
                )
            );
            var writer = (SemaphoreSlim)GetField(client, "_sendLock");
            bool held = false;
            try
            {
                Assert.IsTrue(await client.StartAsync());
                await peer.Negotiate(false);
                await writer.WaitAsync();
                held = true;
                string id = Guid.NewGuid().ToString("D");
                peer.Send(
                    new JObject
                    {
                        ["type"] = "execute",
                        ["id"] = id,
                        ["name"] = name,
                        ["timeout"] = transition == "expire" ? 3 : 30,
                    }
                );
                await AwaitControlCondition(() => calls == 1 && (int)GetField(client, "_activeSends") > 0);
                var work = (ConnectionCommandWork)GetField(client, "_commandWork");
                Task drained = work.DrainAsync();
                if (transition is "timer_lag" or "cancel_lag" or "retired")
                {
                    var callbacks =
                        (Dictionary<string, Func<Task>>)
                            typeof(ConnectionCommandWork).GetField("_cancellations", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(work);
                    var queued = callbacks[id].Target;
                    // Retire only this request's admission. The peer uses
                    // the connection's live admission to send its barrier.
                    var field = queued.GetType().GetField("Admission");
                    using var retired = transition == "retired" ? (IDisposable)Activator.CreateInstance(field.FieldType, true) : null;
                    if (retired != null)
                        field.SetValue(queued, retired);
                    if (transition == "timer_lag")
                        queued.GetType().GetField("deadlineAtMilliseconds", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(queued, 0d);
                    else
                    {
                        var marker =
                            transition == "retired"
                                ? queued.GetType().GetField("Admission").GetValue(queued)
                                : queued.GetType().GetField("cancellation", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(queued);
                        marker.GetType().GetMethod("Retire", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(marker, null);
                    }
                    writer.Release();
                    held = false;
                    await NativeProgressProbe.AwaitOwned(drained);
                }
                else if (transition == "release")
                {
                    await Task.Delay(2500);
                    Assert.IsFalse(drained.IsCompleted, "The caller's deadline still leaves time to deliver the completed response.");
                }
                else
                {
                    if (transition == "cancel")
                        peer.Send(new JObject { ["type"] = "cancel", ["id"] = id });
                    Assert.AreSame(
                        drained,
                        await Task.WhenAny(drained, Task.Delay(5000)),
                        "The admitted deadline or wire cancellation must release the blocked send."
                    );
                }
                if (held)
                    writer.Release();
                held = false;
                if (transition == "release")
                {
                    var descriptor = await peer.Message(message => message.Value<string>("type") == "result_start" && message.Value<string>("id") == id);
                    Assert.AreEqual(33, descriptor.Value<int>("chunk_count"));
                    Assert.AreEqual(payload, (await peer.Result(id)).SelectToken("result.result.payload").Value<string>());
                }
                await peer.Barrier();
                Assert.IsFalse(peer.Remaining().Any(message => message.Value<string>("id") == id));
                Assert.AreEqual(1, calls);
                Assert.AreEqual(1, peer.RegisteredCount);
                peer.AssertHealthy();
            }
            finally
            {
                if (held)
                    writer.Release();
                await StopOwnedProgressClient(client);
            }
        }

        [TestCase("expired")]
        [TestCase("canceled")]
        public async Task HeldFinalWriterHasBoundedDeliveryButRetainsActualHandlerOwner(string outcome)
        {
            RequireOwnedProgressEditor();
            using var handlers = new ProgressHandlerScope();
            using var settings = NativeProgressProbe.EnableTools("batch_execute");
            using var peer = new ProgressWirePeer();
            using var client = peer.CreateClient();
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            const string child = "__bounded_final_delivery";
            int calls = 0;
            handlers.Set(child, new MCPForUnity.Editor.Tools.HandlerInfo(child, null, _ =>
                {
                    if (Interlocked.Increment(ref calls) > 1)
                        return Task.FromResult<object>(new { complete = true });
                    entered.TrySetResult(true);
                    return release.Task;
                }));
            SemaphoreSlim writer = null;
            bool held = false;
            try
            {
                Assert.IsTrue(await client.StartAsync());
                await peer.Negotiate(false);
                await peer.Barrier();
                writer = (SemaphoreSlim)GetField(client, "_sendLock");
                await writer.WaitAsync();
                held = true;
                var command = new JObject { ["commands"] = new JArray(new JObject { ["tool"] = child }) };
                string first = Guid.NewGuid().ToString("D");
                string next = Guid.NewGuid().ToString("D");
                peer.Send(
                    new JObject
                    {
                        ["type"] = "execute",
                        ["id"] = first,
                        ["name"] = "batch_execute",
                        ["params"] = command,
                        ["timeout"] = outcome == "expired" ? 1 : 30,
                    }
                );
                await NativeProgressProbe.AwaitOwned(entered.Task);
                if (outcome == "canceled")
                    peer.Send(new JObject { ["type"] = "cancel", ["id"] = first });
                peer.Execute(next, "batch_execute", command, false);
                var work = (ConnectionCommandWork)GetField(client, "_commandWork");
                var observation = System.Diagnostics.Stopwatch.StartNew();
                await Task.Delay(3500);
                Assert.AreEqual(1, calls, "A delivery timeout cannot release the actual unfinished mutation.");
                Assert.IsFalse(work.DrainAsync().IsCompleted);
                release.TrySetResult(new { complete = true });
                while (calls < 2 && observation.ElapsedMilliseconds < 5000)
                    await Task.Delay(10);
                Assert.AreEqual(2, calls, "A held final writer must stop retaining FIFO after its bounded delivery attempt and actual execution settle.");
                Assert.IsFalse(((CancellationTokenSource)GetField(client, "_connectionCts")).IsCancellationRequested);
                writer.Release();
                held = false;
                await peer.Result(next);
                await NativeProgressProbe.AwaitOwned(work.DrainAsync());
                peer.AssertHealthy();
            }
            finally
            {
                release.TrySetResult(new { complete = true });
                if (held)
                    writer.Release();
                await StopOwnedProgressClient(client);
            }
        }

        [TestCase("force")]
        [TestCase("stop")]
        [TestCase("disconnect")]
        public async Task UnsettledCommand_BoundsControlAndPreventsReplacementMutation(string transition)
        {
            RequireOwnedProgressEditor();
            using var budget = new ControlObservationBudget("0.05");
            using var handlers = new ProgressHandlerScope();
            using var settings = NativeProgressProbe.EnableTools("batch_execute");
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            const string child = "__tcr12_owned_mutation";
            int calls = 0;
            handlers.Set(child, new MCPForUnity.Editor.Tools.HandlerInfo(child, null, async _ =>
                {
                    Interlocked.Increment(ref calls);
                    entered.TrySetResult(true);
                    return await release.Task;
                }));
            using var peer = new ProgressWirePeer();
            using var client = peer.CreateClient();
            Task<bool> restart = null;
            try
            {
                Assert.IsTrue(await client.StartAsync());
                await peer.Negotiate(false);
                string id = Guid.NewGuid().ToString("D");
                var command = new JObject { ["commands"] = new JArray(new JObject { ["tool"] = child }) };
                peer.Execute(id, "batch_execute", command, false);
                await NativeProgressProbe.AwaitOwned(entered.Task);
                var oldConnection = (CancellationTokenSource)GetField(client, "_connectionCts");
                var work = (ConnectionCommandWork)GetField(client, "_commandWork");
                if (transition == "disconnect")
                {
                    peer.DropConnection();
                    await AwaitControlCondition(() => client.State.Error?.Contains("execution_unsettled") == true);
                }
                else
                {
                    if (transition == "force")
                        client.ForceStop();
                    await NativeProgressProbe.AwaitOwned(client.StopAsync());
                    StringAssert.Contains("execution_unsettled", client.State.Error);
                    restart = client.StartAsync();
                    await NativeProgressProbe.AwaitOwned(restart);
                    Assert.IsFalse(await restart, "An observation deadline cannot authorize replacement execution.");
                }
                Assert.IsFalse(client.IsConnected);
                Assert.IsFalse(work.DrainAsync().IsCompleted, "The real child must remain owned after the response ends.");
                Assert.AreEqual(1, peer.RegisteredCount);
                Assert.AreEqual(1, calls);
                Assert.DoesNotThrow(
                    () =>
                    {
                        _ = oldConnection.Token;
                    },
                    "Active execution must retain its cancellation owner."
                );
                release.TrySetResult(new { complete = true });
                await NativeProgressProbe.AwaitOwned(work.DrainAsync());
                if (transition != "disconnect")
                {
                    await client.StopAsync();
                    Assert.IsTrue(await client.StartAsync());
                }
                await peer.WaitRegistered(2);
                await peer.Barrier();
                Assert.IsTrue(client.IsConnected);
                Assert.AreEqual(1, calls, "The old mutation must not be replayed after reconnection.");
                string nextId = Guid.NewGuid().ToString("D");
                peer.Execute(nextId, "batch_execute", command, false);
                await peer.Result(nextId);
                Assert.AreEqual(2, calls);
                Assert.IsFalse(peer.Remaining().Any(message => message.Value<string>("id") == id && message.Value<string>("type") == "command_result"));
                peer.AssertHealthy();
            }
            finally
            {
                release.TrySetResult(new { complete = true });
                if (restart != null)
                    await NativeProgressProbe.AwaitOwned(restart);
                await StopOwnedProgressClient(client);
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task FullQueueDistinguishesFreshResumeAdmissionFromExistingRequests(bool arbitration)
        {
            RequireOwnedProgressEditor();
            using var peer = new ProgressWirePeer();
            using var client = peer.CreateClient();
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                Assert.IsTrue(await client.StartAsync());
                await peer.Negotiate(false, resume: true, arbitration: arbitration);
                var work = (ConnectionCommandWork)GetField(client, "_commandWork");
                for (int i = 0; i < 32; i++)
                    Assert.IsNull(work.TryStart("hold-" + i, _ => release.Task));
                foreach (var action in new[] { "new", "status", "resume" })
                {
                    string id = Guid.NewGuid().ToString("D");
                    string invocation = Guid.NewGuid().ToString("N");
                    string nonce = Guid.NewGuid().ToString("N");
                    var resume = new JObject
                    {
                        ["version"] = 1,
                        ["action"] = action,
                        ["invocation_id"] = invocation,
                        ["editor_session_id"] = CommandResumeState.SessionId,
                        ["deadline_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 60000,
                    };
                    peer.Send(
                        new JObject
                        {
                            ["type"] = "execute",
                            ["id"] = id,
                            ["name"] = "manage_scene",
                            ["resume"] = resume,
                            ["arbitration"] = new JObject
                            {
                                ["version"] = 1,
                                ["request_nonce"] = nonce,
                                ["instance_generation"] = NativeCommandArbitrator.Shared.Generation,
                            },
                        }
                    );
                    var result = (await peer.Result(id))["result"];
                    Assert.AreEqual(invocation, (string)result.SelectToken("command_resume.invocation_id"));
                    Assert.AreEqual(action == "new" ? "unavailable" : "unknown", (string)result.SelectToken("command_resume.state"));
                    if (arbitration)
                    {
                        result = result["payload"];
                        Assert.AreEqual(nonce, (string)result.SelectToken("native_arbitration.request_nonce"));
                        Assert.AreEqual("not_started", (string)result.SelectToken("native_arbitration.disposition"));
                        Assert.AreEqual("command_queue_capacity", (string)result.SelectToken("native_arbitration.reason"));
                    }
                    Assert.AreEqual("command_queue_capacity", (string)result.SelectToken("payload.code"));
                    Assert.AreEqual(action == "new" ? "not_dispatched" : null, (string)result.SelectToken("payload.data.dispatch"));
                }
                release.TrySetResult(true);
                await NativeProgressProbe.AwaitOwned(work.DrainAsync());
                await peer.Barrier();
                peer.AssertHealthy();
            }
            finally
            {
                release.TrySetResult(true);
                await StopOwnedProgressClient(client);
            }
        }

        [Test]
        public async Task DelayedDeadlineTimerCannotSendLateSuccess()
        {
            RequireOwnedProgressEditor();
            using var handlers = new ProgressHandlerScope();
            using var peer = new ProgressWirePeer();
            using var client = peer.CreateClient();
            var release = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            const string name = "__owned_delayed_timer";
            handlers.Set(name, new MCPForUnity.Editor.Tools.HandlerInfo(name, null, _ =>
                {
                    started.TrySetResult(true);
                    return release.Task;
                }));
            try
            {
                Assert.IsTrue(await client.StartAsync());
                await peer.Negotiate(false);
                string id = Guid.NewGuid().ToString("D");
                peer.Execute(id, name, new JObject(), false);
                await NativeProgressProbe.AwaitOwned(started.Task);
                var work = (ConnectionCommandWork)GetField(client, "_commandWork");
                var cancellations =
                    (Dictionary<string, Func<Task>>)
                        typeof(ConnectionCommandWork).GetField("_cancellations", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(work);
                var request = cancellations[id].Target;
                // Simulate the elapsed deadline without waiting for its timer.
                request.GetType().GetField("deadlineAtMilliseconds", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(request, 0d);
                release.TrySetResult(new { complete = true });
                var reply = await peer.Result(id);
                StringAssert.Contains("timed out", (string)reply.SelectToken("result.error"));
                await NativeProgressProbe.AwaitOwned(work.DrainAsync());
                peer.AssertHealthy();
            }
            finally
            {
                release.TrySetResult(true);
                await StopOwnedProgressClient(client);
            }
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        public async Task DeadlineCallback_RetainsDrainAndSourceAfterActualHandlerSettlement(bool callbackFirst, bool direct)
        {
            RequireOwnedProgressEditor();
            using var handlers = new ProgressHandlerScope();
            using var settings = NativeProgressProbe.EnableTools("batch_execute");
            using var releaseCallback = new ManualResetEventSlim();
            var callbackEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseHandler = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            const string child = "__owned_deadline_settlement";
            handlers.Set(child, new MCPForUnity.Editor.Tools.HandlerInfo(child, null, _ =>
                {
                    entered.TrySetResult(true);
                    return releaseHandler.Task;
                }));
            using var peer = new ProgressWirePeer();
            using var client = peer.CreateClient();
            using var contenderPeer = new ProgressWirePeer();
            using var contenderClient = contenderPeer.CreateClient();
            CancellationTokenRegistration callback = default;
            var samples = new System.Collections.Concurrent.ConcurrentQueue<JObject>();
            try
            {
                Assert.IsTrue(await client.StartAsync());
                await peer.Negotiate(false);
                Assert.IsTrue(await contenderClient.StartAsync());
                await contenderPeer.Negotiate(false, arbitration: true);
                string id = Guid.NewGuid().ToString("D");
                peer.Send(
                    new JObject
                    {
                        ["type"] = "execute",
                        ["id"] = id,
                        ["name"] = direct ? child : "batch_execute",
                        ["params"] = direct ? new JObject() : new JObject { ["commands"] = new JArray(new JObject { ["tool"] = child }) },
                        ["timeout"] = 30,
                    }
                );
                await NativeProgressProbe.AwaitOwned(entered.Task);
                var work = (ConnectionCommandWork)GetField(client, "_commandWork");
                var cancellations =
                    (Dictionary<string, Func<Task>>)
                        typeof(ConnectionCommandWork).GetField("_cancellations", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(work);
                object request = cancellations[id].Target;
                var source = (CancellationTokenSource)request.GetType().GetField("Deadline").GetValue(request);
                request
                    .GetType()
                    .GetField("Timing")
                    .SetValue(request, new CommandPhaseTiming(() => 10, 1000, samples.Enqueue, CommandPhaseTiming.Transport.WebSocket));
                callback = source.Token.Register(() =>
                {
                    callbackEntered.TrySetResult(true);
                    releaseCallback.Wait();
                });
                // Arm the production timer only after the controlled callback is ready.
                var timer = (Timer)request.GetType().GetField("deadlineTimer", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(request);
                timer.Change(20, Timeout.Infinite);
                await NativeProgressProbe.AwaitOwned(callbackEntered.Task);
                if (callbackFirst)
                    releaseCallback.Set();
                else
                {
                    releaseHandler.TrySetResult(new { complete = true });
                    var interrupted = await peer.Result(id);
                    StringAssert.Contains("timed out", (string)interrupted.SelectToken("result.error"));
                }
                peer.Send(new JObject { ["type"] = "cancel", ["id"] = id });
                await peer.Barrier();
                Assert.IsTrue(client.IsConnected, "Deadline callbacks must not block receive-loop control.");
                Assert.IsFalse(work.DrainAsync().IsCompleted, "Both the handler and callback must settle before releasing ownership.");
                Assert.DoesNotThrow(() => _ = source.Token);
                await AssertContenderAdmissionAsync(true);
                await StdioBridgeLifecycleTests.AssertIndependentAdmissionAsync(true, TransportMode.Stdio);
                releaseCallback.Set();
                releaseHandler.TrySetResult(new { complete = true });
                await NativeProgressProbe.AwaitOwned(work.DrainAsync());
                Assert.Throws<ObjectDisposedException>(() => _ = source.Token);
                Assert.AreEqual("canceled", samples.Single().Value<string>("delivery"));
                Assert.IsNull(samples.Single()["send_ms"]);
                await AssertContenderAdmissionAsync(false);
                await StdioBridgeLifecycleTests.AssertIndependentAdmissionAsync(false, TransportMode.Stdio);
                peer.AssertHealthy();
                contenderPeer.AssertHealthy();
            }
            finally
            {
                releaseCallback.Set();
                releaseHandler.TrySetResult(new { complete = true });
                callback.Dispose();
                await StopOwnedProgressClient(contenderClient);
                await StopOwnedProgressClient(client);
            }

            async Task AssertContenderAdmissionAsync(bool blocked)
            {
                using var tools = NativeProgressProbe.EnableTools("batch_execute", "get_selection");
                foreach (string tool in new[] { "batch_execute", "get_selection", "ping" })
                {
                    string contenderId = Guid.NewGuid().ToString("D");
                    contenderPeer.Send(
                        new JObject
                        {
                            ["type"] = "execute",
                            ["id"] = contenderId,
                            ["name"] = tool,
                            ["params"] = tool == "batch_execute" ? new JObject { ["commands"] = new JArray() } : new JObject(),
                            ["arbitration"] = new JObject
                            {
                                ["version"] = 1,
                                ["request_nonce"] = Guid.NewGuid().ToString("N"),
                                ["instance_generation"] = NativeCommandArbitrator.Shared.Generation,
                            },
                        }
                    );
                    var proof = (await contenderPeer.Result(contenderId))["result"]?["native_arbitration"];
                    Assert.AreEqual(blocked && tool != "ping" ? "not_started" : "started", (string)proof?["disposition"], tool);
                    if (blocked && tool != "ping")
                        Assert.AreEqual("operation_busy", (string)proof?["reason"], tool);
                }
            }
        }

        [TestCase("force")]
        [TestCase("disconnect")]
        [TestCase("wire")]
        [TestCase("wire_throw")]
        public async Task HeldCancellationCallback_RetainsOwnershipWithoutBlockingControl(string transition)
        {
            RequireOwnedProgressEditor();
            using var budget = new ControlObservationBudget("0.05");
            using var handlers = new ProgressHandlerScope();
            using var settings = NativeProgressProbe.EnableTools("batch_execute");
            using var releaseCallback = new ManualResetEventSlim();
            var callbackEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            const string child = "__tcr12_held_cancel_callback";
            int calls = 0;
            handlers.Set(child, MCPForUnity.Editor.Tools.HandlerInfo.Cooperative(child, async (_, token) =>
                {
                    Interlocked.Increment(ref calls);
                    using var registration = token.Register(() =>
                    {
                        callbackEntered.TrySetResult(true);
                        releaseCallback.Wait();
                        if (transition == "wire_throw")
                            throw new InvalidOperationException("test cancellation callback failure");
                    });
                    entered.TrySetResult(true);
                    return await release.Task;
                }));
            using var peer = new ProgressWirePeer();
            using var client = peer.CreateClient();
            Task force = Task.CompletedTask;
            try
            {
                Assert.IsTrue(await client.StartAsync());
                await peer.Negotiate(false);
                string id = Guid.NewGuid().ToString("D");
                var command = new JObject { ["commands"] = new JArray(new JObject { ["tool"] = child }) };
                peer.Execute(id, "batch_execute", command, false);
                await NativeProgressProbe.AwaitOwned(entered.Task);
                var oldConnection = (CancellationTokenSource)GetField(client, "_connectionCts");
                var oldSocket = (ClientWebSocket)GetField(client, "_socket");
                var work = (ConnectionCommandWork)GetField(client, "_commandWork");
                if (transition == "force")
                    force = Task.Run(() => client.ForceStop());
                else if (transition.StartsWith("wire", StringComparison.Ordinal))
                    peer.Send(new JObject { ["type"] = "cancel", ["id"] = id });
                else
                    peer.DropConnection();
                await NativeProgressProbe.AwaitOwned(callbackEntered.Task);
                if (transition == "force")
                {
                    await NativeProgressProbe.AwaitOwned(force);
                    Assert.AreNotEqual(WebSocketState.Open, oldSocket.State, "Abort must not wait for user callbacks.");
                    await NativeProgressProbe.AwaitOwned(client.StopAsync());
                }
                else if (transition == "disconnect")
                    await AwaitControlCondition(() => client.State.Error?.Contains("execution_unsettled") == true);
                else
                {
                    await peer.Barrier();
                    Assert.IsTrue(client.IsConnected, "A held wire-cancel callback cannot block ping or close the receive loop.");
                    Assert.IsNull(client.State.Error);
                }
                if (!transition.StartsWith("wire", StringComparison.Ordinal))
                    StringAssert.Contains("execution_unsettled", client.State.Error);
                Assert.IsFalse(work.DrainAsync().IsCompleted);
                Assert.DoesNotThrow(() =>
                {
                    _ = oldConnection.Token;
                });
                if (transition == "force")
                    Assert.IsFalse(await client.StartAsync());
                Assert.AreEqual(1, peer.RegisteredCount);
                Assert.AreEqual(1, calls);
                releaseCallback.Set();
                release.TrySetResult(new { complete = true });
                await NativeProgressProbe.AwaitOwned(work.DrainAsync());
                if (transition == "force")
                {
                    await client.StopAsync();
                    Assert.IsTrue(await client.StartAsync());
                }
                if (!transition.StartsWith("wire", StringComparison.Ordinal))
                    await peer.WaitRegistered(2);
                await peer.Barrier();
                Assert.IsTrue(client.IsConnected);
                Assert.AreEqual(1, calls, "An uncertain mutation cannot be replayed.");
                string next = Guid.NewGuid().ToString("D");
                peer.Execute(next, "batch_execute", command, false);
                await peer.Result(next);
                Assert.AreEqual(2, calls);
                peer.AssertHealthy();
            }
            finally
            {
                releaseCallback.Set();
                release.TrySetResult(new { complete = true });
                await NativeProgressProbe.AwaitOwned(force);
                await StopOwnedProgressClient(client);
            }
        }

        [TestCase("force")]
        [TestCase("stop")]
        [TestCase("reconnect")]
        public async Task RetiredConnectionAdmission_PreventsQueuedHandlerStartAndPreservesReplacement(string transition)
        {
            RequireOwnedProgressEditor();
            using var fixture = new QueuedAdmissionFixture();
            using var release = new ManualResetEventSlim();
            using var entered = new ManualResetEventSlim();
            using var callback = fixture.Connection.Token.Register(() =>
            {
                entered.Set();
                release.Wait();
            });
            using var replacementConnection = new CancellationTokenSource();
            using var replacementLifecycle = new CancellationTokenSource();
            using var replacementAdmission = QueuedAdmissionFixture.NewAdmission();
            try
            {
                if (transition == "force")
                    fixture.Client.ForceStop();
                else if (transition == "stop")
                    _ = fixture.Client.StopAsync();
                else
                    await fixture.Invoke("HandleSocketClosureAsync", "owned admission test", fixture.Connection.Token);
                Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5)), "The controlled cancellation worker must enter before the dispatcher is pumped.");
                Assert.IsTrue(fixture.Connection.IsCancellationRequested);
                // The fake connection has no endpoint to reconnect to. Cancel its old
                // lifecycle while its captured drain is still held by the callback.
                fixture.Lifecycle.Cancel();
                fixture.Pump();
                Assert.AreEqual(0, fixture.Calls, "A retired connection cannot admit work while linked deadline cancellation is delayed.");

                var replacementWork = new ConnectionCommandWork(replacementConnection.Token);
                SetField(fixture.Client, "_connectionCts", replacementConnection);
                SetField(fixture.Client, "_lifecycleCts", replacementLifecycle);
                SetField(fixture.Client, "_commandAdmission", replacementAdmission);
                SetField(fixture.Client, "_commandWork", replacementWork);
                release.Set();
                await NativeProgressProbe.AwaitOwned(fixture.Work.DrainAsync());
                await AwaitControlCondition(() => QueuedAdmissionFixture.IsDisposed(fixture.Admission));
                Assert.AreSame(replacementAdmission, GetField(fixture.Client, "_commandAdmission"));
                Assert.AreSame(replacementConnection, GetField(fixture.Client, "_connectionCts"));
                Assert.AreSame(replacementWork, GetField(fixture.Client, "_commandWork"));
                Assert.IsFalse(QueuedAdmissionFixture.Token(replacementAdmission).IsCancellationRequested);
                Assert.IsFalse(replacementConnection.IsCancellationRequested);
                Assert.AreEqual(0, fixture.Calls);
            }
            finally
            {
                release.Set();
                fixture.Pump();
                fixture.Client.ForceStop();
                await NativeProgressProbe.AwaitOwned(fixture.Client.StopAsync());
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task RetiredRequestAdmission_PreventsQueuedHandlerStartBeforeDeadlineCancellation(bool timerLag)
        {
            RequireOwnedProgressEditor();
            using var fixture = new QueuedAdmissionFixture();
            try
            {
                // This fixture has no socket. Disable its unused reconnect lifecycle;
                // the independent connection and request deadline stay live below.
                fixture.Lifecycle.Cancel();
                Assert.IsFalse(fixture.Connection.IsCancellationRequested);
                // Pause the callback worker at the existing marker/deadline boundary. The
                // marker must fence a request already inserted into the dispatcher.
                var callbacks =
                    (Dictionary<string, Func<Task>>)
                        typeof(ConnectionCommandWork).GetField("_cancellations", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(fixture.Work);
                object request = callbacks[QueuedAdmissionFixture.Id].Target;
                object marker = request.GetType().GetField("cancellation", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(request);
                if (timerLag)
                    request.GetType().GetField("deadlineAtMilliseconds", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(request, 0d);
                else
                    marker.GetType().GetMethod("Retire", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(marker, null);
                var deadline = (CancellationTokenSource)request.GetType().GetField("Deadline").GetValue(request);
                Assert.IsFalse(deadline.IsCancellationRequested);
                fixture.Pump();
                await NativeProgressProbe.AwaitOwned(fixture.Work.DrainAsync());
                Assert.AreEqual(0, fixture.Calls, "A request marker must be observed even before the asynchronous deadline callback worker runs.");
            }
            finally
            {
                fixture.Pump();
                fixture.Client.ForceStop();
                await NativeProgressProbe.AwaitOwned(fixture.Client.StopAsync());
            }
        }

        [Test]
        public async Task QueuedRequestCancellation_RetiresAdmissionBeforeReturningItsWorker()
        {
            Type requestType = typeof(WebSocketTransportClient).GetNestedType("QueuedCommand", BindingFlags.NonPublic);
            object request = Activator.CreateInstance(requestType, true);
            using var deadline = new CancellationTokenSource();
            requestType.GetField("Deadline").SetValue(request, deadline);
            try
            {
                Task cancellation = (Task)requestType.GetMethod("CancelAsync").Invoke(request, null);
                Assert.IsTrue((bool)requestType.GetProperty("CancelRequested").GetValue(request));
                Assert.IsTrue(((CancellationToken)requestType.GetProperty("RequestCancellation").GetValue(request)).IsCancellationRequested);
                await NativeProgressProbe.AwaitOwned(cancellation);
            }
            finally
            {
                ((IDisposable)request).Dispose();
            }
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        public async Task HeldEditorAllowsControlAndExpiresOrCancelsResumeAdmission(bool cancel, bool shorterResume)
        {
            RequireOwnedProgressEditor();
            using var peer = new ProgressWirePeer();
            using var client = peer.CreateClient();
            using var handlers = new ProgressHandlerScope();
            const string name = "__held_resume_admission";
            int calls = 0;
            handlers.Set(name, new MCPForUnity.Editor.Tools.HandlerInfo(name, _ => ++calls, null));
            string id = Guid.NewGuid().ToString("D");
            var resume = new JObject
            {
                ["version"] = 1,
                ["invocation_id"] = Guid.NewGuid().ToString("N"),
                ["editor_session_id"] = CommandResumeState.SessionId,
                ["deadline_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 60000,
                ["action"] = "new",
            };
            try
            {
                Assert.IsTrue(await client.StartAsync());
                await peer.Negotiate(false, resume: true);
                var samples = new System.Collections.Concurrent.ConcurrentQueue<JObject>();
                var work = (ConnectionCommandWork)GetField(client, "_commandWork");
                // Hold the real Editor main thread until both control and command response arrive.
                Task wire = Task.Run(async () =>
                {
                    if (shorterResume)
                        resume["deadline_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1000;
                    peer.Send(
                        new JObject
                        {
                            ["type"] = "execute",
                            ["id"] = id,
                            ["name"] = name,
                            ["timeout"] =
                                shorterResume ? 300
                                : cancel ? 30
                                : 1,
                            ["resume"] = resume,
                        }
                    );
                    if (cancel)
                    {
                        await peer.Barrier();
                        var cancellations =
                            (Dictionary<string, Func<Task>>)
                                typeof(ConnectionCommandWork).GetField("_cancellations", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(work);
                        object request = cancellations[id].Target;
                        request
                            .GetType()
                            .GetField("Timing")
                            .SetValue(request, new CommandPhaseTiming(() => 10, 1000, samples.Enqueue, CommandPhaseTiming.Transport.WebSocket));
                        peer.Send(new JObject { ["type"] = "cancel", ["id"] = id });
                    }
                    await peer.Barrier();
                    var reply = await peer.Result(id);
                    Assert.AreEqual("unknown", (string)reply.SelectToken("result.command_resume.state"));
                    string error = (string)reply.SelectToken("result.payload.error");
                    StringAssert.Contains(cancel ? "canceled" : "timed out", error);
                    if (shorterResume)
                    {
                        StringAssert.IsMatch(@"timed out after \d{1,4} ms\b", error);
                        StringAssert.Contains("outcome is unknown", error);
                    }
                });
                Assert.IsTrue(wire.Wait(TimeSpan.FromSeconds(5)), "Receive and deadline must progress without an Editor frame.");
                string barrier = Guid.NewGuid().ToString("D");
                peer.Execute(barrier, "ping", new JObject(), false);
                await peer.Result(barrier);
                Assert.AreEqual(0, calls);
                if (cancel)
                {
                    await NativeProgressProbe.AwaitOwned(work.DrainAsync());
                    var sample = samples.Single();
                    Assert.AreEqual("canceled", sample.Value<string>("delivery"));
                    Assert.IsNull(sample["send_ms"]);
                }
                resume["action"] = "status";
                Assert.AreEqual(shorterResume ? "expired" : "unknown", CommandResumeState.Journal.Admit(resume, name, new JObject()).State);
            }
            finally
            {
                await StopOwnedProgressClient(client);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task HealthRequiresCurrentRegistrationAndInboundEvidence(bool negotiated)
        {
            RequireOwnedProgressEditor();
            using var peer = new ProgressWirePeer(acknowledge: false);
            using var client = peer.CreateClient();
            try
            {
                Task<bool> start = client.StartAsync();
                var register = await peer.Message(message => message.Value<string>("type") == "register");
                CollectionAssert.Contains(register["capabilities"].Values<string>().ToArray(), WebSocketTransportClient.HeartbeatCapability);
                Assert.IsFalse(start.IsCompleted);
                Assert.IsFalse(client.IsConnected);
                Assert.IsFalse(client.State.IsConnected);
                Assert.IsFalse(await client.VerifyAsync());
                peer.Send(
                    new JObject
                    {
                        ["type"] = "registered",
                        ["session_id"] = "owned-heartbeat",
                        ["capabilities"] = negotiated ? new JArray(WebSocketTransportClient.HeartbeatCapability) : new JArray(),
                    }
                );
                Assert.IsTrue(await start);

                Task<bool> verification = client.VerifyAsync();
                Assert.IsFalse(verification.IsCompleted);
                if (!negotiated)
                {
                    await peer.Barrier();
                    Assert.IsTrue(await verification, "The legacy server's ping and this generation's reply verify the connection.");
                    return;
                }
                var ping = await peer.Message(message => message.Value<string>("type") == "ping");
                string challenge = (string)ping["challenge"];
                Assert.IsTrue(CommandResumeJournal.IsIdentity(challenge));
                peer.Send(new JObject { ["type"] = "pong", ["challenge"] = new string('z', 32) });
                var serverChallenge = Guid.NewGuid().ToString("N");
                peer.Send(new JObject { ["type"] = "ping", ["challenge"] = serverChallenge });
                var pong = await peer.Message(message => message.Value<string>("type") == "pong" && (string)message["challenge"] == serverChallenge);
                Assert.AreEqual("owned-heartbeat", (string)pong["session_id"]);
                Assert.IsFalse(verification.IsCompleted, "The other direction's valid challenge cannot answer our probe.");
                peer.Send(new JObject { ["type"] = "pong", ["challenge"] = challenge });
                Assert.IsTrue(await verification);
                Task<bool> dropped = client.VerifyAsync();
                await peer.Message(message => message.Value<string>("type") == "ping" && (string)message["challenge"] != challenge);
                peer.Send(new JObject { ["type"] = "pong", ["challenge"] = challenge });
                Assert.IsFalse(await dropped, "An outbound-only probe and a stale pong cannot establish health.");
            }
            finally
            {
                await StopOwnedProgressClient(client);
            }
        }

#if UNITY_7000_0_OR_NEWER
        [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
        private sealed class QueuedAdmissionFixture : IDisposable
        {
            internal const string Id = "owned-queued-admission";
            private const BindingFlags StaticPrivate = BindingFlags.Static | BindingFlags.NonPublic;
            private const BindingFlags InstancePrivate = BindingFlags.Instance | BindingFlags.NonPublic;
            private static readonly Type AdmissionType = typeof(WebSocketTransportClient).GetNestedType("CommandAdmission", BindingFlags.NonPublic);
            private readonly FieldInfo processing = typeof(TransportCommandDispatcher).GetField("_processingFlag", StaticPrivate);
            private readonly int previousProcessing;
            private readonly ProgressHandlerScope handlers = new ProgressHandlerScope();
            internal readonly WebSocketTransportClient Client = new WebSocketTransportClient();
            internal readonly CancellationTokenSource Connection = new CancellationTokenSource();
            internal readonly CancellationTokenSource Lifecycle = new CancellationTokenSource();
            internal readonly IDisposable Admission = NewAdmission();
            internal readonly ConnectionCommandWork Work;
            internal int Calls;

            internal QueuedAdmissionFixture()
            {
                const string name = "__focus_reload_queued_admission";
                Work = new ConnectionCommandWork(Connection.Token);
                SetField(Client, "_connectionCts", Connection);
                SetField(Client, "_lifecycleCts", Lifecycle);
                SetField(Client, "_commandAdmission", Admission);
                SetField(Client, "_commandWork", Work);
                previousProcessing = (int)processing.GetValue(null);
                processing.SetValue(null, 1);
                handlers.Set(
                    name,
                    new MCPForUnity.Editor.Tools.HandlerInfo(
                        name,
                        _ =>
                        {
                            Calls++;
                            return new { complete = true };
                        },
                        null
                    )
                );
                Invoke(
                        "HandleExecuteAsync",
                        new JObject
                        {
                            ["id"] = Id,
                            ["name"] = name,
                            ["timeout"] = 30,
                        },
                        Connection.Token
                    )
                    .GetAwaiter()
                    .GetResult();
            }

            internal static IDisposable NewAdmission() => (IDisposable)Activator.CreateInstance(AdmissionType, true);

            internal static CancellationToken Token(object admission) =>
                (CancellationToken)AdmissionType.GetProperty("Token", InstancePrivate).GetValue(admission);

            internal static bool IsDisposed(object admission) => AdmissionType.GetField("source", InstancePrivate).GetValue(admission) == null;

            internal Task Invoke(string method, params object[] arguments) =>
                (Task)typeof(WebSocketTransportClient).GetMethod(method, InstancePrivate).Invoke(Client, arguments);

            internal void Pump()
            {
                processing.SetValue(null, 0);
                typeof(TransportCommandDispatcher).GetMethod("ProcessQueue", StaticPrivate).Invoke(null, null);
            }

            public void Dispose()
            {
                processing.SetValue(null, previousProcessing);
                handlers.Dispose();
                Client.Dispose();
                Admission.Dispose();
                Connection.Dispose();
                Lifecycle.Dispose();
            }
        }

        [Test]
        public async Task ForceStop_BeforeCommandAdmission_RetainsHeldCancellationCallback()
        {
            using var budget = new ControlObservationBudget("0.05");
            using var client = new WebSocketTransportClient();
            using var lifecycle = new CancellationTokenSource();
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = lifecycle.Token.Register(() =>
            {
                entered.TrySetResult(true);
                release.Wait();
            });
            SetField(client, "_lifecycleCts", lifecycle);
            Task force = Task.Run(() => client.ForceStop());
            try
            {
                await NativeProgressProbe.AwaitOwned(entered.Task);
                await NativeProgressProbe.AwaitOwned(force);
                Task settlement = (Task)GetField(client, "_forcedCommandSettlement");
                Assert.IsFalse(settlement.IsCompleted, "Callbacks retain ownership even before a command queue exists.");
                await client.StopAsync();
                StringAssert.Contains("execution_unsettled", client.State.Error);
                Assert.DoesNotThrow(() =>
                {
                    _ = lifecycle.Token;
                });
                release.Set();
                await NativeProgressProbe.AwaitOwned(settlement);
                await client.StopAsync();
                Assert.IsNull(client.State.Error);
            }
            finally
            {
                release.Set();
                await NativeProgressProbe.AwaitOwned(force);
                await client.StopAsync();
            }
        }

        [Test]
        public async Task RepeatedStop_RetainsOneActualDrainUntilPendingLoopFinishes()
        {
            using var budget = new ControlObservationBudget("0.05");
            using var client = new WebSocketTransportClient();
            using var lifecycle = new CancellationTokenSource();
            var receive = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            SetField(client, "_lifecycleCts", lifecycle);
            SetField(client, "_receiveTask", receive.Task);
            try
            {
                await NativeProgressProbe.AwaitOwned(client.StopAsync());
                StringAssert.Contains("execution_unsettled", client.State.Error);
                var settlement = (Task)GetField(client, "_stopSettlement");
                Assert.IsFalse(settlement.IsCompleted);
                await NativeProgressProbe.AwaitOwned(client.StopAsync());
                Assert.AreSame(settlement, GetField(client, "_stopSettlement"));
                receive.TrySetResult(true);
                await NativeProgressProbe.AwaitOwned(settlement);
                await client.StopAsync();
                Assert.IsNull(client.State.Error);
            }
            finally
            {
                receive.TrySetResult(true);
                await client.StopAsync();
            }
        }

        [Test]
        public async Task SilentClosePeer_AbortsHandshakeAndReleasesOwnedSocket()
        {
            RequireOwnedProgressEditor();
            using var budget = new ControlObservationBudget("0.05");
            using var peer = new ProgressWirePeer();
            using var socket = await peer.ConnectBare();
            using var client = new WebSocketTransportClient();
            using var lifecycle = new CancellationTokenSource();
            SetField(client, "_lifecycleCts", lifecycle);
            SetField(client, "_socket", socket);
            try
            {
                await NativeProgressProbe.AwaitOwned(client.StopAsync());
                await AwaitControlCondition(() => GetField(client, "_socket") == null);
                Assert.That(socket.State, Is.Not.EqualTo(WebSocketState.Open).And.Not.EqualTo(WebSocketState.CloseSent));
                Assert.IsNull(GetField(client, "_lifecycleCts"));
            }
            finally
            {
                client.ForceStop();
            }
        }

        private static async Task AwaitControlCondition(Func<bool> predicate)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!predicate())
            {
                Assert.Less(clock.Elapsed.TotalSeconds, 10, "Owned control observation watchdog expired.");
                await Task.Delay(10);
            }
        }

        private sealed class ControlObservationBudget : IDisposable
        {
            private const string Key = "UNITY_MCP_WEBSOCKET_CONTROL_TIMEOUT_SECONDS";
            private readonly string previous = Environment.GetEnvironmentVariable(Key);

            internal ControlObservationBudget(string value) => Environment.SetEnvironmentVariable(Key, value);

            public void Dispose() => Environment.SetEnvironmentVariable(Key, previous);
        }

        private sealed class CountedCancellation : CancellationTokenSource
        {
            internal int Disposals;

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    Interlocked.Increment(ref Disposals);
                base.Dispose(disposing);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void OverlappingShutdownReleasesEachSourceOnce(bool reconnect)
        {
            using var client = new WebSocketTransportClient();
            var lifecycle = new CountedCancellation();
            var connection = new CountedCancellation();
            var receive = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            SetField(client, "_lifecycleCts", lifecycle);
            SetField(client, "_connectionCts", connection);
            SetField(client, "_receiveTask", receive.Task);
            Task drain = Task.CompletedTask;
            if (reconnect)
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var loops = typeof(WebSocketTransportClient).GetMethod("CaptureConnectionLoops", flags).Invoke(client, null);
                drain = (Task)typeof(WebSocketTransportClient).GetMethod("StopCapturedConnectionLoopsAsync", flags).Invoke(client, new[] { loops });
            }

            Task stop = client.StopAsync();
            bool pending = !stop.IsCompleted;
            client.ForceStop();
            Task forced = (Task)GetField(client, "_forcedCommandSettlement");
            receive.SetResult(true);
            Assert.IsTrue(pending);
            Assert.IsTrue(Task.WhenAll(stop, forced, drain).Wait(TimeSpan.FromSeconds(5)));
            Assert.IsFalse(client.IsConnected);
            CollectionAssert.AreEqual(new[] { 1, 1 }, new[] { lifecycle.Disposals, connection.Disposals });
        }

        [Test]
        public void StopAsync_ForceStopWhileReceivePending_CompletesWithoutFault()
        {
            using var client = new WebSocketTransportClient();
            using var lifecycle = new CancellationTokenSource();
            var receive = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            SetField(client, "_lifecycleCts", lifecycle);
            SetField(client, "_receiveTask", receive.Task);
            Task stop = client.StopAsync();
            Assert.IsFalse(stop.IsCompleted, "Shutdown should wait for the pending receive loop.");
            client.ForceStop();
            receive.SetResult(true);

            Assert.IsTrue(SpinWait.SpinUntil(() => stop.IsCompleted, TimeSpan.FromSeconds(5)));
            Assert.IsFalse(stop.IsFaulted, stop.Exception?.GetBaseException().Message);
            Assert.IsFalse(client.IsConnected);
        }

        [Test]
        public void StopAsync_NewLifecycleWhileOldReceivePending_PreservesNewSession()
        {
            using var client = new WebSocketTransportClient();
            using var oldLifecycle = new CancellationTokenSource();
            using var newLifecycle = new CancellationTokenSource();
            using var oldConnection = new CancellationTokenSource();
            using var newConnection = new CancellationTokenSource();
            using var newSocket = new ClientWebSocket();
            var oldReceive = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var newReceive = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var newKeepAlive = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            SetField(client, "_lifecycleCts", oldLifecycle);
            SetField(client, "_connectionCts", oldConnection);
            SetField(client, "_receiveTask", oldReceive.Task);
            Task stop = client.StopAsync();
            SetField(client, "_lifecycleCts", newLifecycle);
            SetField(client, "_connectionCts", newConnection);
            SetField(client, "_receiveTask", newReceive.Task);
            SetField(client, "_keepAliveTask", newKeepAlive.Task);
            SetField(client, "_socket", newSocket);
            SetField(client, "_isConnected", true);
            SetField(client, "_state", TransportState.Connected("websocket", sessionId: "new-session"));
            try
            {
                oldReceive.SetResult(true);
                Assert.IsTrue(
                    SpinWait.SpinUntil(() => stop.IsCompleted, TimeSpan.FromSeconds(5)),
                    "Old shutdown must not wait for loops from a replacement session."
                );
                Assert.IsFalse(stop.IsFaulted, stop.Exception?.GetBaseException().Message);
                Assert.AreSame(newLifecycle, GetField(client, "_lifecycleCts"));
                Assert.AreSame(newConnection, GetField(client, "_connectionCts"));
                Assert.AreSame(newReceive.Task, GetField(client, "_receiveTask"));
                Assert.AreSame(newKeepAlive.Task, GetField(client, "_keepAliveTask"));
                Assert.AreSame(newSocket, GetField(client, "_socket"));
                Assert.IsFalse(newLifecycle.IsCancellationRequested);
                Assert.IsFalse(newConnection.IsCancellationRequested);
                Assert.IsTrue(client.IsConnected);
                Assert.AreEqual("new-session", client.State.SessionId);
            }
            finally
            {
                newReceive.TrySetResult(true);
                newKeepAlive.TrySetResult(true);
                SpinWait.SpinUntil(() => stop.IsCompleted, TimeSpan.FromSeconds(5));
                client.ForceStop();
            }
        }

        private static void SetField(WebSocketTransportClient client, string name, object value) =>
            typeof(WebSocketTransportClient).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(client, value);

        private static object GetField(WebSocketTransportClient client, string name) =>
            typeof(WebSocketTransportClient).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(client);

        [Test]
        public void BuildConnectionCandidateUris_NullEndpoint_ReturnsEmptyList()
        {
            // Act
            List<Uri> candidates = InvokeBuildConnectionCandidateUris(null);

            // Assert
            Assert.IsNotNull(candidates);
            Assert.AreEqual(0, candidates.Count);
        }

        [Test]
        public void BuildConnectionCandidateUris_NonLocalhost_ReturnsOriginalOnly()
        {
            // Arrange
            var endpoint = new Uri("ws://127.0.0.1:8080/hub/plugin");

            // Act
            List<Uri> candidates = InvokeBuildConnectionCandidateUris(endpoint);

            // Assert
            Assert.AreEqual(1, candidates.Count);
            Assert.AreEqual(endpoint, candidates[0]);
        }

        [Test]
        public void BuildConnectionCandidateUris_Localhost_AddsIPv4AndIPv6Fallbacks()
        {
            // Arrange
            var endpoint = new Uri("ws://localhost:8080/hub/plugin");

            // Act
            List<Uri> candidates = InvokeBuildConnectionCandidateUris(endpoint);

            // Assert
            Assert.AreEqual(3, candidates.Count);
            CollectionAssert.AreEqual(new[] { "localhost", "127.0.0.1", "::1" }, candidates.Select(uri => NormalizeHostForComparison(uri.Host)).ToArray());

            int uniqueCount = candidates.Select(uri => uri.AbsoluteUri).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            Assert.AreEqual(candidates.Count, uniqueCount, "Fallback list should not contain duplicate endpoints.");
        }

        [Test]
        public void BuildConnectionCandidateUris_LocalhostFallbacks_PreserveSchemePortPathAndQuery()
        {
            // Arrange
            var endpoint = new Uri("wss://localhost:9443/custom/path?mode=test");

            // Act
            List<Uri> candidates = InvokeBuildConnectionCandidateUris(endpoint);

            // Assert
            Assert.AreEqual(3, candidates.Count);
            foreach (Uri candidate in candidates)
            {
                Assert.AreEqual("wss", candidate.Scheme);
                Assert.AreEqual(9443, candidate.Port);
                Assert.AreEqual("/custom/path", candidate.AbsolutePath);
                Assert.AreEqual("?mode=test", candidate.Query);
            }
        }

        private static List<Uri> InvokeBuildConnectionCandidateUris(Uri endpoint)
        {
            if (BuildConnectionCandidateUrisMethod == null)
            {
                Assert.Fail(BuildMissingMethodDiagnostic());
            }
            var result = BuildConnectionCandidateUrisMethod.Invoke(null, new object[] { endpoint });
            Assert.IsNotNull(result);
            Assert.IsInstanceOf<List<Uri>>(result);
            return (List<Uri>)result;
        }

        private static MethodInfo ResolveCandidateBuilderMethod()
        {
            MethodInfo direct = GetCandidateBuilderMethod(typeof(WebSocketTransportClient));
            if (direct != null)
            {
                return direct;
            }

            foreach (Assembly assembly in UnityAssembliesCompat.GetLoadedAssemblies())
            {
                Type candidateType = assembly.GetType(WebSocketTransportClientTypeName);
                if (candidateType == null)
                {
                    continue;
                }

                MethodInfo method = GetCandidateBuilderMethod(candidateType);
                if (method != null)
                {
                    return method;
                }
            }

            return null;
        }

        private static MethodInfo GetCandidateBuilderMethod(Type type)
        {
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;
            MethodInfo direct = type.GetMethod(CandidateBuilderMethodName, flags, binder: null, types: new[] { typeof(Uri) }, modifiers: null);
            if (direct != null)
            {
                return direct;
            }

            // Fallback for environments where signature binding can differ between loaded copies.
            return type.GetMethods(flags)
                .FirstOrDefault(method =>
                {
                    if (!string.Equals(method.Name, CandidateBuilderMethodName, StringComparison.Ordinal))
                    {
                        return false;
                    }

                    ParameterInfo[] parameters = method.GetParameters();
                    return parameters.Length == 1 && parameters[0].ParameterType == typeof(Uri);
                });
        }

        private static string BuildMissingMethodDiagnostic()
        {
            var sb = new StringBuilder();
            sb.Append("Expected private candidate builder method to exist. Searched loaded assemblies for ")
                .Append(WebSocketTransportClientTypeName)
                .Append('.')
                .Append(CandidateBuilderMethodName)
                .Append(". Loaded candidate types:");

            foreach (Assembly assembly in UnityAssembliesCompat.GetLoadedAssemblies())
            {
                Type candidateType = assembly.GetType(WebSocketTransportClientTypeName);
                if (candidateType == null)
                {
                    continue;
                }

                string path = UnityAssembliesCompat.GetAssemblyPath(assembly);
                sb.Append("\n- ").Append(assembly.FullName).Append(" @ ").Append(string.IsNullOrEmpty(path) ? "<dynamic>" : path);
            }

            return sb.ToString();
        }

        [Test]
        public async Task CommandProgress_NegotiatedBatchReportsBeforeGatedSecondAndKeepsFifo()
        {
            RequireOwnedProgressEditor();
            const string first = "__core06_ws_first",
                second = "__core06_ws_second",
                queued = "__core06_ws_queued";
            using var handlers = new ProgressHandlerScope();
            using var settings = NativeProgressProbe.EnableTools("batch_execute");
            var gate = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int firstCalls = 0,
                secondCalls = 0,
                queuedCalls = 0;
            handlers.Set(
                first,
                new MCPForUnity.Editor.Tools.HandlerInfo(
                    first,
                    _ =>
                    {
                        firstCalls++;
                        return new { done = true };
                    },
                    null
                )
            );
            handlers.Set(second, new MCPForUnity.Editor.Tools.HandlerInfo(second, null, async _ =>
                {
                    secondCalls++;
                    entered.TrySetResult(true);
                    return await gate.Task.ConfigureAwait(true);
                }));
            handlers.Set(
                queued,
                new MCPForUnity.Editor.Tools.HandlerInfo(
                    queued,
                    _ =>
                    {
                        queuedCalls++;
                        return new { done = true };
                    },
                    null
                )
            );
            using var peer = new ProgressWirePeer();
            using var client = peer.CreateClient();
            string id = Guid.NewGuid().ToString("D"),
                queuedId = Guid.NewGuid().ToString("D");
            try
            {
                Assert.IsTrue(await client.StartAsync());
                JObject registration = await peer.Negotiate(true);
                peer.Execute(
                    id,
                    "batch_execute",
                    new JObject { ["commands"] = new JArray(new JObject { ["tool"] = first }, new JObject { ["tool"] = second }) },
                    true
                );
                await NativeProgressProbe.AwaitOwned(entered.Task);
                peer.Execute(queuedId, queued, new JObject(), false);
                var update = await peer.Message(message =>
                    message.Value<string>("id") == id
                    && (message.Value<string>("type") == "command_progress" || message.Value<string>("type") == "command_result")
                );
                Assert.AreEqual("command_progress", update.Value<string>("type"), "The real settled1/2 frame must precede the held final result.");
                CollectionAssert.AreEquivalent(new[] { "type", "id", "completed", "total", "stage" }, update.Properties().Select(property => property.Name));
                Assert.AreEqual(id, update.Value<string>("id"));
                Assert.AreEqual(1, update.Value<int>("completed"));
                Assert.AreEqual(2, update.Value<int>("total"));
                Assert.AreEqual("batch_items", update.Value<string>("stage"));
                Assert.LessOrEqual(Encoding.UTF8.GetByteCount(update.ToString(Newtonsoft.Json.Formatting.None)), 512);
                Assert.AreEqual(1, firstCalls);
                Assert.AreEqual(1, secondCalls);
                Assert.AreEqual(0, queuedCalls, "Progress does not split the admitted batch or release its FIFO owner.");
                // The timer has not run, but the elapsed clock can already rule
                // out another optional frame. Restore the clock for the FIFO control.
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var work = (ConnectionCommandWork)GetField(client, "_commandWork");
                var callbacks = (Dictionary<string, Func<Task>>)typeof(ConnectionCommandWork).GetField("_cancellations", flags).GetValue(work);
                var request = callbacks[id].Target;
                var field = request.GetType().GetField("deadlineAtMilliseconds", flags);
                var saved = field.GetValue(request);
                var owner = ((CancellationTokenSource)GetField(client, "_connectionCts")).Token;
                var isCurrent = client.GetType().GetMethod("IsCurrentProgressOwner", flags);
                Assert.IsTrue((bool)isCurrent.Invoke(client, new object[] { request, owner }));
                try
                {
                    field.SetValue(request, 0d);
                    Assert.IsFalse((bool)isCurrent.Invoke(client, new object[] { request, owner }));
                    var optional =
                        (Task<bool>)
                            client
                                .GetType()
                                .GetMethod("TrySendCommandProgressAsync", flags)
                                .Invoke(
                                    client,
                                    new object[] { request, new CommandProgressUpdate(1, 2, CommandProgressStage.BatchItems), owner, CancellationToken.None }
                                );
                    Assert.IsFalse(await optional);
                }
                finally
                {
                    field.SetValue(request, saved);
                }
                CollectionAssert.Contains(registration["capabilities"].Values<string>().ToArray(), "command_progress_v1");
                gate.TrySetResult(new { done = true });
                int lastCompleted = 1;
                JObject result;
                while (true)
                {
                    result = await peer.Message(message => message.Value<string>("id") == id);
                    if (result.Value<string>("type") == "command_result")
                        break;
                    Assert.AreEqual("command_progress", result.Value<string>("type"));
                    Assert.Greater(result.Value<int>("completed"), lastCompleted);
                    lastCompleted = result.Value<int>("completed");
                    Assert.LessOrEqual(lastCompleted, 2);
                    Assert.AreEqual(2, result.Value<int>("total"));
                }
                Assert.AreEqual(2, result.SelectToken("result.result.data.attemptedCount").Value<int>());
                Assert.AreEqual(0, result.SelectToken("result.result.data.notRunCount").Value<int>());
                Assert.IsNotNull(await peer.Result(queuedId));
                Assert.AreEqual(1, queuedCalls);
                await Task.Delay(200);
                await peer.Barrier();
                Assert.IsFalse(
                    peer.Remaining().Any(message => message.Value<string>("id") == id),
                    "No optional frame or second final response may follow the terminal response."
                );
                peer.AssertHealthy();
            }
            finally
            {
                gate.TrySetResult(new { done = true });
                await StopOwnedProgressClient(client);
            }
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        public async Task CommandProgress_NoOptInOrOldPeerPreservesOrdinaryResult(bool supported, bool requested)
        {
            RequireOwnedProgressEditor();
            const string child = "__core06_ws_compat";
            using var handlers = new ProgressHandlerScope();
            using var settings = NativeProgressProbe.EnableTools("batch_execute");
            int calls = 0;
            handlers.Set(
                child,
                new MCPForUnity.Editor.Tools.HandlerInfo(
                    child,
                    _ =>
                    {
                        calls++;
                        return new { stable = "unchanged" };
                    },
                    null
                )
            );
            using var peer = new ProgressWirePeer();
            using var client = peer.CreateClient();
            try
            {
                Assert.IsTrue(await client.StartAsync());
                await peer.Negotiate(supported);
                var parameters = new JObject { ["commands"] = new JArray(new JObject { ["tool"] = child }) };
                string baselineId = Guid.NewGuid().ToString("D"),
                    id = Guid.NewGuid().ToString("D");
                peer.Execute(baselineId, "batch_execute", parameters, false);
                var baseline = await peer.Result(baselineId);
                peer.Execute(id, "batch_execute", parameters, requested);
                var result = await peer.Result(id);
                Assert.IsTrue(JToken.DeepEquals(baseline["result"], result["result"]), "Optional progress cannot change any ordinary business result field.");
                CollectionAssert.AreEquivalent(new[] { "type", "id", "result" }, result.Properties().Select(property => property.Name));
                Assert.AreEqual(2, calls);
                await peer.Barrier();
                Assert.IsFalse(peer.Remaining().Any(message => message.Value<string>("type") == "command_progress"));
                peer.AssertHealthy();
            }
            finally
            {
                await StopOwnedProgressClient(client);
            }
        }

        [Test]
        public async Task CommandProgress_CancelClosesForegroundBeforeLegacyChildSettles()
        {
            RequireOwnedProgressEditor();
            const string first = "__core06_ws_cancel_first",
                held = "__core06_ws_cancel_held",
                next = "__core06_ws_cancel_next";
            using var handlers = new ProgressHandlerScope();
            using var settings = NativeProgressProbe.EnableTools("batch_execute");
            var gate = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int activeCalls = 0,
                nextCalls = 0;
            handlers.Set(first, new MCPForUnity.Editor.Tools.HandlerInfo(first, _ => new { done = true }, null));
            handlers.Set(held, new MCPForUnity.Editor.Tools.HandlerInfo(held, null, async _ =>
                {
                    activeCalls++;
                    entered.TrySetResult(true);
                    return await gate.Task.ConfigureAwait(true);
                }));
            handlers.Set(
                next,
                new MCPForUnity.Editor.Tools.HandlerInfo(
                    next,
                    _ =>
                    {
                        nextCalls++;
                        return new { done = true };
                    },
                    null
                )
            );
            using var peer = new ProgressWirePeer();
            using var client = peer.CreateClient();
            string id = Guid.NewGuid().ToString("D"),
                nextId = Guid.NewGuid().ToString("D");
            try
            {
                Assert.IsTrue(await client.StartAsync());
                await peer.Negotiate(true);
                peer.Execute(
                    id,
                    "batch_execute",
                    new JObject { ["commands"] = new JArray(new JObject { ["tool"] = first }, new JObject { ["tool"] = held }) },
                    true
                );
                await NativeProgressProbe.AwaitOwned(entered.Task);
                var update = await peer.Message(message => message.Value<string>("type") == "command_progress" && message.Value<string>("id") == id);
                Assert.AreEqual(1, update.Value<int>("completed"));
                peer.Send(new JObject { ["type"] = "cancel", ["id"] = id });
                var cancelled = await peer.Result(id);
                Assert.AreEqual("error", cancelled["result"].Value<string>("status"));
                Assert.That(cancelled["result"].Value<string>("error"), Does.Contain("canceled"));
                Assert.IsFalse(gate.Task.IsCompleted, "Foreground cancellation cannot pretend the legacy mutation settled.");
                peer.Execute(nextId, next, new JObject(), false);
                await peer.Barrier();
                Assert.AreEqual(0, nextCalls);
                gate.TrySetResult(new { done = true });
                await peer.Result(nextId);
                await peer.Barrier();
                Assert.AreEqual(1, activeCalls);
                Assert.AreEqual(1, nextCalls);
                Assert.IsFalse(
                    peer.Remaining().Any(message => message.Value<string>("id") == id),
                    "Neither late progress nor a second final response may follow foreground cancellation."
                );
                peer.AssertHealthy();
            }
            finally
            {
                gate.TrySetResult(new { done = true });
                await StopOwnedProgressClient(client);
            }
        }

        [Test]
        public async Task CommandProgress_BusyOptionalWriterDoesNotBlockItemsOrChangeFinalResult()
        {
            RequireOwnedProgressEditor();
            const string child = "__core06_ws_busy_writer";
            using var handlers = new ProgressHandlerScope();
            using var settings = NativeProgressProbe.EnableTools("batch_execute");
            var gate = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var settled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int calls = 0;
            handlers.Set(child, new MCPForUnity.Editor.Tools.HandlerInfo(child, null, async _ =>
                {
                    if (++calls < 20)
                        return new { done = true };
                    entered.TrySetResult(true);
                    var result = await gate.Task.ConfigureAwait(true);
                    settled.TrySetResult(true);
                    return result;
                }));
            using var peer = new ProgressWirePeer();
            using var client = peer.CreateClient();
            SemaphoreSlim writer = null;
            bool ownsWriter = false;
            string id = Guid.NewGuid().ToString("D");
            try
            {
                Assert.IsTrue(await client.StartAsync());
                await peer.Negotiate(true);
                writer = (SemaphoreSlim)GetField(client, "_sendLock");
                await NativeProgressProbe.AwaitOwned(writer.WaitAsync());
                ownsWriter = true;
                var commands = new JArray();
                for (int i = 0; i < 20; i++)
                    commands.Add(new JObject { ["tool"] = child });
                peer.Execute(id, "batch_execute", new JObject { ["commands"] = commands }, true);
                await NativeProgressProbe.AwaitOwned(entered.Task);
                Assert.AreEqual(20, calls, "Optional writer backpressure must not block the native batch loop.");
                gate.TrySetResult(new { done = true });
                await NativeProgressProbe.AwaitOwned(settled.Task);
                writer.Release();
                ownsWriter = false;
                int previous = 0,
                    optionalFrames = 0;
                JObject final;
                while (true)
                {
                    final = await peer.Message(message => message.Value<string>("id") == id);
                    if (final.Value<string>("type") == "command_result")
                        break;
                    Assert.AreEqual("command_progress", final.Value<string>("type"));
                    Assert.Greater(final.Value<int>("completed"), previous);
                    Assert.AreEqual(20, final.Value<int>("total"));
                    previous = final.Value<int>("completed");
                    Assert.LessOrEqual(previous, 20);
                    Assert.LessOrEqual(++optionalFrames, 2, "A blocked burst must coalesce instead of queuing one send per item.");
                }
                Assert.AreEqual(20, final.SelectToken("result.result.data.attemptedCount").Value<int>());
                Assert.AreEqual(20, calls);
                await Task.Delay(200);
                await peer.Barrier();
                Assert.IsFalse(peer.Remaining().Any(message => message.Value<string>("id") == id));
                peer.AssertHealthy();
            }
            finally
            {
                gate.TrySetResult(new { done = true });
                if (ownsWriter)
                    writer.Release();
                await StopOwnedProgressClient(client);
            }
        }

        [Test]
        public async Task CommandProgress_ObsoleteExecuteCannotRunOrSubscribeToCurrentOwner()
        {
            RequireOwnedProgressEditor();
            const string name = "__core06_ws_obsolete",
                barrier = "__core06_ws_current";
            using var handlers = new ProgressHandlerScope();
            int obsoleteCalls = 0,
                currentCalls = 0;
            handlers.Set(
                name,
                new MCPForUnity.Editor.Tools.HandlerInfo(
                    name,
                    _ =>
                    {
                        obsoleteCalls++;
                        return new { done = true };
                    },
                    null
                )
            );
            handlers.Set(
                barrier,
                new MCPForUnity.Editor.Tools.HandlerInfo(
                    barrier,
                    _ =>
                    {
                        currentCalls++;
                        return new { done = true };
                    },
                    null
                )
            );
            using var peer = new ProgressWirePeer();
            using var client = peer.CreateClient();
            using var obsolete = new CancellationTokenSource();
            string id = Guid.NewGuid().ToString("D"),
                barrierId = Guid.NewGuid().ToString("D");
            try
            {
                Assert.IsTrue(await client.StartAsync());
                await peer.Negotiate(true);
                Assert.IsNotNull(GetField(client, "_commandWork"), "A missing command owner would make the obsolete-execute oracle vacuous.");
                var execute = typeof(WebSocketTransportClient).GetMethod("HandleExecuteAsync", BindingFlags.Instance | BindingFlags.NonPublic);
                var payload = new JObject
                {
                    ["type"] = "execute",
                    ["id"] = id,
                    ["name"] = name,
                    ["params"] = new JObject(),
                    ["progress"] = new JObject { ["version"] = 1 },
                };
                await NativeProgressProbe.AwaitOwned((Task)execute.Invoke(client, new object[] { payload, obsolete.Token }));
                peer.Execute(barrierId, barrier, new JObject(), false);
                await peer.Result(barrierId);
                Assert.AreEqual(1, currentCalls, "The live connection and its FIFO owner must still execute real work.");
                Assert.AreEqual(0, obsoleteCalls, "A stale token cannot enter the live owner's FIFO or acquire a reporter.");
                Assert.IsFalse(peer.Remaining().Any(message => message.Value<string>("id") == id));
                peer.AssertHealthy();
            }
            finally
            {
                await StopOwnedProgressClient(client);
            }
        }

        [Test, Explicit("Requires a fresh admitted CORE12 disposable project and the existing owned loopback lane.")]
        public async Task NativeConsent_LiveCatalogCannotAuthorizeRevokedTool()
        {
            using var consent = new NativeConsentProjectScope(includeResources: true);
            using var handlers = new ProgressHandlerScope();
            int calls = 0;
            handlers.Set(
                "execute_code",
                new MCPForUnity.Editor.Tools.HandlerInfo(
                    "execute_code",
                    _ =>
                    {
                        Interlocked.Increment(ref calls);
                        return new { status = "success", ownedConsentProbe = true };
                    },
                    null
                )
            );
            Assert.IsTrue(consent.Grant("execute_code", ToolConsentScope.EditorSession).Succeeded);
            using var peer = new ProgressWirePeer();
            using var client = peer.CreateConsentClient(consent.Discovery);
            Func<CancellationToken, Task<ToolSettingsSnapshot>> capture = null;
            bool stopped = false;
            int beforeRegistrationReads = consent.Store.Reads;
            try
            {
                Assert.IsTrue(await Task.Run(() => client.StartAsync()));
                // The owned peer acknowledges register automatically; do not send a second registered frame.
                await peer.Message(message => message.Value<string>("type") == "register");
                var registrationClock = System.Diagnostics.Stopwatch.StartNew();
                while (GetField(client, "_registrationTask") == null && registrationClock.ElapsedMilliseconds < 5000)
                    await Task.Delay(10);
                var initialRegistration = (Task)GetField(client, "_registrationTask");
                Assert.IsNotNull(initialRegistration);
                await NativeProgressProbe.AwaitOwned(initialRegistration);
                var advertised = await peer.Message(message => message.Value<string>("type") == "register_tools");
                Assert.IsTrue(
                    advertised["tools"].OfType<JObject>().Any(tool => tool.Value<string>("name") == "execute_code"),
                    "The real pre-revocation native catalog must actually advertise this dangerous tool."
                );
                Assert.Greater(
                    consent.Store.Reads,
                    beforeRegistrationReads,
                    "The actual asynchronous catalog capture must read native consent on the Editor thread."
                );
                object registration = typeof(WebSocketTransportClient)
                    .GetField("_toolSettingsRegistration", BindingFlags.Instance | BindingFlags.NonPublic)
                    .GetValue(client);
                Assert.IsNotNull(registration);
                capture =
                    (Func<CancellationToken, Task<ToolSettingsSnapshot>>)
                        registration.GetType().GetField("_capture", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(registration);
                await peer.Barrier();
                Assert.IsTrue(client.IsConnected, "Initial registration must finish on the same live owned connection.");
                Assert.IsFalse(
                    peer.Remaining().Any(message => message.Value<string>("type") == "register_tools"),
                    "Setup must produce exactly one initial catalog."
                );
                ToolSettingsStatus initialStatus = client.Status;
                Assert.AreEqual("owned-editor-session-1", initialStatus.SessionId);

                for (int phase = 0; phase < 3; phase++)
                {
                    if (phase == 1)
                        Assert.IsTrue(consent.Grant("execute_code", ToolConsentScope.EditorSession).Succeeded);
                    else
                        Assert.IsTrue(consent.Revoke("execute_code").Succeeded);
                    string id = Guid.NewGuid().ToString("D");
                    // No settings notification or re-registration: the old catalog
                    // deliberately remains enabled while dispatch reads live policy.
                    peer.Execute(id, "execute_code", new JObject { ["ownedConsentProbe"] = id }, false);
                    var result = (await peer.Result(id))["result"];
                    Assert.AreEqual(phase == 1 ? "success" : "error", result.Value<string>("status"));
                    if (phase != 1)
                        StringAssert.Contains("disabled", result.Value<string>("error"));
                    Assert.AreEqual(phase == 0 ? 0 : 1, Volatile.Read(ref calls));
                }
                await peer.Barrier();
                ToolSettingsStatus statusAfterMutations = client.Status;
                Assert.AreEqual(initialStatus.Epoch, statusAfterMutations.Epoch);
                Assert.AreEqual(initialStatus.DesiredRevision, statusAfterMutations.DesiredRevision);
                Assert.AreEqual(initialStatus.SessionId, statusAfterMutations.SessionId);
                Assert.AreSame(registration, GetField(client, "_toolSettingsRegistration"));
                Assert.IsFalse(
                    peer.Remaining().Any(message => message.Value<string>("type") == "register_tools"),
                    "No new catalog is required for native revocation enforcement."
                );
                peer.AssertHealthy();
                Assert.Greater(consent.Store.Reads, 0);
                CollectionAssert.AreEquivalent(new[] { consent.MainThread }, consent.Store.AccessThreads);

                await StopOwnedProgressClient(client);
                stopped = true;
                int before = consent.Store.Reads + consent.Store.Writes;
                Task obsolete = Task.Run(() => capture(CancellationToken.None));
                Assert.AreSame(obsolete, await Task.WhenAny(obsolete, Task.Delay(5000)), "Obsolete capture must settle without storage access.");
                Assert.IsTrue(obsolete.IsCanceled || obsolete.IsFaulted && obsolete.Exception.GetBaseException() is OperationCanceledException);
                Assert.AreEqual(before, consent.Store.Reads + consent.Store.Writes);
            }
            finally
            {
                if (!stopped)
                    await StopOwnedProgressClient(client);
            }
        }

        private static void RequireOwnedProgressEditor()
        {
            if (Environment.GetEnvironmentVariable("UNITY_MCP_OWNED_TRANSPORT_TESTS") != "1")
                Assert.Ignore("CORE06 loopback tests require the existing isolated owned-transport Editor lane.");
            Assert.IsTrue(UnityEngine.Application.isBatchMode);
            Assert.IsTrue(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("UNITY_MCP_ALLOW_BATCH")));
            Assert.IsFalse(StdioBridgeHost.IsRunning, "These tests must not share a global bridge.");
        }

        private static async Task StopOwnedProgressClient(WebSocketTransportClient client)
        {
            Task stop = client.StopAsync();
            if (await Task.WhenAny(stop, Task.Delay(5000)) != stop)
            {
                client.ForceStop();
                await NativeProgressProbe.AwaitOwned(stop);
                Assert.Fail("Owned WebSocket client required forced cleanup after its released child.");
            }
            await stop;
        }

        // Reuse the existing owned RFC6455 peer without changing its non-owned fixture.
        // This adapter contains no socket implementation and owns only that peer instance.
        private sealed class ProgressWirePeer : IDisposable
        {
            private const string Token = "owned-core06-progress-synthetic-token-only";
            private readonly Type _type = typeof(TransportEditorIntegrationTests).GetNestedType("OwnedWebSocketPeer", BindingFlags.NonPublic);
            private readonly object _peer;

            internal ProgressWirePeer(bool acknowledge = true)
            {
                _peer = Activator.CreateInstance(_type, new object[] { Token, false, false });
                _type.GetField("AcknowledgeRegistration").SetValue(_peer, acknowledge);
            }

            private object Call(string name, params object[] arguments) =>
                _type.GetMethod(name, BindingFlags.Public | BindingFlags.Instance).Invoke(_peer, arguments);

            internal int RegisteredCount => (int)_type.GetField("RegisteredCount").GetValue(_peer);

            internal void DropConnection() => Call("DropConnection");

            internal Task WaitRegistered(int count) => (Task)Call("WaitRegistered", count);

            internal async Task<ClientWebSocket> ConnectBare()
            {
                var socket = new ClientWebSocket();
                try
                {
                    socket.Options.SetRequestHeader(AuthConstants.LocalTokenHeader, Token);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    await socket.ConnectAsync((Uri)_type.GetProperty("Uri").GetValue(_peer), timeout.Token);
                    return socket;
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }

            internal WebSocketTransportClient CreateClient() =>
                new WebSocketTransportClient(
                    null,
                    new WebSocketTransportClient.OwnedConnectionOptions(
                        (Uri)_type.GetProperty("Uri").GetValue(_peer),
                        Token,
                        "Core06Progress",
                        new string('6', 40),
                        "/owned/core06",
                        "6000.0"
                    )
                );

            internal WebSocketTransportClient CreateConsentClient(IToolDiscoveryService discovery) =>
                new WebSocketTransportClient(
                    discovery,
                    new WebSocketTransportClient.OwnedConnectionOptions(
                        (Uri)_type.GetProperty("Uri").GetValue(_peer),
                        Token,
                        "Core12Consent",
                        new string('c', 40),
                        NativeConsentProjectScope.StrictRoot(),
                        "6000.0"
                    )
                );

            internal void Send(JObject message) => Call("Send", message);

            internal Task<JObject> Message(Func<JObject, bool> predicate) => (Task<JObject>)Call("Message", predicate);

            internal Task<JObject> Result(string id) => (Task<JObject>)Call("Result", id);

            internal async Task<JObject> Negotiate(bool supported, bool phaseTiming = false, bool resume = false, bool arbitration = false)
            {
                await (Task)Call("WaitRegistered", 1);
                JObject registration = await Message(message => message.Value<string>("type") == "register");
                var capabilities = new JArray("large_result_v1", "command_cancel_v1");
                if (supported)
                    capabilities.Add("command_progress_v1");
                if (phaseTiming)
                    capabilities.Add("phase_timing_v1");
                if (resume)
                    capabilities.Add(CommandResumeJournal.Capability);
                if (arbitration)
                    capabilities.Add(NativeCommandArbitrator.Capability);
                Send(new JObject { ["type"] = "welcome", ["capabilities"] = capabilities.DeepClone() });
                Send(
                    new JObject
                    {
                        ["type"] = "registered",
                        ["session_id"] = "owned-editor-session-1",
                        ["capabilities"] = capabilities,
                    }
                );
                await Barrier();
                return registration;
            }

            internal void Execute(string id, string name, JObject parameters, bool requested)
            {
                if (name == "batch_execute")
                    NativeProgressProbe.RequireBatchCapacity(parameters);
                var message = new JObject
                {
                    ["type"] = "execute",
                    ["id"] = id,
                    ["name"] = name,
                    ["params"] = parameters,
                    ["timeout"] = 30,
                };
                if (requested)
                    message["progress"] = new JObject { ["version"] = 1 };
                Send(message);
            }

            internal async Task Barrier()
            {
                Send(new JObject { ["type"] = "ping" });
                await Message(message => message.Value<string>("type") == "pong");
            }

            internal JObject[] Remaining()
            {
                var queued = (IEnumerable<JObject>)_type.GetField("_messages", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_peer);
                var collected = (IEnumerable<JObject>)_type.GetField("_collected", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_peer);
                return collected.Concat(queued).ToArray();
            }

            internal void AssertHealthy()
            {
                var error = _type.GetField("_error", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_peer);
                Assert.IsNull(error, "Owned loopback peer must not encounter malformed/interleaved framing.");
                Assert.IsTrue((bool)_type.GetField("AllAuthHeadersMatch").GetValue(_peer));
            }

            public void Dispose() => ((IDisposable)_peer).Dispose();
        }

        private static string NormalizeHostForComparison(string host)
        {
            if (string.IsNullOrEmpty(host))
            {
                return host;
            }

            return host.Trim('[', ']');
        }
    }
}

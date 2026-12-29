using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Services.Transport;
using MCPForUnity.Editor.Services.Transport.Transports;
using MCPForUnity.Editor.Tools;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine.TestTools;

namespace MCPForUnityTests.Editor.Services
{
    /// <summary>Actual Unity Editor + owned loopback sockets. Never starts the global bridge.</summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    public class TransportEditorIntegrationTests
    {
        private const string Token = "owned-editor-qa-synthetic-token-only";
        private const string EchoCommand = "__editor_qa_echo";
        private const string LargeCommand = "__editor_qa_large";
        private const string ReloadKey = "MCPForUnityTests.OwnedTransportReload";
        private static readonly string LargeValue = new string('x', 1024 * 1024) + "\uD55C\uAE00😀";
        private static int _domainSentinel;
        private readonly Dictionary<string, object> _previousHandlers = new Dictionary<string, object>();
        private IDictionary _handlers;
        private FieldInfo _loggingField;
        private object _previousLogging;
        private bool _ownsFixture;

        [SetUp]
        public void SetUp()
        {
            _ownsFixture = false;
            if (Environment.GetEnvironmentVariable("UNITY_MCP_OWNED_TRANSPORT_TESTS") != "1")
                Assert.Ignore(
                    "Owned transport integration requires an isolated project. Run: python tools/unity_editor_transport_qa.py launch --output <prepared-owned-report-directory> --isolation-verified --stdio-command-timeout-ms 1000"
                );
            Assert.IsTrue(UnityEngine.Application.isBatchMode, "Integration fixture requires its disposable batch Editor.");
            Assert.IsTrue(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("UNITY_MCP_ALLOW_BATCH")), "Normal autostart must remain suppressed.");
            Assert.IsFalse(StdioBridgeHost.IsRunning, "Owned tests cannot share an existing bridge.");
            _loggingField = typeof(CommandRegistry)
                .Assembly.GetType("MCPForUnity.Editor.Helpers.McpLogRecord", true)
                .GetField("_isEnabledCached", BindingFlags.Static | BindingFlags.NonPublic);
            _previousLogging = _loggingField.GetValue(null);
            _loggingField.SetValue(null, false);
            RegisterHandlers();
        }

        private void RegisterHandlers()
        {
            _ownsFixture = true;
            CommandRegistry.Initialize();
            _handlers = (IDictionary)typeof(CommandRegistry).GetField("_handlers", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            Register(
                EchoCommand,
                new HandlerInfo(EchoCommand, p => new { text = p.Value<string>("text"), thread = System.Threading.Thread.CurrentThread.ManagedThreadId }, null)
            );
            Register(LargeCommand, new HandlerInfo(LargeCommand, _ => new { payload = LargeValue, characters = LargeValue.Length }, null));
        }

        private void Register(string name, object handler)
        {
            if (!_previousHandlers.ContainsKey(name))
                _previousHandlers[name] = _handlers[name];
            _handlers[name] = handler;
        }

        [TearDown]
        public void TearDown()
        {
            if (!_ownsFixture)
                return;
            StdioBridgeHost.Stop();
            if (_handlers != null)
            {
                foreach (var previous in _previousHandlers)
                    if (previous.Value == null)
                        _handlers.Remove(previous.Key);
                    else
                        _handlers[previous.Key] = previous.Value;
            }
            _previousHandlers.Clear();
            _loggingField?.SetValue(null, _previousLogging);
            SessionState.EraseBool(ReloadKey);
            SessionState.EraseString(ReloadKey + ".server");
        }

        private static int StartOwned()
        {
            StdioBridgeHost.StartOwned(0, Token);
            Assert.IsTrue(StdioBridgeHost.IsRunning);
            int port = StdioBridgeHost.GetCurrentPort();
            Assert.That(port, Is.GreaterThan(0).And.Not.EqualTo(6400).And.Not.EqualTo(6401));
            TestContext.WriteLine("OWNED_STDIO_ENDPOINT=127.0.0.1:" + port);
            return port;
        }

        [Test]
        public async Task Stdio_UnauthenticatedPeer_PreservesEstablishedPeer()
        {
            int port = StartOwned();
            using var established = await StdioPeer.Connect(port, Token);
            Assert.That(await established.Ping(), Does.Contain("pong"));
            using var unauthorized = new TcpClient();
            await unauthorized.ConnectAsync(IPAddress.Loopback, port);
            string banner = await StdioPeer.ReadLine(unauthorized.GetStream());
            Assert.That(banner, Does.Contain("AUTH=HMAC-SHA256"));
            await StdioPeer.WriteFrame(unauthorized.GetStream(), Encoding.UTF8.GetBytes("ping"));
            await Task.Delay(100);
            Assert.That(await established.Ping(), Does.Contain("pong"), "The authenticated peer must retain its connection.");
        }

        [Test]
        public async Task Stdio_AuthenticatedReconnect_GetsFreshSessionAndExactUnityRpc()
        {
            int port = StartOwned();
            string firstSession;
            string server;
            using (var first = await StdioPeer.Connect(port, Token))
            {
                firstSession = first.Session;
                server = first.Server;
                Assert.That(await first.Ping(), Does.Contain("pong"));
            }
            using var second = await StdioPeer.Connect(port, Token);
            Assert.AreEqual(server, second.Server);
            Assert.AreNotEqual(firstSession, second.Session);
            string text = "Owned RPC\n\uD55C\uAE00😀";
            int mainThread = System.Threading.Thread.CurrentThread.ManagedThreadId;
            JObject response = await second.Command(EchoCommand, new JObject { ["text"] = text });
            Assert.AreEqual("success", response.Value<string>("status"));
            Assert.AreEqual(text, response["result"].Value<string>("text"));
            Assert.AreEqual(mainThread, response["result"].Value<int>("thread"), "Unity-facing RPC must execute on the Editor thread.");
        }

        [Test]
        public async Task Stdio_LargeUnicodeResult_PreservesExactPayload()
        {
            int port = StartOwned();
            using var peer = await StdioPeer.Connect(port, Token);
            JObject response = await peer.Command(LargeCommand, new JObject());
            Assert.AreEqual("success", response.Value<string>("status"));
            Assert.AreEqual(LargeValue, response["result"].Value<string>("payload"));
            Assert.AreEqual(LargeValue.Length, response["result"].Value<int>("characters"));
            Assert.That(await peer.Ping(), Does.Contain("pong"), "Large RPC must leave the session usable.");
            TestContext.WriteLine("LARGE_RESULT_UTF8_BYTES=" + Encoding.UTF8.GetByteCount(LargeValue));
        }

        [Test]
        public async Task Stdio_DisconnectedPeer_CancelsAndSettlesOwnedCooperativeRpc()
        {
            const string name = "__editor_qa_cancel";
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var settled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Register(name, HandlerInfo.Cooperative(name, async (_, cancellationToken) =>
                {
                    started.TrySetResult(true);
                    try
                    {
                        await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);
                        return new { unexpected = true };
                    }
                    finally
                    {
                        settled.TrySetResult(cancellationToken.IsCancellationRequested);
                    }
                }));
            int port = StartOwned();
            var peer = await StdioPeer.Connect(port, Token);
            var command = peer.Command(name, new JObject());
            Assert.AreSame(
                started.Task,
                await Task.WhenAny(started.Task, Task.Delay(10000)),
                "Cooperative handler must start on the actual Editor dispatcher."
            );
            peer.Dispose();
            Assert.AreSame(
                settled.Task,
                await Task.WhenAny(settled.Task, Task.Delay(10000)),
                "Disconnect must settle the handler rather than just hide its response."
            );
            Assert.IsTrue(await settled.Task, "Handler must observe its owned connection cancellation token.");
            try
            {
                var response = await command;
                Assert.AreEqual("error", response.Value<string>("status"), response.ToString());
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            using var reconnect = await StdioPeer.Connect(port, Token);
            Assert.That(await reconnect.Ping(), Does.Contain("pong"));
            TestContext.WriteLine("DISCONNECT_CANCELLATION_OBSERVED=true; HANDLER_SETTLED=true; RECONNECT_PONG=true");
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task Stdio_LegacyHandler_TimeoutOrConcurrentPeerRetainsMutationOrder(bool concurrentPeer)
        {
            Assert.AreEqual(
                "1000",
                Environment.GetEnvironmentVariable("UNITY_MCP_STDIO_COMMAND_TIMEOUT_MS"),
                "This bounded deadline regression requires the owned launch's explicit 1000ms timeout."
            );
            const string legacyName = "__editor_qa_legacy_blocked";
            const string nextName = "__editor_qa_legacy_next";
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            var nextStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var settled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int legacyInvocations = 0;
            int nextInvocations = 0;
            bool legacySettled = false;
            Register(legacyName, new HandlerInfo(legacyName, null, async _ =>
                {
                    legacyInvocations++;
                    started.TrySetResult(true);
                    try
                    {
                        return await release.Task;
                    }
                    finally
                    {
                        legacySettled = true;
                        settled.TrySetResult(true);
                    }
                }));
            Register(
                nextName,
                new HandlerInfo(
                    nextName,
                    _ =>
                    {
                        nextInvocations++;
                        nextStarted.TrySetResult(true);
                        return new { oldHandlerSettled = legacySettled };
                    },
                    null
                )
            );
            int port = StartOwned();
            using var first = await StdioPeer.Connect(port, Token);
            StdioPeer second = null;
            var original = first.Command(legacyName, concurrentPeer ? new JObject { ["timeout_seconds"] = 5 } : new JObject());
            try
            {
                Assert.AreSame(started.Task, await Task.WhenAny(started.Task, Task.Delay(10000)));
                JObject originalResponse = null;
                if (concurrentPeer)
                {
                    second = await StdioPeer.Connect(port, Token);
                    Assert.AreEqual(first.Server, second.Server);
                    Assert.That(second.Session, Is.Not.Empty.And.Not.EqualTo(first.Session));
                    Assert.That(await second.Ping(), Does.Contain("pong"));
                    Assert.IsFalse(original.IsCompleted, "Authenticating another peer must preserve the pending original response.");
                }
                else
                {
                    originalResponse = await original;
                    Assert.AreEqual("error", originalResponse.Value<string>("status"), originalResponse.ToString());
                    Assert.That(originalResponse.Value<string>("error"), Does.Contain("timed out"));
                    Assert.IsFalse(legacySettled, "The legacy handler remains active after its response deadline.");
                }
                var followingPeer = second ?? first;
                var following = followingPeer.Command(nextName, new JObject { ["timeout_seconds"] = 5 });
                var queuedDeadline = DateTime.UtcNow.AddSeconds(5);
                while (StdioBridgeHost.QueuedCommandCount < 2 && !nextStarted.Task.IsCompleted)
                {
                    if (DateTime.UtcNow >= queuedDeadline)
                        throw new TimeoutException("Owned following mutation arrival");
                    await Task.Delay(10);
                }
                Assert.IsFalse(nextStarted.Task.IsCompleted, "The active legacy handler must retain ownership ahead of the queued mutation.");
                release.TrySetResult(new { settled = true });
                if (concurrentPeer)
                {
                    originalResponse = await original;
                    Assert.AreEqual("success", originalResponse.Value<string>("status"), originalResponse.ToString());
                    Assert.IsTrue(originalResponse["result"].Value<bool>("settled"));
                    Assert.That(await first.Ping(), Does.Contain("pong"));
                }
                var response = await following;
                Assert.AreEqual("success", response.Value<string>("status"), response.ToString());
                Assert.IsTrue(response["result"].Value<bool>("oldHandlerSettled"));
                Assert.AreEqual(1, legacyInvocations);
                Assert.AreEqual(1, nextInvocations);
                Assert.That(await followingPeer.Ping(), Does.Contain("pong"));
                TestContext.WriteLine(
                    "LEGACY_TRIGGER="
                        + (concurrentPeer ? "concurrent-authenticated-peer" : "response-timeout")
                        + $"; ORIGINAL_STATUS={originalResponse.Value<string>("status")}; ORIGINAL_INVOCATIONS={legacyInvocations}; FOLLOWING_INVOCATIONS={nextInvocations}"
                        + "; FOLLOWING_QUEUED_BEFORE_RELEASE=true; OLD_SETTLED_BEFORE_NEXT=true; FOLLOWUP_PONG=true"
                );
            }
            finally
            {
                release.TrySetResult(new { cleanup = true });
                second?.Dispose();
                if (started.Task.IsCompleted)
                {
                    Assert.AreSame(
                        settled.Task,
                        await Task.WhenAny(settled.Task, Task.Delay(10000)),
                        "Fixture cleanup must wait for its actual legacy handler settlement."
                    );
                    await WaitQueue(count => count == 0);
                }
            }
        }

        [Test]
        public async Task Stdio_DisconnectedQueuedPeers_ArePrunedWhileLegacyExecutionRemains()
        {
            const string activeName = "__editor_qa_prune_active";
            const string queuedName = "__editor_qa_prune_queued";
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            int queuedInvocations = 0;
            var settled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Register(activeName, new HandlerInfo(activeName, null, async _ =>
                {
                    started.TrySetResult(true);
                    try
                    {
                        return await release.Task;
                    }
                    finally
                    {
                        settled.TrySetResult(true);
                    }
                }));
            Register(
                queuedName,
                new HandlerInfo(
                    queuedName,
                    _ =>
                    {
                        queuedInvocations++;
                        return new { done = true };
                    },
                    null
                )
            );
            int port = StartOwned();
            using var active = await StdioPeer.Connect(port, Token);
            var original = active.Command(activeName, new JObject { ["timeout_seconds"] = 8 });
            try
            {
                Assert.AreSame(started.Task, await Task.WhenAny(started.Task, Task.Delay(10000)));
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    using var peer = await StdioPeer.Connect(port, Token);
                    var queued = peer.Command(queuedName, new JObject { ["attempt"] = attempt, ["timeout_seconds"] = 5 });
                    await WaitQueue(count => count >= 2);
                    peer.Dispose();
                    try
                    {
                        var canceled = await queued;
                        Assert.AreEqual("error", canceled.Value<string>("status"), canceled.ToString());
                    }
                    catch (IOException) { }
                    catch (ObjectDisposedException) { }
                    await WaitQueue(count => count == 1);
                    Assert.AreEqual(0, queuedInvocations, "The disconnected peers' queued commands must remain unexecuted.");
                }
                Assert.IsFalse(original.IsCompleted, "Disconnecting queued peers must preserve the pending original response.");
                release.TrySetResult(new { settled = true });
                var activeResponse = await original;
                Assert.AreEqual("success", activeResponse.Value<string>("status"), activeResponse.ToString());
                Assert.IsTrue(activeResponse["result"].Value<bool>("settled"));
                await WaitQueue(count => count == 0);
                using var next = await StdioPeer.Connect(port, Token);
                var response = await next.Command(queuedName, new JObject());
                Assert.AreEqual("success", response.Value<string>("status"));
                Assert.AreEqual(1, queuedInvocations);
                TestContext.WriteLine(
                    "DISCONNECTED_QUEUED_PEERS=3; QUEUE_RETAINS_ONLY_ACTIVE=1; CANCELED_INVOCATIONS=0; ACTIVE_RPC=success; FOLLOWUP_RPC=success"
                );
            }
            finally
            {
                release.TrySetResult(new { cleanup = true });
                if (started.Task.IsCompleted)
                {
                    Assert.AreSame(settled.Task, await Task.WhenAny(settled.Task, Task.Delay(10000)));
                    await WaitQueue(count => count == 0);
                }
            }
        }

        private static async Task WaitQueue(Func<int, bool> predicate)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!predicate(StdioBridgeHost.QueuedCommandCount))
            {
                if (DateTime.UtcNow >= deadline)
                    throw new TimeoutException("Owned stdio queue criterion");
                await Task.Delay(10);
            }
        }

        [Test]
        public async Task Stdio_ReadConsoleProjection_PagesFullMultilineMessagesAndPreservesLegacyKeys()
        {
            Register("read_console", new HandlerInfo("read_console", ReadConsole.HandleCommand, null));
            const string marker = "OwnedEditorQAConsole";
            string multiline = marker + " first\nsecond line \uD55C\uAE00😀";
            const string logCommand = "__editor_qa_console_seed";
            Register(
                logCommand,
                new HandlerInfo(
                    logCommand,
                    _ =>
                    {
                        UnityEngine.Debug.Log(multiline);
                        UnityEngine.Debug.LogWarning(marker + " warning");
                        UnityEngine.Debug.Log(marker + " final");
                        return new { count = 3 };
                    },
                    null
                )
            );
            LogAssert.Expect(UnityEngine.LogType.Log, multiline);
            LogAssert.Expect(UnityEngine.LogType.Warning, marker + " warning");
            LogAssert.Expect(UnityEngine.LogType.Log, marker + " final");
            using var peer = await StdioPeer.Connect(StartOwned(), Token);
            await peer.Command(logCommand, new JObject());
            JObject request = new JObject
            {
                ["action"] = "get",
                ["format"] = "json",
                ["types"] = new JArray("all"),
                ["filterText"] = marker,
                ["fields"] = new JArray("type", "message"),
                ["pageSize"] = 2,
                ["cursor"] = "0",
            };
            var page = (await peer.Command("read_console", request))["result"];
            Assert.IsTrue(page.Value<bool>("success"));
            var items = (JArray)page["data"]["items"];
            Assert.AreEqual(2, items.Count);
            Assert.That(items[0].Value<string>("message"), Does.Contain(multiline));
            foreach (JObject item in items)
                CollectionAssert.AreEquivalent(new[] { "type", "message" }, item.Properties().Select(p => p.Name));
            Assert.AreEqual("2", page["data"].Value<string>("nextCursor"));
            request["cursor"] = "2";
            var next = (await peer.Command("read_console", request))["result"]["data"];
            Assert.AreEqual(1, ((JArray)next["items"]).Count);
            Assert.That(next["items"][0].Value<string>("message"), Does.Contain(marker + " final"));
            Assert.IsNull(next.Value<string>("nextCursor"));
            request.Remove("fields");
            request.Remove("pageSize");
            request.Remove("cursor");
            var legacy = (JArray)(await peer.Command("read_console", request))["result"]["data"];
            Assert.AreEqual(3, legacy.Count);
            CollectionAssert.AreEquivalent(new[] { "type", "message", "file", "line", "stackTrace" }, ((JObject)legacy[0]).Properties().Select(p => p.Name));
        }

        [UnityTest]
        public IEnumerator DomainReload_OwnedStdio_ReauthenticatesWithFreshGenerationAndRunsUnityRpc()
        {
            if (!SessionState.GetBool(ReloadKey, false))
            {
                int beforePort = StartOwned();
                var beforeTask = StdioPeer.Connect(beforePort, Token);
                while (!beforeTask.IsCompleted)
                    yield return null;
                using (var before = beforeTask.GetAwaiter().GetResult())
                    SessionState.SetString(ReloadKey + ".server", before.Server);
                StdioBridgeHost.Stop();
                SessionState.SetBool(ReloadKey, true);
                _domainSentinel = 73;
                EditorUtility.RequestScriptReload();
            }
            yield return new WaitForDomainReload();
            Assert.AreEqual(0, _domainSentinel, "An actual Unity managed domain reload must have reset the sentinel.");
            RegisterHandlers();
            int afterPort = StartOwned();
            var afterTask = StdioPeer.Connect(afterPort, Token);
            while (!afterTask.IsCompleted)
                yield return null;
            using var after = afterTask.GetAwaiter().GetResult();
            Assert.AreNotEqual(SessionState.GetString(ReloadKey + ".server", ""), after.Server);
            var command = after.Command(EchoCommand, new JObject { ["text"] = "after actual domain reload \uD55C\uAE00😀" });
            while (!command.IsCompleted)
                yield return null;
            Assert.AreEqual("after actual domain reload \uD55C\uAE00😀", command.GetAwaiter().GetResult()["result"].Value<string>("text"));
            TestContext.WriteLine("ACTUAL_DOMAIN_RELOAD_SENTINEL=0; FRESH_SERVER_GENERATION=true; RPC=success");
        }

        private static WebSocketTransportClient OwnedWebSocket(OwnedWebSocketPeer peer, bool compression = false)
        {
            var options = new WebSocketTransportClient.OwnedConnectionOptions(
                peer.Uri,
                Token,
                "OwnedEditorQA",
                new string('a', 40),
                Directory.GetParent(UnityEngine.Application.dataPath).FullName,
                UnityEngine.Application.unityVersion,
                compression
            );
            return new WebSocketTransportClient(null, options);
        }

        [Test]
        public async Task LocalHttp_CancelAndPingControl_SettleActiveRpcBeforeQueuedUnityMutation()
        {
            const string name = "__editor_qa_ws_cancel";
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var settled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Register(name, HandlerInfo.Cooperative(name, async (_, cancellationToken) =>
                {
                    started.TrySetResult(true);
                    try
                    {
                        await Task.Delay(Timeout.Infinite, cancellationToken);
                        return new { unexpected = true };
                    }
                    finally
                    {
                        settled.TrySetResult(cancellationToken.IsCancellationRequested);
                    }
                }));
            using var peer = new OwnedWebSocketPeer(Token);
            using var client = OwnedWebSocket(peer);
            try
            {
                Assert.IsTrue(await client.StartAsync());
                await peer.WaitRegistered(1);
                string activeId = Guid.NewGuid().ToString("D");
                string queuedId = Guid.NewGuid().ToString("D");
                peer.Execute(activeId, name, new JObject());
                Assert.AreSame(started.Task, await Task.WhenAny(started.Task, Task.Delay(10000)));
                peer.Execute(queuedId, EchoCommand, new JObject { ["text"] = "queued after settlement \uD55C\uAE00😀" });
                peer.Send(new JObject { ["type"] = "ping" });
                await peer.Message(m => m.Value<string>("type") == "pong");
                Assert.IsFalse(settled.Task.IsCompleted, "Receive-loop control must respond while actual Unity work remains active.");
                peer.Send(new JObject { ["type"] = "cancel", ["id"] = activeId });
                Assert.AreSame(settled.Task, await Task.WhenAny(settled.Task, Task.Delay(10000)));
                Assert.IsTrue(await settled.Task);
                var cancelled = await peer.Result(activeId);
                Assert.AreEqual("error", cancelled["result"].Value<string>("status"));
                var queued = await peer.Result(queuedId);
                Assert.AreEqual("queued after settlement \uD55C\uAE00😀", queued["result"]["result"].Value<string>("text"));
                Assert.IsTrue(peer.AllAuthHeadersMatch, "The real HTTP upgrade must carry only the synthetic owned launch token.");
                TestContext.WriteLine("LOCALHTTP_CONTROL_PONG_DURING_ACTIVE=true; CANCELLATION_SETTLED=true; QUEUED_RPC=success");
            }
            finally
            {
                await client.StopAsync();
            }
        }

        [Test]
        public async Task LocalHttp_CanceledInFlightWriteReconnectsAndExecutesNextCommandOnce()
        {
            using var peer = new OwnedWebSocketPeer(Token);
            using var client = OwnedWebSocket(peer);
            const string targetCommand = "__editor_qa_blocked_write";
            var calls = new List<string>();
            string payload = new string('x', 6 * 1024 * 1024);
            TaskCompletionSource<bool> entered = null;
            Register(
                targetCommand,
                new HandlerInfo(
                    targetCommand,
                    parameters =>
                    {
                        calls.Add(parameters.Value<string>("request"));
                        entered.TrySetResult(true);
                        return new { payload };
                    },
                    null
                )
            );
            try
            {
                Assert.IsTrue(await client.StartAsync());
                await peer.WaitRegistered(1);
                Task blocked = peer.StopReadingDuringNextLargeMessage();
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var type = typeof(WebSocketTransportClient);
                var work = (ConnectionCommandWork)type.GetField("_commandWork", flags).GetValue(client);
                var writer = (SemaphoreSlim)type.GetField("_sendLock", flags).GetValue(client);
                var original = (WebSocket)type.GetField("_socket", flags).GetValue(client);
                var issued = new List<string>();
                bool canceledWrite = false;
                // A native sender can buffer entire messages after the peer stops
                // reading. Fill its actual capacity; each opaque ID uses a single write.
                for (int attempt = 0; attempt < 8 && original.State == WebSocketState.Open; attempt++)
                {
                    string id = "owned-backpressure-" + attempt;
                    issued.Add(id);
                    entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    peer.Execute(id, targetCommand, new JObject { ["request"] = id });
                    await NativeProgressProbe.AwaitOwned(entered.Task);
                    await NativeProgressProbe.AwaitOwned(blocked);
                    Task drained = work.DrainAsync();
                    var watchdog = System.Diagnostics.Stopwatch.StartNew();
                    while (writer.CurrentCount != 0 && !drained.IsCompleted && watchdog.Elapsed < TimeSpan.FromSeconds(10))
                        await Task.Yield();
                    if (drained.IsCompleted)
                        continue;
                    Assert.AreEqual(0, writer.CurrentCount, "The response must own the socket writer before sending wire cancellation.");
                    peer.Send(new JObject { ["type"] = "cancel", ["id"] = id });
                    canceledWrite = true;
                    await NativeProgressProbe.AwaitOwned(drained);
                }
                Assert.IsTrue(canceledWrite);
                Assert.AreNotEqual(WebSocketState.Open, original.State, "Cancellation must abort the backpressured connection.");
                await peer.WaitRegistered(2);
                string next = Guid.NewGuid().ToString("D");
                peer.Execute(next, EchoCommand, new JObject { ["text"] = "reply after blocked write" });
                Assert.AreEqual("reply after blocked write", (await peer.Result(next))["result"]["result"].Value<string>("text"));
                Assert.IsTrue(work.DrainAsync().IsCompleted);
                Assert.IsTrue(client.IsConnected);
                Assert.AreEqual(2, peer.RegisteredCount);
                CollectionAssert.AreEqual(issued, calls, "Each issued command must run exactly once, including the interrupted delivery.");
            }
            finally
            {
                await client.StopAsync();
            }
        }

        [Test]
        public async Task LocalHttp_ConnectionReset_AutomaticallyRegistersNewSessionAndExecutesUnityRpc()
        {
            using var peer = new OwnedWebSocketPeer(Token);
            using var client = OwnedWebSocket(peer);
            try
            {
                Assert.IsTrue(await client.StartAsync());
                await peer.WaitRegistered(1);
                peer.DropConnection();
                await peer.WaitRegistered(2);
                Assert.IsTrue(client.IsConnected);
                string id = Guid.NewGuid().ToString("D");
                peer.Execute(id, EchoCommand, new JObject { ["text"] = "after reset \uD55C\uAE00😀" });
                var response = await peer.Result(id);
                Assert.AreEqual("after reset \uD55C\uAE00😀", response["result"]["result"].Value<string>("text"));
                Assert.IsTrue(peer.AllAuthHeadersMatch);
                TestContext.WriteLine("LOCALHTTP_AUTOMATIC_RECONNECT_REGISTRATIONS=" + peer.RegisteredCount);
            }
            finally
            {
                await client.StopAsync();
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task LocalHttp_LargeUnicodeChunks_ReassembleExactResultAndNegotiatedGzip(bool compression)
        {
            using var peer = new OwnedWebSocketPeer(Token, compression);
            using var client = OwnedWebSocket(peer, compression);
            try
            {
                Assert.IsTrue(await client.StartAsync());
                await peer.WaitRegistered(1);
                string id = Guid.NewGuid().ToString("D");
                peer.Execute(id, LargeCommand, new JObject());
                var descriptor = await peer.Message(m => m.Value<string>("type") == "result_start" && m.Value<string>("id") == id);
                var response = await peer.Result(id);
                Assert.AreEqual(LargeValue, response["result"]["result"].Value<string>("payload"));
                Assert.AreEqual(LargeValue.Length, response["result"]["result"].Value<int>("characters"));
                Assert.AreEqual(compression ? "gzip" : null, descriptor.Value<string>("encoding"));
                Assert.That(peer.LargestBinaryFrame, Is.LessThanOrEqualTo(64 * 1024));
                Assert.That(descriptor.Value<int>("chunk_count"), Is.GreaterThan(0));
                peer.Send(new JObject { ["type"] = "ping" });
                await peer.Message(m => m.Value<string>("type") == "pong");
                TestContext.WriteLine(
                    "LOCALHTTP_LARGE_ENCODING="
                        + (descriptor.Value<string>("encoding") ?? "identity")
                        + "; WIRE_BYTES="
                        + descriptor.Value<int>("total_bytes")
                        + "; CHUNKS="
                        + descriptor.Value<int>("chunk_count")
                        + "; MAX_BINARY_FRAME="
                        + peer.LargestBinaryFrame
                        + "; EXACT_UNICODE=true; FOLLOWUP_PONG=true"
                );
            }
            finally
            {
                await client.StopAsync();
            }
        }

        private const string LiteralCommand = "__editor_qa_literal_json";
        private const string LiteralPayloadJson =
            "{\"timestamp\":\"2026-10-19T01:02:03.1234567+09:30\","
            + "\"nested\":{\"date\":\"2024-02-29\",\"values\":[\"2031-12-31T23:59:59.7654321Z\",{\"offset\":\"2025-06-07T08:09:10.9876543-04:30\"}]},"
            + "\"unicode\":\"\\uD55C\\uAE00\\uD83D\\uDE00\",\"escaped\":\"quote\\\" slash\\\\ newline\\n tab\\t\","
            + "\"integer\":17,\"number\":1.25,\"boolean\":true,\"nothing\":null}";

        private sealed class LiteralObservation
        {
            public int Invocations;
            public int Thread;
        }

        private LiteralObservation RegisterLiteralEcho(int mainThread)
        {
            var observed = new LiteralObservation();
            // This fixed compact JSON is the closed response oracle, independent of incoming token instances.
            var echo = ParseLiteralObject(LiteralPayloadJson);
            Register(LiteralCommand, new HandlerInfo(LiteralCommand, null, parameters =>
                {
                    observed.Invocations++;
                    observed.Thread = Thread.CurrentThread.ManagedThreadId;
                    Assert.AreEqual(mainThread, observed.Thread, "The authenticated wire request must reach the Editor dispatcher.");
                    AssertLiteralPayload(parameters);
                    return Task.FromResult<object>(echo.DeepClone());
                }));
            return observed;
        }

        private static JObject ParseLiteralObject(string json)
        {
            using var reader = new Newtonsoft.Json.JsonTextReader(new StringReader(json)) { DateParseHandling = Newtonsoft.Json.DateParseHandling.None };
            var value = JObject.Load(reader);
            while (reader.Read()) { }
            return value;
        }

        private static JObject ReadPeerObject(string json, bool preserveJsonStrings) => preserveJsonStrings ? ParseLiteralObject(json) : JObject.Parse(json);

        private static void AssertOrdinalString(JToken value, string expected)
        {
            Assert.IsNotNull(value);
            Assert.AreEqual(JTokenType.String, value.Type);
            Assert.IsTrue(
                string.Equals(expected, value.Value<string>(), StringComparison.Ordinal),
                "Wire JSON string must retain its exact decoded characters."
            );
        }

        private static void AssertLiteralPayload(JObject value)
        {
            Assert.IsNotNull(value);
            CollectionAssert.AreEquivalent(
                new[] { "timestamp", "nested", "unicode", "escaped", "integer", "number", "boolean", "nothing" },
                value.Properties().Select(p => p.Name)
            );
            AssertOrdinalString(value["timestamp"], "2026-10-19T01:02:03.1234567+09:30");
            Assert.AreEqual(JTokenType.Object, value["nested"].Type);
            var nested = (JObject)value["nested"];
            CollectionAssert.AreEquivalent(new[] { "date", "values" }, nested.Properties().Select(p => p.Name));
            AssertOrdinalString(nested["date"], "2024-02-29");
            Assert.AreEqual(JTokenType.Array, nested["values"].Type);
            var values = (JArray)nested["values"];
            Assert.AreEqual(2, values.Count);
            AssertOrdinalString(values[0], "2031-12-31T23:59:59.7654321Z");
            Assert.AreEqual(JTokenType.Object, values[1].Type);
            CollectionAssert.AreEquivalent(new[] { "offset" }, ((JObject)values[1]).Properties().Select(p => p.Name));
            AssertOrdinalString(values[1]["offset"], "2025-06-07T08:09:10.9876543-04:30");
            AssertOrdinalString(value["unicode"], "\uD55C\uAE00\uD83D\uDE00");
            AssertOrdinalString(value["escaped"], "quote\" slash\\ newline\n tab\t");
            Assert.AreEqual(JTokenType.Integer, value["integer"].Type);
            Assert.AreEqual(17, value.Value<int>("integer"));
            Assert.AreEqual(JTokenType.Float, value["number"].Type);
            Assert.AreEqual(1.25, value.Value<double>("number"));
            Assert.AreEqual(JTokenType.Boolean, value["boolean"].Type);
            Assert.IsTrue(value.Value<bool>("boolean"));
            Assert.AreEqual(JTokenType.Null, value["nothing"].Type);
        }

        private static void AssertLiteralResponse(JObject response)
        {
            CollectionAssert.AreEquivalent(new[] { "status", "result" }, response.Properties().Select(p => p.Name));
            AssertOrdinalString(response["status"], "success");
            Assert.AreEqual(JTokenType.Object, response["result"].Type);
            AssertLiteralPayload((JObject)response["result"]);
        }

        private static async Task AwaitOwnedIo(Task operation, Action abort, string label)
        {
            if (await Task.WhenAny(operation, Task.Delay(10000)).ConfigureAwait(false) != operation)
            {
                abort();
                if (await Task.WhenAny(operation, Task.Delay(2000)).ConfigureAwait(false) != operation)
                {
                    _ = operation.ContinueWith(
                        t =>
                        {
                            _ = t.Exception;
                        },
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously
                    );
                    throw new TimeoutException(label + " did not settle after closing its owned connection");
                }
                try
                {
                    await operation.ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    throw new TimeoutException(label + " exceeded its owned I/O deadline", error);
                }
                throw new TimeoutException(label + " exceeded its owned I/O deadline");
            }
            await operation.ConfigureAwait(false);
        }

        private static async Task<T> AwaitOwnedIo<T>(Task<T> operation, Action abort, string label)
        {
            await AwaitOwnedIo((Task)operation, abort, label).ConfigureAwait(false);
            return await operation.ConfigureAwait(false);
        }

        [Test]
        public async Task Stdio_ConnectedAsyncJson_PreservesStringKindsAndExactLiterals()
        {
            int mainThread = Thread.CurrentThread.ManagedThreadId;
            var observed = RegisterLiteralEcho(mainThread);
            using var peer = await StdioPeer.Connect(StartOwned(), Token, preserveJsonStrings: true);
            Assert.IsFalse(string.IsNullOrEmpty(peer.Server));
            Assert.IsFalse(string.IsNullOrEmpty(peer.Session));
            string session = peer.Session;
            AssertLiteralResponse(await peer.Command(LiteralCommand, ParseLiteralObject(LiteralPayloadJson)));
            Assert.AreEqual(1, observed.Invocations);
            Assert.AreEqual(mainThread, observed.Thread);
            Assert.That(await peer.Ping(), Does.Contain("pong"));
            Assert.AreEqual(session, peer.Session, "The same authenticated framed session remains usable.");
            Assert.AreEqual(1, observed.Invocations, "The follow-up ping must not redispatch the echo handler.");
        }

        [Test]
        public async Task LocalHttp_ConnectedAsyncJson_PreservesStringKindsAndExactLiterals()
        {
            int mainThread = Thread.CurrentThread.ManagedThreadId;
            var observed = RegisterLiteralEcho(mainThread);
            using var peer = new OwnedWebSocketPeer(Token, preserveJsonStrings: true);
            using var client = OwnedWebSocket(peer);
            try
            {
                Assert.IsTrue(await AwaitOwnedIo(client.StartAsync(), client.Dispose, "Owned websocket start"));
                await peer.WaitRegistered(1);
                string id = Guid.NewGuid().ToString("D");
                peer.Execute(id, LiteralCommand, ParseLiteralObject(LiteralPayloadJson));
                JObject response = await peer.Result(id);
                CollectionAssert.AreEquivalent(new[] { "type", "id", "result" }, response.Properties().Select(p => p.Name));
                AssertOrdinalString(response["type"], "command_result");
                AssertOrdinalString(response["id"], id);
                Assert.AreEqual(JTokenType.Object, response["result"].Type);
                AssertLiteralResponse((JObject)response["result"]);
                Assert.AreEqual(1, observed.Invocations);
                Assert.AreEqual(mainThread, observed.Thread);
                Assert.IsTrue(peer.AllAuthHeadersMatch, "The owned HTTP upgrade must carry the synthetic token.");
                Assert.AreEqual(1, peer.RegisteredCount);
                Assert.IsTrue(client.IsConnected);
                peer.Send(new JObject { ["type"] = "ping" });
                await peer.Message(message => message.Value<string>("type") == "pong");
                Assert.IsTrue(client.IsConnected);
                Assert.AreEqual(1, observed.Invocations, "A correlated result and subsequent pong use the same connection.");
            }
            finally
            {
                await AwaitOwnedIo(client.StopAsync(), client.Dispose, "Owned websocket stop");
            }
        }

        /// <summary>Independent RFC6455 loopback peer; it owns only its listener and accepted sockets.</summary>
        internal sealed class OwnedWebSocketPeer : IDisposable
        {
            private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
            private readonly object _sendGate = new object();
            private readonly object _connectionGate = new object();
            private readonly ConcurrentQueue<JObject> _messages = new ConcurrentQueue<JObject>();
            private readonly ConcurrentQueue<Dictionary<string, string>> _authRequests = new ConcurrentQueue<Dictionary<string, string>>();
            public Dictionary<string, string>[] AuthRequests => _authRequests.ToArray();
            private readonly List<JObject> _collected = new List<JObject>();
            private readonly string _token;
            private readonly bool _gzip;
            private readonly bool _preserveJsonStrings;
            private readonly Task _acceptTask;
            private readonly List<TcpClient> _ownedClients = new List<TcpClient>();
            private TcpClient _active;
            private NetworkStream _activeStream;
            private volatile bool _disposed;
            private volatile Exception _error;
            private TaskCompletionSource<bool> _stopReadingLargeMessage;
            public Uri Uri { get; }
            public int RegisteredCount;
            public volatile bool AcknowledgeRegistration = true;
            public int LargestBinaryFrame;
            public bool AllAuthHeadersMatch = true;

            public OwnedWebSocketPeer(string token, bool gzip = false, bool preserveJsonStrings = false)
            {
                _token = token;
                _gzip = gzip;
                _preserveJsonStrings = preserveJsonStrings;
                _listener.Start();
                Uri = new Uri("ws://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port + "/owned-editor-qa");
                Assert.That(Uri.Port, Is.Not.EqualTo(6400).And.Not.EqualTo(6401));
                TestContext.WriteLine("OWNED_LOCALHTTP_ENDPOINT=" + Uri);
                _acceptTask = Task.Run(AcceptLoop);
            }

            private void AcceptLoop()
            {
                while (!_disposed)
                {
                    try
                    {
                        var client = _listener.AcceptTcpClient();
                        if (_preserveJsonStrings)
                            client.SendTimeout = 5000;
                        lock (_connectionGate)
                        {
                            _ownedClients.Add(client);
                            _active = client;
                            _activeStream = client.GetStream();
                        }
                        _ = Task.Run(() => ReadConnection(client));
                    }
                    catch (Exception e)
                    {
                        if (!_disposed)
                            _error = e;
                        return;
                    }
                }
            }

            private void ReadConnection(TcpClient client)
            {
                try
                {
                    var stream = client.GetStream();
                    var header = new StringBuilder();
                    while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                    {
                        int b = stream.ReadByte();
                        if (b < 0)
                            throw new EndOfStreamException();
                        header.Append((char)b);
                        if (header.Length > 16384)
                            throw new InvalidDataException("Oversized upgrade");
                    }
                    var headers = header
                        .ToString()
                        .Split(new[] { "\r\n" }, StringSplitOptions.None)
                        .Where(line => line.Contains(":"))
                        .ToDictionary(
                            line => line.Substring(0, line.IndexOf(':')).Trim(),
                            line => line.Substring(line.IndexOf(':') + 1).Trim(),
                            StringComparer.OrdinalIgnoreCase
                        );
                    // Header spelling is defined by the production local-auth protocol.
                    _authRequests.Enqueue(headers);
                    AllAuthHeadersMatch &= headers.TryGetValue("X-Unity-MCP-Token", out string suppliedToken) && suppliedToken == _token;
                    using var sha = SHA1.Create();
                    string accept = Convert.ToBase64String(
                        sha.ComputeHash(Encoding.ASCII.GetBytes(headers["Sec-WebSocket-Key"] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"))
                    );
                    byte[] upgrade = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n"
                    );
                    lock (_sendGate)
                        stream.Write(upgrade, 0, upgrade.Length);
                    var transfers = new Dictionary<string, Transfer>();
                    using var fragments = new MemoryStream();
                    int fragmentOpcode = 0;
                    while (!_disposed)
                    {
                        byte[] prefix = ReadExact(stream, 2);
                        int opcode = prefix[0] & 15;
                        bool final = (prefix[0] & 128) != 0;
                        int length = prefix[1] & 127;
                        if (length == 126)
                        {
                            var size = ReadExact(stream, 2);
                            length = size[0] * 256 + size[1];
                        }
                        else if (length == 127)
                        {
                            var size = ReadExact(stream, 8);
                            length = checked((int)IPAddress.NetworkToHostOrder(BitConverter.ToInt64(size, 0)));
                        }
                        if (length < 0 || length > 8 * 1024 * 1024)
                            throw new InvalidDataException("Oversized owned websocket frame");
                        byte[] mask = (prefix[1] & 128) != 0 ? ReadExact(stream, 4) : null;
                        if (opcode == 1 && length >= 65536 && Interlocked.Exchange(ref _stopReadingLargeMessage, null) is { } blocked)
                        {
                            ReadExact(stream, 1);
                            blocked.TrySetResult(true);
                            // Keep the accepted socket open and stop draining its receive buffer.
                            return;
                        }
                        byte[] payload = ReadExact(stream, length);
                        if (mask != null)
                            for (int i = 0; i < payload.Length; i++)
                                payload[i] ^= mask[i % 4];
                        if (opcode == 8)
                            return;
                        if (opcode == 9)
                        {
                            SendFrame(stream, 10, payload);
                            continue;
                        }
                        if (opcode == 10)
                            continue;
                        if (opcode != 0)
                        {
                            fragmentOpcode = opcode;
                            fragments.SetLength(0);
                        }
                        fragments.Write(payload, 0, payload.Length);
                        if (!final)
                            continue;
                        payload = fragments.ToArray();
                        fragments.SetLength(0);
                        if (fragmentOpcode == 2)
                        {
                            LargestBinaryFrame = Math.Max(LargestBinaryFrame, payload.Length);
                            if (payload.Length < 44 || Encoding.ASCII.GetString(payload, 0, 4) != "ULR1")
                                throw new InvalidDataException("Invalid chunk header");
                            string id = Encoding.ASCII.GetString(payload, 4, 36);
                            var transfer = transfers[id];
                            int offset = payload[40] * 16777216 + payload[41] * 65536 + payload[42] * 256 + payload[43];
                            if (offset != transfer.Offset || offset + payload.Length - 44 > transfer.Data.Length)
                                throw new InvalidDataException("Invalid chunk offset");
                            Buffer.BlockCopy(payload, 44, transfer.Data, offset, payload.Length - 44);
                            transfer.Offset += payload.Length - 44;
                            transfer.Chunks++;
                            if (transfer.Offset == transfer.Data.Length)
                            {
                                if (transfer.Chunks != transfer.Descriptor.Value<int>("chunk_count"))
                                    throw new InvalidDataException("Invalid chunk count");
                                byte[] decoded = transfer.Data;
                                if (transfer.Descriptor.Value<string>("encoding") == "gzip")
                                {
                                    using var compressed = new MemoryStream(decoded);
                                    using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
                                    using var result = new MemoryStream();
                                    gzip.CopyTo(result);
                                    decoded = result.ToArray();
                                    if (decoded.Length != transfer.Descriptor.Value<int>("decoded_bytes"))
                                        throw new InvalidDataException("Invalid decoded size");
                                }
                                _messages.Enqueue(ReadPeerObject(Encoding.UTF8.GetString(decoded), _preserveJsonStrings));
                                transfers.Remove(id);
                            }
                        }
                        else if (fragmentOpcode == 1)
                        {
                            var message = ReadPeerObject(Encoding.UTF8.GetString(payload), _preserveJsonStrings);
                            _messages.Enqueue(message);
                            if (message.Value<string>("type") == "register")
                            {
                                int generation = Interlocked.Increment(ref RegisteredCount);
                                if (!AcknowledgeRegistration)
                                    continue;
                                var capabilities = new JArray("large_result_v1", "command_cancel_v1");
                                if (_gzip)
                                    capabilities.Add("large_result_gzip_v1");
                                SendFrame(
                                    stream,
                                    1,
                                    Encoding.UTF8.GetBytes(
                                        new JObject
                                        {
                                            ["type"] = "registered",
                                            ["session_id"] = "owned-editor-session-" + generation,
                                            ["capabilities"] = capabilities,
                                        }.ToString(Newtonsoft.Json.Formatting.None)
                                    )
                                );
                            }
                            if (message.Value<string>("type") == "result_start")
                            {
                                int total = message.Value<int>("total_bytes");
                                if (total <= 0 || total > 8 * 1024 * 1024)
                                    throw new InvalidDataException("Invalid transfer size");
                                transfers.Add(message.Value<string>("id"), new Transfer { Descriptor = message, Data = new byte[total] });
                            }
                        }
                    }
                }
                catch (IOException) { }
                catch (SocketException) { }
                catch (ObjectDisposedException) { }
                catch (Exception e)
                {
                    if (!_disposed)
                        _error = e;
                }
            }

            private sealed class Transfer
            {
                public JObject Descriptor;
                public byte[] Data;
                public int Offset;
                public int Chunks;
            }

            private static byte[] ReadExact(NetworkStream stream, int length)
            {
                var result = new byte[length];
                for (int at = 0; at < length; )
                {
                    int read = stream.Read(result, at, length - at);
                    if (read == 0)
                        throw new EndOfStreamException();
                    at += read;
                }
                return result;
            }

            private void SendFrame(NetworkStream stream, int opcode, byte[] payload)
            {
                if (payload.Length > 65535)
                    throw new InvalidOperationException("Owned server control frame is too large");
                lock (_sendGate)
                {
                    stream.WriteByte((byte)(128 | opcode));
                    if (payload.Length < 126)
                        stream.WriteByte((byte)payload.Length);
                    else
                    {
                        stream.WriteByte(126);
                        stream.WriteByte((byte)(payload.Length >> 8));
                        stream.WriteByte((byte)payload.Length);
                    }
                    stream.Write(payload, 0, payload.Length);
                }
            }

            public void Send(JObject message)
            {
                NetworkStream stream;
                lock (_connectionGate)
                    stream = _activeStream;
                SendFrame(stream, 1, Encoding.UTF8.GetBytes(message.ToString(Newtonsoft.Json.Formatting.None)));
            }

            public void Execute(string id, string name, JObject parameters) =>
                Send(
                    new JObject
                    {
                        ["type"] = "execute",
                        ["id"] = id,
                        ["name"] = name,
                        ["params"] = parameters,
                        ["timeout"] = 30,
                    }
                );

            public async Task WaitRegistered(int count)
            {
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (RegisteredCount < count)
                {
                    Check();
                    if (DateTime.UtcNow >= deadline)
                        throw new TimeoutException("Owned websocket registration");
                    await Task.Delay(10);
                }
                await Task.Delay(100);
            }

            public async Task<JObject> Message(Func<JObject, bool> predicate)
            {
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (true)
                {
                    Check();
                    while (_messages.TryDequeue(out var message))
                        _collected.Add(message);
                    var result = _collected.FirstOrDefault(predicate);
                    if (result != null)
                    {
                        _collected.Remove(result);
                        return result;
                    }
                    if (DateTime.UtcNow >= deadline)
                        throw new TimeoutException("Owned websocket expected message");
                    await Task.Delay(10);
                }
            }

            public Task<JObject> Result(string id) => Message(m => m.Value<string>("type") == "command_result" && m.Value<string>("id") == id);

            private void Check()
            {
                if (_error != null)
                    throw new InvalidOperationException("Owned peer failure", _error);
            }

            public void DropConnection()
            {
                lock (_connectionGate)
                {
                    _active.Client.LingerState = new LingerOption(true, 0);
                    _active.Close();
                }
            }

            public Task StopReadingDuringNextLargeMessage()
            {
                lock (_connectionGate)
                    _active.ReceiveBufferSize = 4096;
                var blocked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Interlocked.Exchange(ref _stopReadingLargeMessage, blocked);
                return blocked.Task;
            }

            public void Dispose()
            {
                _disposed = true;
                _listener.Stop();
                lock (_connectionGate)
                    foreach (var client in _ownedClients)
                        client.Dispose();
                _acceptTask.Wait(TimeSpan.FromSeconds(1));
            }
        }

        internal sealed class StdioPeer : IDisposable
        {
            private readonly TcpClient _client;
            private readonly bool _preserveJsonStrings;
            public string Server { get; private set; }
            public string Session { get; private set; }

            private StdioPeer(TcpClient client, bool preserveJsonStrings)
            {
                _client = client;
                _preserveJsonStrings = preserveJsonStrings;
            }

            public static async Task<StdioPeer> Connect(int port, string token, bool preserveJsonStrings = false)
            {
                var client = new TcpClient();
                try
                {
                    var peer = new StdioPeer(client, preserveJsonStrings);
                    await peer.Io(client.ConnectAsync(IPAddress.Loopback, port), "connect").ConfigureAwait(false);
                    string banner = await peer.Io(ReadLine(client.GetStream()), "authentication banner").ConfigureAwait(false);
                    Assert.That(banner, Does.StartWith("WELCOME UNITY-MCP 2 FRAMING=1 AUTH=HMAC-SHA256 "));
                    var values = banner.Split(' ').Where(part => part.Contains("=")).ToDictionary(part => part.Split('=')[0], part => part.Split('=')[1]);
                    peer.Server = values["SERVER"];
                    string challenge = values["CHALLENGE"];
                    string nonce = Hex(RandomBytes(32));
                    string clientProof = Proof(token, "unity-mcp-stdio-v2\nclient\n" + peer.Server + "\n" + challenge + "\n" + nonce);
                    await peer.Io(
                            WriteFrame(
                                client.GetStream(),
                                Encoding.UTF8.GetBytes(
                                    new JObject
                                    {
                                        ["type"] = "authenticate",
                                        ["version"] = 2,
                                        ["client_nonce"] = nonce,
                                        ["proof"] = clientProof,
                                    }.ToString(Newtonsoft.Json.Formatting.None)
                                )
                            ),
                            "authentication proof"
                        )
                        .ConfigureAwait(false);
                    var ack = JObject.Parse(
                        Encoding.UTF8.GetString(await peer.Io(ReadFrame(client.GetStream()), "authentication acknowledgement").ConfigureAwait(false))
                    );
                    Assert.AreEqual("authenticated", ack.Value<string>("type"));
                    Assert.AreEqual(2, ack.Value<int>("version"));
                    peer.Session = ack.Value<string>("session_id");
                    Assert.AreEqual(
                        Proof(token, "unity-mcp-stdio-v2\nserver\n" + peer.Server + "\n" + challenge + "\n" + nonce + "\n" + peer.Session),
                        ack.Value<string>("proof")
                    );
                    return peer;
                }
                catch
                {
                    client.Dispose();
                    throw;
                }
            }

            private static byte[] RandomBytes(int length)
            {
                var result = new byte[length];
                using var random = RandomNumberGenerator.Create();
                random.GetBytes(result);
                return result;
            }

            private static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();

            private static string Proof(string token, string transcript)
            {
                using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(token));
                return Hex(hmac.ComputeHash(Encoding.ASCII.GetBytes(transcript)));
            }

            public async Task<string> Ping()
            {
                await Io(WriteFrame(_client.GetStream(), Encoding.UTF8.GetBytes("ping")), "ping write").ConfigureAwait(false);
                return Encoding.UTF8.GetString(await Io(ReadFrame(_client.GetStream()), "ping response").ConfigureAwait(false));
            }

            public async Task<JObject> Command(string name, JObject parameters)
            {
                await Io(
                        WriteFrame(
                            _client.GetStream(),
                            Encoding.UTF8.GetBytes(new JObject { ["type"] = name, ["params"] = parameters }.ToString(Newtonsoft.Json.Formatting.None))
                        ),
                        "command write"
                    )
                    .ConfigureAwait(false);
                return ReadPeerObject(
                    Encoding.UTF8.GetString(await Io(ReadFrame(_client.GetStream()), "command response").ConfigureAwait(false)),
                    _preserveJsonStrings
                );
            }

            private Task Io(Task operation, string label) => _preserveJsonStrings ? AwaitOwnedIo(operation, Dispose, "Owned stdio " + label) : operation;

            private Task<T> Io<T>(Task<T> operation, string label) =>
                _preserveJsonStrings ? AwaitOwnedIo(operation, Dispose, "Owned stdio " + label) : operation;

            internal static async Task<string> ReadLine(NetworkStream stream)
            {
                var result = new StringBuilder();
                while (true)
                {
                    var bytes = await Exact(stream, 1).ConfigureAwait(false);
                    if (bytes[0] == 10)
                        return result.ToString();
                    result.Append((char)bytes[0]);
                    if (result.Length > 1024)
                        throw new InvalidDataException("Oversized authentication banner");
                }
            }

            internal static async Task WriteFrame(NetworkStream stream, byte[] payload)
            {
                byte[] header = BitConverter.GetBytes(IPAddress.HostToNetworkOrder((long)payload.Length));
                await stream.WriteAsync(header, 0, header.Length).ConfigureAwait(false);
                await stream.WriteAsync(payload, 0, payload.Length).ConfigureAwait(false);
            }

            private static async Task<byte[]> ReadFrame(NetworkStream stream)
            {
                var header = await Exact(stream, 8).ConfigureAwait(false);
                int length = checked((int)IPAddress.NetworkToHostOrder(BitConverter.ToInt64(header, 0)));
                if (length < 0 || length > 8 * 1024 * 1024)
                    throw new InvalidDataException("Unexpected owned frame size");
                return await Exact(stream, length).ConfigureAwait(false);
            }

            private static async Task<byte[]> Exact(NetworkStream stream, int length)
            {
                var result = new byte[length];
                int at = 0;
                while (at < length)
                {
                    var read = stream.ReadAsync(result, at, length - at);
                    if (await Task.WhenAny(read, Task.Delay(10000)).ConfigureAwait(false) != read)
                        throw new TimeoutException("Owned peer read deadline");
                    int count = await read.ConfigureAwait(false);
                    if (count == 0)
                        throw new EndOfStreamException("Owned peer closed");
                    at += count;
                }
                return result;
            }

            public void Dispose()
            {
                _client.Dispose();
            }
        }
    }
}

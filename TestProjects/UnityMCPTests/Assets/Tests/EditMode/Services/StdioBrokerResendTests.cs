using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Services.Transport;
using MCPForUnity.Editor.Services.Transport.Transports;
using MCPForUnity.Editor.Tools;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace MCPForUnityTests.Editor.Services
{
    /// <summary>
    /// In-flight retry reuse requires negotiated request identity. Independent legacy requests
    /// remain distinct, and a disconnected legacy owner's identical payload has an ambiguous outcome.
    /// </summary>
    [TestFixture]
    [Parallelizable(ParallelScope.None)]
    public class StdioBrokerResendTests
    {
        private const int ReadTimeoutMs = 10000;

        [Test]
        public async Task PreparedInput_DispatchesTheIngressParametersWithoutReparsing()
        {
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
            string name = "__stdio_prepared_" + Guid.NewGuid().ToString("N");
            string payload =
                "{\"TYPE\":\"discarded\",\"type\":\"discarded_again\",\"TYPE\":\""
                + name
                + "\",\"params\":{\"when\":\"2026-10-19T01:02:03Z\",\"text\":\"한글\",\"value\":1,\"value\":2}}";
            var input = StdioBridgeHost.PrepareCommandInput(payload);
            Assert.IsTrue(input.IsValidJson);
            Assert.IsNull(input.Error);
            Assert.AreEqual(name, input.Command.type);
            JObject expectedParameters = input.Command.@params;
            JObject receivedParameters = null;
            using var handlers = new ProgressHandlerScope();
            handlers.Set(
                name,
                new HandlerInfo(
                    name,
                    parameters =>
                    {
                        receivedParameters = parameters;
                        return new { done = true };
                    },
                    null
                )
            );
            var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var queued = new QueuedCommand
            {
                CommandJson = payload,
                Input = input,
                TimeoutMs = 300000,
                Tcs = result,
            };
            typeof(StdioBridgeHost).GetMethod("ExecuteQueuedCommand", flags).Invoke(null, new object[] { Guid.NewGuid().ToString("N"), queued });
            await NativeProgressProbe.AwaitOwned(result.Task);
            Assert.That(await result.Task, Does.Contain("done"));
            Assert.AreSame(expectedParameters, receivedParameters, "The Editor dispatcher must reuse the input prepared at ingress.");
            Assert.AreEqual(JTokenType.String, receivedParameters["when"].Type);
            Assert.AreEqual("2026-10-19T01:02:03Z", (string)receivedParameters["when"]);
            Assert.AreEqual("한글", (string)receivedParameters["text"]);
            Assert.AreEqual(2, (int)receivedParameters["value"]);
        }

        [TestCase("null", false)]
        [TestCase("5", false)]
        [TestCase("{", false)]
        [TestCase("{} {}", false)]
        [TestCase("{}/*tail*/", false)]
        [TestCase("[]", true)]
        [TestCase("{\"type\":\"x\",\"params\":[]}", true)]
        public void PreparedInput_PreservesLegacyJsonClassification(string payload, bool validJson)
        {
            Assert.AreEqual(validJson, StdioBridgeHost.PrepareCommandInput(payload).IsValidJson);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ResumeDeadline_UsesOneEndpointAcrossAdmission(bool progress)
        {
            // A prelude consumed one second; journal admission then takes six seconds.
            long receivedAt = progress ? 1000 : 2000;
            long endpoint = StdioBridgeHost.ResumeDeadlineAtMs(receivedAt, 30000, 2000, 1002000, 1010000);
            Assert.AreEqual(10000, endpoint);
            Assert.AreEqual(2000, StdioBridgeHost.RemainingUntilMs(endpoint, 8000));
            Assert.AreEqual(1, StdioBridgeHost.RemainingUntilMs(endpoint, 9999));
            Assert.AreEqual(0, StdioBridgeHost.RemainingUntilMs(endpoint, 10000));
            Assert.AreEqual(receivedAt + 5000, StdioBridgeHost.ResumeDeadlineAtMs(receivedAt, 5000, 2000, 1002000, 1010000));
        }

        [TestCase(false, false, false)]
        [TestCase(true, false, false)]
        [TestCase(false, true, false)]
        [TestCase(true, true, false)]
        [TestCase(false, false, true)]
        public async Task ResumeQueue_DispatchesOnlyBeforeDeadlineAfterDelayedAdmission(bool progress, bool expired, bool legacy)
        {
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            string name = "__stdio_resume_deadline_" + Guid.NewGuid().ToString("N");
            var host = typeof(StdioBridgeHost);
            var uptime = (System.Diagnostics.Stopwatch)host.GetField("_uptime", flags).GetValue(null);
            using var handlers = new ProgressHandlerScope();
            int calls = 0;
            string stored = null;
            long wallClock = 1000;
            bool advanceOnWrite = false;
            var journal = new CommandResumeJournal(
                () => stored,
                value =>
                {
                    stored = value;
                    if (advanceOnWrite)
                    {
                        wallClock += expired ? 10001 : 6000;
                        advanceOnWrite = false;
                    }
                },
                () => wallClock
            );
            var request = new JObject
            {
                ["version"] = 1,
                ["invocation_id"] = Guid.NewGuid().ToString("N"),
                ["editor_session_id"] = journal.SessionId,
                ["deadline_unix_ms"] = 11000,
                ["action"] = "new",
            };
            handlers.Set(
                name,
                new HandlerInfo(
                    name,
                    _ =>
                    {
                        calls++;
                        return new { done = true };
                    },
                    null
                )
            );
            long beforeAdmission = uptime.ElapsedMilliseconds - (expired ? 10001 : 6000);
            long deadline = StdioBridgeHost.ResumeDeadlineAtMs(beforeAdmission, 300000, beforeAdmission, wallClock, 11000);
            // Zero denotes an unbounded legacy queue item, even when uptime just started.
            if (expired && deadline == 0)
                deadline = -1;
            CommandResumeJournal.Admission admission = null;
            if (!legacy)
            {
                advanceOnWrite = true;
                admission = journal.Admit(request, name, new JObject());
                Assert.IsNotNull(admission.Ticket);
            }
            var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var command = new Command
            {
                type = name,
                @params = new JObject(),
                resume = legacy ? null : request,
                ResumeTicket = admission?.Ticket,
            };
            var queued = new QueuedCommand
            {
                CommandJson = "{\"type\":\"" + name + "\"}",
                Input = StdioBridgeHost.PrepareCommandInput("{\"type\":\"" + name + "\"}"),
                ResumeCommand = command,
                ResponseBinding = command,
                Tcs = result,
                TimeoutMs = 300000,
                AdmittedAtMs = beforeAdmission,
                DeadlineAtMs = legacy ? 0 : deadline,
                Progress = progress ? new CommandProgressBuffer() : null,
            };
            host.GetMethod("ExecuteQueuedCommand", flags).Invoke(null, new object[] { Guid.NewGuid().ToString("N"), queued });
            await NativeProgressProbe.AwaitOwned(result.Task);
            Assert.AreEqual(expired ? 0 : 1, calls);
            Assert.That(await result.Task, Does.Contain(expired ? "timed out" : "done"));
            if (expired)
                StringAssert.IsMatch(@"timed out after 1\d{4} ms\b", await result.Task);
        }

        [TestCase("{\"type\":\"blender_bridge\",\"params\":{\"timeout_seconds\":900}}", 300000, 930000)]
        [TestCase("{\"type\":\"blender_bridge\",\"params\":{\"timeoutSeconds\":900}}", 300000, 930000)]
        [TestCase("{\"type\":\"blender_bridge\",\"params\":{\"timeout_seconds\":999999}}", 300000, 86430000)]
        [TestCase("{\"type\":\"blender_bridge\",\"params\":{\"timeout_seconds\":900}}", 1200000, 1200000)]
        [TestCase("{\"type\":\"blender_bridge\",\"params\":{\"timeout_seconds\":1}}", 1000, 35000)]
        [TestCase("{\"type\":\"blender_bridge\",\"params\":{\"timeout_seconds\":2147483648}}", 1000, 210000)]
        [TestCase("{\"type\":\"blender_bridge\",\"params\":{\"timeout_seconds\":900.5}}", 1000, 210000)]
        [TestCase("{\"type\":\"blender_bridge\"}", 1000, 210000)]
        [TestCase("{\"type\":\"manage_scene\",\"params\":{\"timeout_seconds\":900}}", 300000, 900000)]
        [TestCase("invalid json", 300000, 300000)]
        [TestCase("{\"type\":[]}", 300000, 300000)]
        public void CommandTimeout_UsesBoundedOperationBudget(string payload, int baseline, int expected)
        {
            Assert.AreEqual(expected, StdioBridgeHost.ResolveCommandTimeoutMs(payload, baseline));
        }

        [Test, SetCulture("de-DE")]
        public void TimeoutReadsTheOriginalNumericToken()
        {
            Assert.AreEqual(16750, StdioBridgeHost.ResolveCommandTimeoutMs("{\"type\":\"manage_scene\",\"params\":{\"timeout_seconds\":16.75}}", 1000));
        }

        [Test]
        public void IsBrokerResend_SamePayloadFromAnotherConnection_IsAResend()
        {
            object first = new object();
            object second = new object();

            Assert.IsTrue(
                StdioBridgeHost.IsBrokerResend("{\"type\":\"a\"}", first, "{\"type\":\"a\"}", second),
                "raw equality is only a collision candidate, never proof of retry intent"
            );
        }

        [Test]
        public void IsBrokerResend_SameConnection_IsNotAResend()
        {
            object connection = new object();

            Assert.IsFalse(
                StdioBridgeHost.IsBrokerResend("{\"type\":\"a\"}", connection, "{\"type\":\"a\"}", connection),
                "one connection handles commands sequentially, so identical payloads are distinct requests"
            );
        }

        [Test]
        public void IsBrokerResend_DifferentPayload_IsNotAResend()
        {
            Assert.IsFalse(
                StdioBridgeHost.IsBrokerResend("{\"type\":\"a\"}", new object(), "{\"type\":\"b\"}", new object()),
                "different work must never be collapsed"
            );
        }

        [Test]
        public void IsBrokerResend_UnknownOwner_IsNotAResend()
        {
            Assert.IsFalse(
                StdioBridgeHost.IsBrokerResend("{\"type\":\"a\"}", null, "{\"type\":\"a\"}", new object()),
                "a command with no recorded owner cannot be proven to be a resend"
            );
            Assert.IsFalse(
                StdioBridgeHost.IsBrokerResend("{\"type\":\"a\"}", new object(), "{\"type\":\"a\"}", null),
                "an incoming command with no owner cannot be proven to be a resend"
            );
        }

        [TestCase(false, false, false, "Distinct")]
        [TestCase(true, false, false, "AmbiguousLegacyOutcome")]
        [TestCase(false, true, true, "ExistingRequest")]
        [TestCase(true, true, true, "ExistingRequest")]
        [TestCase(true, true, false, "Distinct")]
        public void RetryIdentity_NeverInfersIntentFromIndependentLegacyPayloads(bool disconnected, bool bound, bool sameNonce, string expected)
        {
            using var connection = new CancellationTokenSource();
            using var command = new CancellationTokenSource();
            if (disconnected)
                connection.Cancel();
            command.Cancel(); // A command timeout is not a connection identity change.
            var queued = new QueuedCommand
            {
                CommandJson = "exact bytes",
                Owner = new object(),
                ConnectionCancellation = connection.Token,
                OwnerCancellation = command.Token,
                RequestNonce = bound ? "nonce-original" : null,
            };
            Assert.AreEqual(
                expected,
                StdioBridgeHost
                    .ClassifyBrokerRequest(queued, "exact bytes", new object(), bound ? (sameNonce ? "nonce-original" : "nonce-other") : null)
                    .ToString()
            );
            Assert.AreEqual(
                StdioBridgeHost.BrokerRequestDisposition.Distinct,
                StdioBridgeHost.ClassifyBrokerRequest(queued, "different bytes", new object(), queued.RequestNonce)
            );
        }

        [Test]
        public void ProgressBusinessIdentity_PreservesLiteralStringsAndExactBytes()
        {
            string business = "{\"type\":\"batch_execute\",\"params\":{\"text\":\"2026-10-19T01:02:03Z\",\"commands\":[]}}";
            object original = new object(),
                replacement = new object();
            Assert.IsTrue(StdioBridgeHost.IsBrokerResend(business, original, business, replacement));
            Assert.IsFalse(StdioBridgeHost.IsBrokerResend(business, original, business, original));
            Assert.IsFalse(StdioBridgeHost.IsBrokerResend(business, original, business, null));
        }

        [Test]
        public void ProgressBusinessIdentity_DoesNotNormalizeWhitespaceOrPropertyOrder()
        {
            const string business = "{\"type\":\"batch_execute\",\"params\":{\"commands\":[]}}";
            object original = new object(),
                replacement = new object();
            Assert.IsFalse(StdioBridgeHost.IsBrokerResend(business, original, "{ \"type\":\"batch_execute\",\"params\":{\"commands\":[]}}", replacement));
            Assert.IsFalse(StdioBridgeHost.IsBrokerResend(business, original, "{\"params\":{\"commands\":[]},\"type\":\"batch_execute\"}", replacement));
        }

        [Test]
        public async Task ProgressIdentifiedResend_KeepsOriginalOwnerAndDoesNotAttachNewObserver()
        {
            const string firstName = "__core06_broker_first",
                secondName = "__core06_broker_second";
            int firstCalls = 0,
                secondCalls = 0;
            var release = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var settled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var handlers = new ProgressHandlerScope();
            using var enabled = NativeProgressProbe.EnableTools("batch_execute");
            handlers.Set(
                firstName,
                new HandlerInfo(
                    firstName,
                    _ =>
                    {
                        firstCalls++;
                        return new { done = true };
                    },
                    null
                )
            );
            handlers.Set(secondName, new HandlerInfo(secondName, null, async _ =>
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
            using var host = new StdioBridgeReconnectTests.TimingHostScope(_ => Task.FromResult<object>(new { unused = true }));
            var batch = new JObject
            {
                ["type"] = "batch_execute",
                ["arbitration"] = new JObject
                {
                    ["version"] = 1,
                    ["request_nonce"] = Guid.NewGuid().ToString("N"),
                    ["instance_generation"] = NativeCommandArbitrator.Shared.Generation,
                },
                ["params"] = new JObject { ["commands"] = new JArray(new JObject { ["tool"] = firstName }, new JObject { ["tool"] = secondName }) },
            };
            NativeProgressProbe.RequireBatchCapacity((JObject)batch["params"]);
            string original = batch.ToString(Formatting.None);
            string firstId = Guid.NewGuid().ToString("D"),
                secondId = Guid.NewGuid().ToString("D");
            TcpClient first = null,
                second = null;
            try
            {
                var connectFirst = host.Track(
                    Task.Run(() =>
                        StdioBridgeReconnectTests.ConnectProgressPeer(
                            host.Port,
                            host.Token,
                            new JArray("command_progress_v1", NativeCommandArbitrator.Capability),
                            out _
                        )
                    )
                );
                await NativeProgressProbe.AwaitOwned(connectFirst);
                first = await connectFirst;
                var sendFirst = host.Track(
                    Task.Run(() =>
                    {
                        StdioBridgeReconnectTests.SendFrame(first.GetStream(), StdioBridgeReconnectTests.ProgressPrelude(firstId));
                        StdioBridgeReconnectTests.SendFrame(first.GetStream(), Encoding.UTF8.GetBytes(original));
                        return true;
                    })
                );
                await NativeProgressProbe.AwaitOwned(sendFirst);
                await NativeProgressProbe.AwaitOwned(entered.Task);
                var progress = host.Track(Task.Run(() => StdioBridgeReconnectTests.ReadFrame(first.GetStream(), ReadTimeoutMs)));
                await NativeProgressProbe.AwaitOwned(progress);
                StdioBridgeReconnectTests.AssertProgressPayload(await progress, firstId, 1);
                Assert.IsFalse(settled.Task.IsCompleted);
                var before = FindProgressQueued(original);
                object originalProgress = before.Progress;
                object originalOwner = before.Owner;
                object originalTcs = before.Tcs;
                Assert.IsNotNull(originalProgress);
                Assert.AreEqual(firstId, before.ProgressId);
                var connectSecond = host.Track(
                    Task.Run(() =>
                        StdioBridgeReconnectTests.ConnectProgressPeer(
                            host.Port,
                            host.Token,
                            new JArray("command_progress_v1", NativeCommandArbitrator.Capability),
                            out _
                        )
                    )
                );
                await NativeProgressProbe.AwaitOwned(connectSecond);
                second = await connectSecond;
                var sendSecond = host.Track(
                    Task.Run(() =>
                    {
                        StdioBridgeReconnectTests.SendFrame(second.GetStream(), StdioBridgeReconnectTests.ProgressPrelude(secondId));
                        StdioBridgeReconnectTests.SendFrame(second.GetStream(), Encoding.UTF8.GetBytes(original));
                        return true;
                    })
                );
                await NativeProgressProbe.AwaitOwned(sendSecond);
                // This owned state changes only after validated in-flight result association,
                // independently of global diagnostic settings or incoming socket-buffer timing.
                await AwaitIdentifiedResponseWaiters(before, 1);
                var after = FindProgressQueued(original);
                Assert.AreSame(before, after);
                Assert.AreSame(originalOwner, after.Owner);
                Assert.AreSame(originalTcs, after.Tcs);
                Assert.AreSame(originalProgress, after.Progress);
                Assert.AreEqual(firstId, after.ProgressId);
                Assert.AreNotEqual(secondId, after.ProgressId);
                Assert.IsFalse(settled.Task.IsCompleted);
                Assert.AreEqual(1, firstCalls);
                Assert.AreEqual(1, secondCalls);
                var readSecond = host.Track(Task.Run(() => StdioBridgeReconnectTests.ReadFrame(second.GetStream(), ReadTimeoutMs)));
                release.TrySetResult(new { done = true });
                await NativeProgressProbe.AwaitOwned(settled.Task);
                await NativeProgressProbe.AwaitOwned(readSecond);
                byte[] body = await readSecond;
                Assert.IsNotNull(body);
                Assert.IsFalse(StdioBridgeReconnectTests.HasProgressPrefix(body), "The identified retry cannot subscribe to original work's progress.");
                var response = JObject.Parse(Encoding.UTF8.GetString(body));
                Assert.AreEqual("started", response.SelectToken("native_arbitration.disposition").Value<string>());
                Assert.AreEqual("success", response.SelectToken("payload.status").Value<string>());
                await AwaitIdentifiedResponseWaiters(before, 0);
            }
            finally
            {
                release.TrySetResult(new { done = true });
                if (entered.Task.IsCompleted)
                    await NativeProgressProbe.AwaitOwned(settled.Task);
                first?.Dispose();
                second?.Dispose();
                await StdioBridgeReconnectTests.AwaitProgressQueueEmpty();
            }
            Assert.AreEqual(1, firstCalls);
            Assert.AreEqual(1, secondCalls);
        }

        private static async Task AwaitIdentifiedResponseWaiters(QueuedCommand command, int expected)
        {
            var deadline = System.Diagnostics.Stopwatch.StartNew();
            while (Volatile.Read(ref command.IdentifiedResponseWaiters) != expected && deadline.ElapsedMilliseconds < 5000)
                await Task.Delay(10);
            Assert.AreEqual(
                expected,
                Volatile.Read(ref command.IdentifiedResponseWaiters),
                "The exact identified attempt's result waiter must be observed and then retired."
            );
        }

        internal static QueuedCommand FindProgressQueued(string business)
        {
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
            object gate = typeof(StdioBridgeHost).GetField("lockObj", flags).GetValue(null);
            var queue = (IDictionary)typeof(StdioBridgeHost).GetField("commandQueue", flags).GetValue(null);
            lock (gate)
            {
                var matching = queue.Values.Cast<QueuedCommand>().Where(item => item.CommandJson == business).ToArray();
                Assert.AreEqual(1, matching.Length, "Capture the unique actual queued invocation while its real child is held.");
                return matching.Single();
            }
        }
    }
}

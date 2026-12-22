using System;
using System.Collections;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Services.Transport;
using MCPForUnity.Editor.Tools;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace MCPForUnityTests.Editor.Services
{
    public class CommandResumeDispatchTests
    {
        private const string Name = "__command_resume_dispatch";
        private IDictionary handlers;
        private object previous;
        private string stored;
        private int calls;
        private bool failWrite;
        private CommandResumeJournal journal;

        [SetUp]
        public void Setup()
        {
            CommandRegistry.Initialize();
            handlers = (IDictionary)typeof(CommandRegistry).GetField("_handlers", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            previous = handlers[Name];
            stored = null;
            calls = 0;
            failWrite = false;
            journal = Open();
        }

        [TearDown]
        public void Teardown()
        {
            if (previous == null)
                handlers.Remove(Name);
            else
                handlers[Name] = previous;
        }

        private CommandResumeJournal Open(Action saved = null) =>
            new CommandResumeJournal(
                () => stored,
                value =>
                {
                    if (failWrite)
                        throw new InvalidOperationException("injected write failure");
                    stored = value;
                    saved?.Invoke();
                },
                () => 1000
            );

        private JObject Request(string action = "new") =>
            new JObject
            {
                ["version"] = 1,
                ["invocation_id"] = "11111111111111111111111111111111",
                ["editor_session_id"] = journal.SessionId,
                ["deadline_unix_ms"] = 10000,
                ["action"] = action,
            };

        private static JObject Binding() =>
            new JObject
            {
                ["version"] = 1,
                ["request_nonce"] = Guid.NewGuid().ToString("N"),
                ["instance_generation"] = NativeCommandArbitrator.Shared.Generation,
            };

        [UnityTest]
        public IEnumerator CancellationDuringJournalAdmissionReleasesTheUnclaimedTicket()
        {
            using var cancel = new CancellationTokenSource();
            bool armed = false;
            journal = new CommandResumeJournal(
                () => null,
                _ =>
                {
                    if (armed)
                        cancel.Cancel();
                },
                () => 1000
            );
            var request = Request();
            armed = true;
            var admission = TransportCommandDispatcher.AdmitResumeAsync(
                new Command
                {
                    type = Name,
                    resume = request,
                    @params = new JObject(),
                },
                cancel.Token,
                journal
            );
            var wait = System.Diagnostics.Stopwatch.StartNew();
            while (!admission.IsCompleted && wait.Elapsed < TimeSpan.FromSeconds(10))
                yield return null;
            Assert.IsTrue(admission.IsCanceled);
            request["action"] = "resume";
            var retry = journal.Admit(request, Name, new JObject());
            Assert.IsNotNull(retry.Ticket, "The abandoned admission cannot retain the active slot.");
            journal.Release(retry.Ticket);
        }

        [Test]
        public void WaitingFingerprintPreparationCancelsWithoutJournalAdmission()
        {
            var slots = (SemaphoreSlim)
                typeof(TransportCommandDispatcher).GetField("ResumePreparationSlots", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            int claimed = 0;
            try
            {
                while (slots.Wait(0))
                    claimed++;
                Assert.AreEqual(2, claimed);
                using var cancellation = new CancellationTokenSource();
                var prepare = TransportCommandDispatcher.AdmitResumeAsync(new Command { type = Name, resume = Request() }, cancellation.Token, journal);
                Assert.IsFalse(prepare.IsCompleted);
                cancellation.Cancel();
                Assert.Catch<OperationCanceledException>(() => prepare.GetAwaiter().GetResult());
                Assert.AreEqual("unknown", journal.Admit(Request("status"), Name, new JObject()).State);
            }
            finally
            {
                if (claimed > 0)
                    slots.Release(claimed);
            }
        }

        [UnityTest]
        public IEnumerator LargeTextureFingerprintPreservesEditorFrameProgress()
        {
            var parameters = new JObject
            {
                ["width"] = 1024,
                ["height"] = 1024,
                ["data"] = Convert.ToBase64String(new byte[1024 * 1024 * 4]),
            };
            var command = new Command
            {
                type = "manage_texture",
                @params = parameters,
                resume = Request(),
            };
            long baseline = GC.GetAllocatedBytesForCurrentThread();
            string expected = CommandResumeJournalTests.VersionOneFingerprint(command.type, parameters);
            long legacyBytes = GC.GetAllocatedBytesForCurrentThread() - baseline;
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            baseline = GC.GetAllocatedBytesForCurrentThread();
            var admission = TransportCommandDispatcher.AdmitResumeAsync(command, CancellationToken.None, journal);
            long submitBytes = GC.GetAllocatedBytesForCurrentThread() - baseline;
            int updates = 0;
            while (!admission.IsCompleted && elapsed.Elapsed < TimeSpan.FromSeconds(20))
            {
                yield return null;
                updates++;
            }
            long mainBytesIncludingFrames = GC.GetAllocatedBytesForCurrentThread() - baseline;
            Assert.IsTrue(admission.IsCompleted, "The fingerprint worker must release the request for journal admission.");
            var ticket = admission.GetAwaiter().GetResult().Ticket;
            try
            {
                Assert.IsNotNull(ticket);
                Assert.AreEqual(expected, (string)JObject.Parse(stored).SelectToken("entries[0].fingerprint"));
                Assert.Greater(updates, 0);
                if (legacyBytes > 0)
                    Assert.Less(submitBytes, legacyBytes / 10);
                TestContext.WriteLine(
                    $"Texture fingerprint: legacy main {legacyBytes} B, main submission {submitBytes} B, main including frames {mainBytesIncludingFrames} B, {updates} frame updates, {elapsed.ElapsedMilliseconds} ms"
                );
            }
            finally
            {
                journal.Release(ticket);
            }
        }

        [Test]
        public void PublicOriginRefusesActualCustomAndArbitraryHandlerDependencies()
        {
            var method = typeof(CommandResumeState).GetMethod("CanContinue", BindingFlags.NonPublic | BindingFlags.Static);
            var policy = (Func<string, JObject, bool>)Delegate.CreateDelegate(typeof(Func<string, JObject, bool>), method);
            journal = new CommandResumeJournal(() => stored, value => stored = value, () => 1000, policy);
            handlers[Name] = new HandlerInfo(
                Name,
                _ =>
                {
                    calls++;
                    return new { done = true };
                },
                null
            );
            foreach (string name in new[] { Name, "execute_code", "execute_menu_item" })
            {
                var request = Request();
                request["invocation_id"] = Guid.NewGuid().ToString("N");
                request["origin_generation"] = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
                Assert.IsNull(journal.Admit(request, name, new JObject()).Ticket, name);
            }
            Assert.AreEqual(0, calls);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void EditorClockSampleBelongsToActualResumedHandlerAndNeverChangesJournalFingerprint(bool bound)
        {
            var original = new JObject();
            if (bound)
                original["expected_editor_generation"] = new string('b', 32);
            var request = Request();
            request["origin_generation"] = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            JObject Inspect(string action)
            {
                var inspect = (JObject)request.DeepClone();
                inspect["action"] = action;
                return inspect;
            }
            string currentId = Guid.NewGuid().ToString("D");
            handlers[Name] = new HandlerInfo(
                Name,
                parameters =>
                {
                    calls++;
                    Assert.IsTrue(JToken.DeepEquals(original["expected_editor_generation"], parameters["expected_editor_generation"]));
                    Assert.AreEqual(currentId, (string)parameters["_editor_clock_request"]);
                    Assert.AreEqual("executing", journal.Admit(Inspect("status"), Name, original).State);
                    return new { clock_request = parameters["_editor_clock_request"] };
                },
                null
            );
            var first = journal.Admit(request, Name, original);
            Assert.IsNotNull(first.Ticket);
            Assert.AreEqual("queued", journal.Admit(Inspect("status"), Name, original).State);
            journal.Release(first.Ticket);
            var resumed = journal.Admit(Inspect("resume"), Name, original);
            Assert.IsNotNull(resumed.Ticket);
            var result = TransportCommandDispatcher.ExecuteCommandAsync(
                new Command
                {
                    type = Name,
                    @params = original,
                    arbitration = Binding(),
                    resume = Inspect("resume"),
                    ResumeTicket = resumed.Ticket,
                    EditorClockRequest = currentId,
                },
                CancellationToken.None
            );
            var completed = JObject.Parse(result.Response.Result.ToJson());
            Assert.AreEqual("completed", (string)completed["command_resume"]["state"]);
            Assert.AreEqual(currentId, (string)completed["payload"]["payload"]["result"]["clock_request"]);
            Assert.IsNull(original["_editor_clock_request"]);
            journal.Release(resumed.Ticket);
            journal = Open();
            foreach (string action in new[] { "new", "resume", "status" })
            {
                var replay = journal.Admit(Inspect(action), Name, original);
                Assert.IsNull(replay.Ticket);
                Assert.AreEqual("completed", replay.State);
                var restored = JObject.Parse(replay.Response(Binding()).ToJson());
                Assert.AreEqual(currentId, (string)restored["payload"]["payload"]["result"]["clock_request"]);
            }
            Assert.AreEqual(1, calls);
        }

        [Test]
        public void DispatcherPersistsCompletionBeforePublishingAndCachedReplyRebindsCurrentProof()
        {
            handlers[Name] = new HandlerInfo(
                Name,
                _ =>
                {
                    calls++;
                    return new { value = 42 };
                },
                null
            );
            var request = Request();
            var admission = journal.Admit(request, Name, new JObject());
            var originalBinding = Binding();
            var operation = TransportCommandDispatcher.ExecuteCommandAsync(
                new Command
                {
                    type = Name,
                    @params = new JObject(),
                    arbitration = originalBinding,
                    resume = request,
                    ResumeTicket = admission.Ticket,
                },
                CancellationToken.None
            );
            Assert.IsTrue(operation.Response.IsCompleted && operation.Completion.IsCompleted);
            var first = JObject.Parse(operation.Response.Result.ToJson());
            Assert.AreEqual("completed", (string)first["command_resume"]["state"]);
            journal.Release(admission.Ticket);
            journal = Open();
            var current = Binding();
            var cached = JObject.Parse(journal.Admit(Request("resume"), Name, new JObject()).Response(current).ToJson());
            Assert.AreEqual(1, calls);
            Assert.AreEqual(42, (int)cached["payload"]["payload"]["result"]["value"]);
            Assert.AreEqual(current["request_nonce"], cached["payload"]["native_arbitration"]["request_nonce"]);
            Assert.AreNotEqual(originalBinding["request_nonce"], cached["payload"]["native_arbitration"]["request_nonce"]);
        }

        [Test]
        public void OversizedWrappedResultKeepsOnlyTransportOwnedProofsOnBothTransports()
        {
            var binding = Binding();
            var receipt = journal.Admit(Request("status"), Name, new JObject()).Receipt;
            receipt["state"] = "completed";
            JToken nested = new JObject { ["native_arbitration"] = "handler-controlled" };
            for (int i = 0; i < BoundedResponseJson.MaxDepth - 2; i++)
                nested = new JArray(nested);
            var business = new JObject { ["result"] = nested };
            var response = TransportCommandResponse.FromObject(business).WithAdmission(binding).WithResume(receipt);
            Assert.AreSame(business, response.BusinessPayload, "The business payload fits on its own.");
            Check(JObject.Parse(response.ToJson()));
            Check((JObject)JObject.Parse(TransportCommandResponse.ToWebSocketJson("id", response))["result"]);
            var unbound = TransportCommandResponse.FromObject(new JObject { ["native_arbitration"] = "handler-controlled", ["payload"] = nested });
            var raw = JObject.Parse(TransportCommandResponse.ToWebSocketJson("id", unbound));
            Assert.IsNull(raw.SelectToken("result.native_arbitration"));
            Assert.AreEqual("result_payload_limit", (string)raw.SelectToken("result.code"));
            Assert.IsNull(raw.SelectToken("result.command_resume"));

            void Check(JObject envelope)
            {
                Assert.IsTrue(JToken.DeepEquals(receipt, envelope["command_resume"]));
                Assert.AreEqual(binding["request_nonce"], envelope.SelectToken("payload.native_arbitration.request_nonce"));
                Assert.AreEqual("started", (string)envelope.SelectToken("payload.native_arbitration.disposition"));
                Assert.AreEqual("result_payload_limit", (string)envelope.SelectToken("payload.payload.code"));
                StringAssert.Contains("transport", (string)envelope.SelectToken("payload.payload.error"));
            }
        }

        [Test]
        public void LargeOriginalResultIsDeliveredAfterTerminalFenceAndCannotBeReplayed()
        {
            string large = new string('x', CommandResumeJournal.MaxResultBytes + 1);
            handlers[Name] = new HandlerInfo(
                Name,
                _ =>
                {
                    calls++;
                    return new { content = large };
                },
                null
            );
            var admission = journal.Admit(Request(), Name, new JObject());
            var operation = TransportCommandDispatcher.ExecuteCommandAsync(
                new Command
                {
                    type = Name,
                    @params = new JObject(),
                    ResumeTicket = admission.Ticket,
                },
                CancellationToken.None
            );
            var response = JObject.Parse(operation.Response.Result.ToJson());
            Assert.AreEqual("completed", (string)response["command_resume"]["state"]);
            Assert.AreEqual(large, (string)response["payload"]["result"]["content"]);
            journal.Release(admission.Ticket);
            journal = Open();
            var resumed = journal.Admit(Request("resume"), Name, new JObject());
            Assert.AreEqual("unavailable", resumed.State);
            Assert.AreEqual("completed_result_not_retained", (string)resumed.Payload["code"]);
            Assert.AreEqual(1, calls);
        }

        [Test]
        public void NonretryablePreexecutionRefusalBecomesTerminalCompletedReceipt()
        {
            var admission = journal.Admit(Request(), Name, new JObject());
            var command = new Command
            {
                type = Name,
                @params = new JObject(),
                ResumeTicket = admission.Ticket,
            };
            var pendingType = typeof(TransportCommandDispatcher).GetNestedType("PendingCommand", BindingFlags.NonPublic);
            var pending = Activator.CreateInstance(
                pendingType,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                null,
                new object[]
                {
                    null,
                    command,
                    CancellationToken.None,
                    default(CancellationTokenRegistration),
                    null,
                    null,
                    false,
                    null,
                    CancellationToken.None,
                    CancellationToken.None,
                    null,
                    null,
                },
                null
            );
            pendingType.GetProperty("Arbitration").SetValue(pending, Binding());
            pendingType
                .GetMethod("TrySetResult")
                .Invoke(
                    pending,
                    new object[]
                    {
                        new JObject
                        {
                            ["status"] = "error",
                            ["code"] = "native_job_active",
                            ["error"] = "Editor restart required",
                        },
                        true,
                        new NativeAdmissionBlocker("native_job_active", false),
                        null,
                    }
                );
            var source = (TaskCompletionSource<TransportCommandResponse>)pendingType.GetProperty("ResponseSource").GetValue(pending);
            var response = JObject.Parse(source.Task.Result.ToJson());
            Assert.AreEqual("completed", (string)response["command_resume"]["state"]);
            Assert.AreEqual("not_started", (string)response["payload"]["native_arbitration"]["disposition"]);
            Assert.IsFalse((bool)response["payload"]["native_arbitration"]["retryable"]);
            Assert.AreEqual("Editor restart required", (string)response["payload"]["payload"]["error"]);
            journal.Release(admission.Ticket);
            journal = Open();
            Assert.AreEqual("completed", journal.Admit(Request("resume"), Name, new JObject()).State);
            var replay = JObject.Parse(journal.Admit(Request("resume"), Name, new JObject()).Response(Binding()).ToJson());
            Assert.AreEqual("not_started", (string)replay["payload"]["native_arbitration"]["disposition"]);
            Assert.AreEqual("native_job_active", (string)replay["payload"]["native_arbitration"]["reason"]);
        }

        [TestCase("deadline")]
        [TestCase("admission")]
        [TestCase("request")]
        [TestCase("handler")]
        public void DeadlineDuringStartedCheckpointRefusesHandlerAndSurvivesReload(string signal)
        {
            using var stopped = new CancellationTokenSource();
            bool expired = false;
            bool armed = false;
            journal = Open(() =>
            {
                if (!armed)
                    return;
                expired = true;
                if (signal != "deadline")
                    stopped.Cancel();
            });
            handlers[Name] = new HandlerInfo(
                Name,
                _ =>
                {
                    calls++;
                    return new { done = true };
                },
                null
            );
            var admission = journal.Admit(Request(), Name, new JObject());
            armed = true;
            var operation = TransportCommandDispatcher.ExecuteTimedCommandAsync(
                new Command
                {
                    type = Name,
                    @params = new JObject(),
                    ResumeTicket = admission.Ticket,
                },
                signal == "handler" ? stopped.Token : CancellationToken.None,
                null,
                null,
                null,
                signal == "admission" ? stopped.Token : CancellationToken.None,
                requestCancellation: signal == "request" ? stopped.Token : CancellationToken.None,
                deadlineExpired: () => expired && signal == "deadline"
            );
            Assert.IsTrue(expired);
            Assert.AreEqual(0, calls);
            Assert.IsTrue(operation.Completion.IsCompleted);
            Assert.IsTrue(operation.Response.IsCompleted);
            journal.Release(admission.Ticket);
            var reopened = Open();
            var status = reopened.Admit(Request("status"), Name, new JObject());
            Assert.AreEqual("completed", status.State);
            Assert.IsTrue(status.NotStarted);
            Assert.AreEqual("command_interrupted", (string)status.Payload["code"]);
            Assert.IsNull(reopened.Admit(Request("new"), Name, new JObject()).Ticket);
        }

        [Test]
        public void FailedStartedCheckpointPreventsActualHandlerInvocation()
        {
            handlers[Name] = new HandlerInfo(
                Name,
                _ =>
                {
                    calls++;
                    return new { done = true };
                },
                null
            );
            var admission = journal.Admit(Request(), Name, new JObject());
            failWrite = true;
            var operation = TransportCommandDispatcher.ExecuteCommandAsync(
                new Command
                {
                    type = Name,
                    @params = new JObject(),
                    ResumeTicket = admission.Ticket,
                },
                CancellationToken.None
            );
            Assert.AreEqual(0, calls);
            Assert.AreEqual("unavailable", (string)JObject.Parse(operation.Response.Result.ToJson())["command_resume"]["state"]);
            Assert.IsTrue(operation.Completion.IsCompleted);
            journal.Release(admission.Ticket);
        }

        [UnityTest]
        public IEnumerator ResponseCancellationKeepsActualLeaseUntilMainThreadCompletionCheckpoint()
        {
            var held = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            handlers[Name] = new HandlerInfo(Name, null, _ =>
            {
                calls++;
                return held.Task;
            });
            var admission = journal.Admit(Request(), Name, new JObject());
            using var cancellation = new CancellationTokenSource();
            var operation = TransportCommandDispatcher.ExecuteCommandAsync(
                new Command
                {
                    type = Name,
                    @params = new JObject(),
                    ResumeTicket = admission.Ticket,
                },
                cancellation.Token
            );
            try
            {
                Assert.AreEqual(1, calls);
                cancellation.Cancel();
                Assert.IsTrue(operation.Response.IsCanceled);
                Assert.IsFalse(operation.Completion.IsCompleted);
                var other = TransportCommandDispatcher.ExecuteCommandAsync(new Command { type = Name, arbitration = Binding() }, CancellationToken.None);
                Assert.AreEqual("not_started", (string)JObject.Parse(other.Response.Result.ToJson())["native_arbitration"]["disposition"]);
                held.TrySetResult(new { value = 7 });
                var wait = System.Diagnostics.Stopwatch.StartNew();
                while (!operation.Completion.IsCompleted && wait.Elapsed < TimeSpan.FromSeconds(10))
                    yield return null;
                Assert.IsTrue(operation.Completion.IsCompleted);
                Assert.AreEqual("completed", journal.Inspect(admission.Ticket).State);
                Assert.AreEqual(1, calls);
            }
            finally
            {
                held.TrySetResult(new { value = 7 });
                journal.Release(admission.Ticket);
            }
        }

        [UnityTest]
        public IEnumerator CanceledJournalRetainsLateReceiptOnlyAfterActualSettlement()
        {
            // Given an executing writer whose actual work has not yet settled.
            var held = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            handlers[Name] = HandlerInfo.Cooperative(Name, (_, token) =>
            {
                calls++;
                return held.Task;
            });
            var admission = journal.Admit(Request(), Name, new JObject());
            using var cancellation = new CancellationTokenSource();
            journal.BindCancellation(admission.Ticket, cancellation.Cancel);
            var operation = TransportCommandDispatcher.ExecuteCommandAsync(
                new Command
                {
                    type = Name,
                    @params = new JObject(),
                    ResumeTicket = admission.Ticket,
                },
                cancellation.Token
            );
            var receipt = new JObject
            {
                ["success"] = false,
                ["data"] = new JObject
                {
                    ["source_saved"] = true,
                    ["asset_path"] = "Assets/retained.obj",
                    ["execution_status"] = "canceled",
                },
            };
            try
            {
                // When cancellation requests stop but the worker still owns execution.
                Assert.AreEqual("canceled", journal.Admit(Request("cancel"), Name, new JObject()).State);
                Assert.IsTrue(operation.Response.IsCanceled);
                Assert.IsFalse(operation.Completion.IsCompleted);
                Assert.IsNull(journal.Inspect(admission.Ticket).Payload);
                var blocked = TransportCommandDispatcher.ExecuteCommandAsync(new Command { type = Name, arbitration = Binding() }, CancellationToken.None);
                Assert.AreEqual("not_started", (string)JObject.Parse(blocked.Response.Result.ToJson())["native_arbitration"]["disposition"]);
                held.TrySetResult(receipt);
                var wait = System.Diagnostics.Stopwatch.StartNew();
                while (!operation.Completion.IsCompleted && wait.Elapsed < TimeSpan.FromSeconds(10))
                    yield return null;
                // Then the terminal receipt survives journal reconstruction without replaying work.
                Assert.IsTrue(operation.Completion.IsCompleted);
                journal.Release(admission.Ticket);
                journal = Open();
                var resumed = journal.Admit(Request("resume"), Name, new JObject());
                Assert.AreEqual("canceled", resumed.State);
                Assert.IsNull(resumed.Ticket);
                JObject response = JObject.Parse(resumed.Response(Binding()).ToJson());
                Assert.IsTrue(JToken.DeepEquals(receipt, response.SelectToken("payload.payload.result")), response.ToString());
                Assert.AreEqual(1, calls);
            }
            finally
            {
                held.TrySetResult(receipt);
                journal.Release(admission.Ticket);
            }
        }
    }
}

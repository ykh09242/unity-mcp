using System;
using System.CodeDom.Compiler;
using System.IO;
using System.Linq;
using System.Reflection;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Runtime.Helpers;
using Microsoft.CSharp;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using static MCPForUnityTests.Editor.TestUtilities;

namespace MCPForUnityTests.Editor.Tools
{
    public class ExecuteCodeTests
    {
        [SetUp]
        public void SetUp()
        {
            ExecuteCode.HandleCommand(new JObject { ["action"] = "clear_history" });
        }

#if UNITY_EDITOR
#if !UNITY_7000_0_OR_NEWER
        [Test, Explicit("Use the owned, disposable Unity 6 Mono test project only. Loads compiler assemblies until domain reload.")]
        public async System.Threading.Tasks.Task RegisteredRoslynCompileAndBatch()
        {
            if (Environment.GetEnvironmentVariable("UNITY_MCP_OWNED_TRANSPORT_TESTS") != "1")
                Assert.Ignore("Owned QA project required.");
            string lib = Path.Combine(UnityEditor.EditorApplication.applicationContentsPath, "MonoBleedingEdge", "lib", "mono", "4.5");
            foreach (
                string name in new[]
                {
                    "System.Collections.Immutable",
                    "System.Runtime.CompilerServices.Unsafe",
                    "System.Memory",
                    "System.Reflection.Metadata",
                    "System.Threading.Tasks.Extensions",
                    "Microsoft.CodeAnalysis",
                    "Microsoft.CodeAnalysis.CSharp",
                }
            )
                Assembly.LoadFrom(Path.Combine(lib, name + ".dll"));
            using var consent = new Services.ScopedConsentTestState(ToolName, "batch_execute");
            CommandRegistry.Initialize();
            var sync = CommandRegistry.GetHandler(ToolName);
            int mainThread = System.Threading.Thread.CurrentThread.ManagedThreadId;
            int updates = 0;
            void Tick() => updates++;
            JObject Request()
            {
                var probe = ThreadProbe();
                probe["compiler"] = "roslyn";
                return probe;
            }

            var timer = System.Diagnostics.Stopwatch.StartNew();
            var control = ToJObject(sync(Request()));
            Assert.IsTrue(control.Value<bool>("success"), control.ToString());
            double coldMs = timer.Elapsed.TotalMilliseconds;
            // Let lazy compiler dependencies settle before the paired comparison.
            var warmed = ToJObject(await CommandRegistry.InvokeCommandAsync(ToolName, Request()));
            Assert.IsTrue(warmed.Value<bool>("success"), warmed.ToString());
            double synchronous = 0;
            double start = 0;
            double wall = 0;
            UnityEditor.EditorApplication.update += Tick;
            try
            {
                for (int i = 0; i < 10; i++)
                {
                    timer.Restart();
                    control = ToJObject(sync(Request()));
                    synchronous += timer.Elapsed.TotalMilliseconds;
                    Assert.IsTrue(control.Value<bool>("success"), control.ToString());
                    Assert.AreEqual(mainThread, control["data"]["result"].Value<int>());
                    timer.Restart();
                    var task = CommandRegistry.InvokeCommandAsync(ToolName, Request());
                    start += timer.Elapsed.TotalMilliseconds;
                    var result = ToJObject(await task);
                    wall += timer.Elapsed.TotalMilliseconds;
                    Assert.IsTrue(result.Value<bool>("success"), result.ToString());
                    Assert.AreEqual(mainThread, result["data"]["result"].Value<int>());
                    Assert.AreEqual("roslyn", result["data"]["compiler"].Value<string>());
                }
                Assert.Greater(updates, 0);
                UnityEngine.Debug.Log($"Roslyn timing: cold={coldMs:F1} 10 sync={synchronous:F1} admit={start:F1} total={wall:F1} updates={updates}");
                var first = Request();
                var second = Request();
                var batch = ToJObject(
                    await CommandRegistry.InvokeCommandAsync(
                        "batch_execute",
                        new JObject
                        {
                            ["commands"] = new JArray(
                                new JObject { ["tool"] = ToolName, ["params"] = first },
                                new JObject { ["tool"] = ToolName, ["params"] = second }
                            ),
                        }
                    )
                );
                Assert.IsTrue(batch.Value<bool>("success"), batch.ToString());
                var history = ToJObject(ExecuteCode.HandleCommand(new JObject { ["action"] = "get_history", ["limit"] = 2 }));
                Assert.AreEqual((string)first["code"], (string)history["data"]["entries"][0]["codePreview"]);
                Assert.AreEqual((string)second["code"], (string)history["data"]["entries"][1]["codePreview"]);
            }
            finally
            {
                UnityEditor.EditorApplication.update -= Tick;
            }
        }
#endif

        private const string ToolName = "execute_code";

        private static JObject ThreadProbe() =>
            new JObject
            {
                ["action"] = "execute",
                ["compiler"] = "codedom",
                ["code"] = "return System.Threading.Thread.CurrentThread.ManagedThreadId; // " + Guid.NewGuid().ToString("N"),
            };

        [Test]
        public async System.Threading.Tasks.Task RegisteredTransportPreservesDecimalResults()
        {
            using var consent = new Services.ScopedConsentTestState(ToolName);
            CommandRegistry.Initialize();
            const string value = "0.1234567890123456789012345678";
            var parameters = ThreadProbe();
            parameters["code"] = "return " + value + "m;";
            var command = new MCPForUnity.Editor.Models.Command { type = ToolName, @params = parameters };
            var operation = MCPForUnity.Editor.Services.Transport.TransportCommandDispatcher.ExecuteCommandAsync(
                command,
                System.Threading.CancellationToken.None
            );
            var json = (await operation.Response).ToJson();
            await operation.Completion;
            StringAssert.Contains(value, json);
            var digits = JObject.Parse(json)["result"]["data"]["result"];
            Assert.AreEqual(JTokenType.String, digits.Type, json);
            Assert.AreEqual(value, (string)digits);
            parameters["code"] = "return new Newtonsoft.Json.Linq.JRaw(\"{'x':[1,]}\");";
            var raw = MCPForUnity.Editor.Services.Transport.TransportCommandDispatcher.ExecuteCommandAsync(command, System.Threading.CancellationToken.None);
            string normalized = (await raw.Response).ToJson();
            await raw.Completion;
            StringAssert.Contains("\"x\":[1]", normalized);
        }

        [Test]
        public async System.Threading.Tasks.Task RegisteredAndBatchedInvalidResultsStayReadable()
        {
            using var consent = new Services.ScopedConsentTestState(ToolName, "batch_execute");
            CommandRegistry.Initialize();
            var invalid = ThreadProbe();
            invalid["code"] = "return new Newtonsoft.Json.Linq.JRaw(\"[1,,2]\");";
            var command = new MCPForUnity.Editor.Models.Command { type = ToolName, @params = invalid };
            var operation = MCPForUnity.Editor.Services.Transport.TransportCommandDispatcher.ExecuteCommandAsync(
                command,
                System.Threading.CancellationToken.None
            );
            var response = JObject.Parse((await operation.Response).ToJson());
            await operation.Completion;
            StringAssert.Contains("invalid JSON", response.ToString());
            var valid = ThreadProbe();
            valid["code"] = "return new object[] { 9007199254740993m, 0.125m };";
            var batch = ToJObject(
                await CommandRegistry.InvokeCommandAsync(
                    "batch_execute",
                    new JObject
                    {
                        ["commands"] = new JArray(
                            new JObject { ["tool"] = ToolName, ["params"] = valid },
                            new JObject { ["tool"] = ToolName, ["params"] = invalid }
                        ),
                    }
                )
            );
            var rows = batch["data"]["results"];
            Assert.AreEqual("9007199254740993", (string)rows[0]["result"]["data"]["result"][0]);
            Assert.AreEqual(JTokenType.Float, rows[0]["result"]["data"]["result"][1].Type);
            Assert.IsFalse((bool)rows[1]["callSucceeded"]);
            StringAssert.Contains("invalid JSON", rows[1]["result"].ToString());
            Assert.AreEqual(3, GetHistoryTotal());
        }

        [Test]
        public async System.Threading.Tasks.Task FrozenHistoryStopsBatchBeforeClearingExecutionEvidence()
        {
            using var consent = new Services.ScopedConsentTestState(ToolName, "batch_execute");
            CommandRegistry.Initialize();
            var snippet = ThreadProbe();
            snippet["code"] = "return 742; //" + new string('h', 550);
            for (int i = 0; i < 8; i++)
                Assert.IsTrue((bool)ToJObject(await CommandRegistry.InvokeCommandAsync(ToolName, snippet))["success"]);
            JObject Row(string action) =>
                new JObject
                {
                    ["tool"] = ToolName,
                    ["params"] = new JObject { ["action"] = action, ["limit"] = 50 },
                };
            var request = new JObject { ["commands"] = new JArray(Row("get_history"), Row("get_history"), Row("clear_history")) };
            var response = ToJObject(await BatchExecute.ExecuteBatchAsync(request, System.Threading.CancellationToken.None, null, 9500));
            Assert.AreEqual("batch_result_limit", (string)response["code"]);
            Assert.IsTrue((bool)response["data"]["results"][1]["resultOmitted"]);
            Assert.AreEqual("not_run", (string)response["data"]["outcomes"][2]["state"]);
            Assert.AreEqual(8, GetHistoryTotal());
        }

        [Test]
        public async System.Threading.Tasks.Task RegisteredBatchPreservesHistoryIdAndSafetyChecks()
        {
            using var consent = new Services.ScopedConsentTestState(ToolName, "batch_execute");
            CommandRegistry.Initialize();
            var original = ThreadProbe();
            original["code"] = "return 742;";
            var saved = ToJObject(await CommandRegistry.InvokeCommandAsync(ToolName, original));
            Assert.IsTrue((bool)saved["success"], saved.ToString());
            var history = ToJObject(ExecuteCode.HandleCommand(new JObject { ["action"] = "get_history" }));
            string id = (string)history["data"]["entries"].Last["history_id"];
            Assert.IsNotEmpty(id);

            JObject Row(JObject parameters) => new JObject { ["tool"] = ToolName, ["params"] = parameters };
            var replay = new JObject { ["action"] = "replay", ["history_id"] = id };
            var conflicting = (JObject)replay.DeepClone();
            conflicting["index"] = 0;
            var invalid = ThreadProbe();
            invalid["safety_checks"] = 0;
            var batch = ToJObject(
                await CommandRegistry.InvokeCommandAsync(
                    "batch_execute",
                    new JObject { ["commands"] = new JArray(Row(replay), Row(conflicting), Row(invalid)), ["failFast"] = false }
                )
            );
            var rows = batch["data"]["results"];
            Assert.AreEqual(3, ((JArray)rows).Count, batch.ToString());
            Assert.AreEqual(742, (int)rows[0]["result"]["data"]["result"]);
            StringAssert.Contains("either history_id or index", rows[1]["result"].ToString());
            StringAssert.Contains("safety_checks", rows[2]["result"].ToString());
            Assert.AreEqual(2, GetHistoryTotal(), "Only the original call and the unambiguous replay may run.");
        }

        [Test]
        public async System.Threading.Tasks.Task RegisteredCompileYieldsAndInvokesOnMainThread()
        {
            using var consent = new Services.ScopedConsentTestState(ToolName);
            CommandRegistry.Initialize();
            var sync = CommandRegistry.GetHandler(ToolName);
            int mainThread = System.Threading.Thread.CurrentThread.ManagedThreadId;
            int updates = 0;
            void Tick() => updates++;

            var timer = System.Diagnostics.Stopwatch.StartNew();
            var control = ToJObject(sync(ThreadProbe()));
            Assert.IsTrue(control.Value<bool>("success"), control.ToString());
            Assert.AreEqual(mainThread, control["data"]["result"].Value<int>());
            double synchronousMs = timer.Elapsed.TotalMilliseconds;

            // Include cold metadata selection on both sides, even when other tests
            // warmed the process. Do not time a cache hit as worker preparation.
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            var getPaths = typeof(ExecuteCode).GetMethod("GetAssemblyPaths", flags);
            var filtered = typeof(ExecuteCode).GetField("_cachedCodeDomAssemblyPaths", flags);
            var paths = (string[])getPaths.Invoke(null, null);
            filtered.SetValue(null, null);
            timer.Restart();
            ExecuteCode.FilterAssemblyPathsForCodeDom(paths);
            double filterMs = timer.Elapsed.TotalMilliseconds;
            filtered.SetValue(null, null);
            UnityEditor.EditorApplication.update += Tick;
            try
            {
                timer.Restart();
                var request = ThreadProbe();
                var command = CommandRegistry.InvokeCommandAsync(ToolName, request);
                double startMs = timer.Elapsed.TotalMilliseconds;
                Assert.IsFalse(command.IsCompleted, "A new snippet should yield while compiling.");
                Assert.IsNull(filtered.GetValue(null), "The worker result must be published only on return to the Editor.");
                var result = ToJObject(await command);
                double elapsedMs = timer.Elapsed.TotalMilliseconds;
                Assert.IsTrue(result.Value<bool>("success"), result.ToString());
                Assert.AreEqual(mainThread, result["data"]["result"].Value<int>());
                Assert.Greater(updates, 0, "The Editor did not tick during compilation.");
                Assert.NotNull(filtered.GetValue(null));
                timer.Restart();
                var replay = ToJObject(await CommandRegistry.InvokeCommandAsync(ToolName, new JObject { ["action"] = "replay", ["index"] = 1 }));
                double replayMs = timer.Elapsed.TotalMilliseconds;
                Assert.IsTrue(replay.Value<bool>("success"), replay.ToString());
                Assert.AreEqual(mainThread, replay["data"]["result"].Value<int>());
                Assert.AreEqual(3, GetHistoryTotal());
                UnityEngine.Debug.Log(
                    $"ExecuteCode timing: sync={synchronousMs:F1} filter={filterMs:F1} refs={paths.Length} admit={startMs:F1} total={elapsedMs:F1} replay={replayMs:F1} updates={updates}"
                );
            }
            finally
            {
                UnityEditor.EditorApplication.update -= Tick;
            }
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public async System.Threading.Tasks.Task TimedCompileRechecksWireBeforeLoading(bool batch, bool requestCancel)
        {
            using var consent = new Services.ScopedConsentTestState(ToolName, "batch_execute");
            CommandRegistry.Initialize();
            var cache = MCPForUnity.Runtime.Helpers.DynamicCompilationCache.Shared;
            int before = cache.Count;
            using var cancel = new System.Threading.CancellationTokenSource();
            bool expired = false;
            var probe = ThreadProbe();
            string key = "mcp_probe_" + Guid.NewGuid().ToString("N");
            probe["code"] = "System.AppDomain.CurrentDomain.SetData(\"" + key + "\",true); return 123;";
            var command = new MCPForUnity.Editor.Models.Command
            {
                type = batch ? "batch_execute" : ToolName,
                @params = batch ? new JObject { ["commands"] = new JArray(new JObject { ["tool"] = ToolName, ["params"] = probe }) } : probe,
            };
            try
            {
                var operation = MCPForUnity.Editor.Services.Transport.TransportCommandDispatcher.ExecuteTimedCommandAsync(
                    command,
                    System.Threading.CancellationToken.None,
                    null,
                    null,
                    null,
                    System.Threading.CancellationToken.None,
                    requestCancellation: cancel.Token,
                    deadlineExpired: () => expired
                );
                Assert.IsFalse(operation.Completion.IsCompleted);
                if (requestCancel)
                    cancel.Cancel();
                else
                    expired = true;
                await operation.Completion;
                Assert.IsTrue(operation.Response.IsCanceled, "A delayed timer must still be reported as cancellation.");
                Assert.IsNull(AppDomain.CurrentDomain.GetData(key));
                Assert.AreEqual(before, cache.Count);
                Assert.AreEqual(0, GetHistoryTotal());
                var next = ToJObject(await CommandRegistry.InvokeCommandAsync(ToolName, ThreadProbe()));
                Assert.IsTrue((bool)next["success"], next.ToString());
            }
            finally
            {
                AppDomain.CurrentDomain.SetData(key, null);
            }
        }

        [Test]
        public async System.Threading.Tasks.Task ReplayCancelledDuringMissingPathProbePreservesHistory()
        {
            using var consent = new Services.ScopedConsentTestState(ToolName);
            CommandRegistry.Initialize();
            var request = ThreadProbe();
            string key = "replay_probe_" + Guid.NewGuid().ToString("N");
            request["code"] = $"System.AppDomain.CurrentDomain.SetData(\"{key}\",true); return 42;";
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            var missing = typeof(ExecuteCode).GetField("_missingAssemblyPaths", flags);
            var original = missing.GetValue(null);
            try
            {
                for (int i = 0; i < 3; i++)
                    Assert.IsTrue((bool)ToJObject(await CommandRegistry.InvokeCommandAsync(ToolName, request))["success"]);
                Assert.AreEqual(true, AppDomain.CurrentDomain.GetData(key));
                var history = ToJObject(ExecuteCode.HandleCommand(new JObject { ["action"] = "get_history" }));
                var id = (string)history["data"]["entries"].Last["history_id"];
                AppDomain.CurrentDomain.SetData(key, null);
                typeof(ExecuteCode).GetMethod("GetAssemblyPaths", flags).Invoke(null, null);
                missing.SetValue(null, new[] { Path.Combine(Path.GetTempPath(), key + ".dll") });
                using var cancel = new System.Threading.CancellationTokenSource();
                var replay = CommandRegistry.InvokeCommandAsync(ToolName, new JObject { ["action"] = "replay", ["history_id"] = id }, cancel.Token);
                Assert.IsFalse(replay.IsCompleted);
                cancel.Cancel();
                try
                {
                    await replay;
                    Assert.Fail("The canceled replay ran.");
                }
                catch (OperationCanceledException) { }
                Assert.IsNull(AppDomain.CurrentDomain.GetData(key));
                Assert.AreEqual(3, GetHistoryTotal());
            }
            finally
            {
                missing.SetValue(null, original);
                AppDomain.CurrentDomain.SetData(key, null);
            }
        }

        [Test]
        public async System.Threading.Tasks.Task RegisteredWarmHitProbesMissingFilesOffTheEditorThread()
        {
            using var consent = new Services.ScopedConsentTestState(ToolName);
            CommandRegistry.Initialize();
            var request = ThreadProbe();
            int mainThread = System.Threading.Thread.CurrentThread.ManagedThreadId;
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            var missing = typeof(ExecuteCode).GetField("_missingAssemblyPaths", flags);
            var generation = typeof(ExecuteCode).GetField("_cachedAssemblyGeneration", flags);
            var paths = typeof(ExecuteCode).GetMethod("GetAssemblyPaths", flags);
            for (int i = 0; i < 3; i++)
                await CommandRegistry.InvokeCommandAsync(ToolName, request);
            paths.Invoke(null, null);
            var original = missing.GetValue(null);
            string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            var absent = Enumerable.Range(0, 500).Select(i => Path.Combine(root, i + ".dll")).ToArray();
            try
            {
                var syncTimes = new double[7];
                var postedTimes = new double[7];
                for (int i = 0; i < syncTimes.Length; i++)
                {
                    missing.SetValue(null, absent);
                    var timer = System.Diagnostics.Stopwatch.StartNew();
                    var control = ExecuteCode.HandleCommand(request);
                    syncTimes[i] = timer.Elapsed.TotalMilliseconds;
                    Assert.AreEqual(mainThread, ToJObject(control)["data"]["result"].Value<int>());
                    missing.SetValue(null, absent);
                    timer.Restart();
                    var pending = CommandRegistry.InvokeCommandAsync(ToolName, request);
                    postedTimes[i] = timer.Elapsed.TotalMilliseconds;
                    Assert.IsFalse(pending.IsCompleted);
                    Assert.AreEqual(mainThread, ToJObject(await pending)["data"]["result"].Value<int>());
                }
                Array.Sort(syncTimes);
                Array.Sort(postedTimes);
                UnityEngine.Debug.Log($"ExecuteCode 500 missing paths median: sync={syncTimes[3]:F2} ms, registered admission={postedTimes[3]:F2} ms.");
                missing.SetValue(null, absent);
                using var cancel = new System.Threading.CancellationTokenSource();
                int history = GetHistoryTotal();
                var cancelled = CommandRegistry.InvokeCommandAsync(ToolName, request, cancel.Token);
                cancel.Cancel();
                try
                {
                    await cancelled;
                    Assert.Fail("The canceled probe executed the snippet.");
                }
                catch (OperationCanceledException) { }
                Assert.AreEqual(history, GetHistoryTotal());
                int previous = (int)generation.GetValue(null);
                missing.SetValue(null, new[] { UnityAssembliesCompat.GetAssemblyPath(typeof(ExecuteCode).Assembly) });
                var recovered = ToJObject(await CommandRegistry.InvokeCommandAsync(ToolName, request));
                Assert.AreEqual(mainThread, recovered["data"]["result"].Value<int>());
                Assert.AreNotEqual(previous, (int)generation.GetValue(null));
            }
            finally
            {
                missing.SetValue(null, original);
            }
        }

        [Test]
        public async System.Threading.Tasks.Task RegisteredCompileRechecksCancellationAndConsentBeforeLoad()
        {
            using var consent = new Services.ScopedConsentTestState(ToolName);
            CommandRegistry.Initialize();
            var cache = MCPForUnity.Runtime.Helpers.DynamicCompilationCache.Shared;
            int before = cache.Count;
            using var source = new System.Threading.CancellationTokenSource();
            var cancelled = CommandRegistry.InvokeCommandAsync(ToolName, ThreadProbe(), source.Token);
            source.Cancel();
            try
            {
                await cancelled;
                Assert.Fail("Cancelled snippet executed.");
            }
            catch (OperationCanceledException) { }

            var revoked = CommandRegistry.InvokeCommandAsync(ToolName, ThreadProbe());
            Assert.IsTrue(consent.Service.Revoke(ToolName).DeniedInCurrentDomain);
            try
            {
                await revoked;
                Assert.Fail("Revoked snippet executed.");
            }
            catch (InvalidOperationException error)
            {
                StringAssert.Contains("disabled", error.Message);
            }
            Assert.AreEqual(before, cache.Count);
            Assert.AreEqual(0, GetHistoryTotal());
        }
#endif

        [Test]
        public void SubstantialSnippetCompilesAndRetainedHistoryStaysBounded()
        {
            string code = "/*" + new string('x', 70000) + "*/ return 42;";
            JObject result = ToJObject(ExecuteCode.HandleCommand(new JObject { ["action"] = "execute", ["code"] = code }));
            Assert.That(result.Value<bool>("success"), Is.True, result.ToString());
            Assert.That((int)result["data"]["result"], Is.EqualTo(42));
            MethodInfo add = typeof(ExecuteCode).GetMethod("AddToHistory", BindingFlags.Static | BindingFlags.NonPublic);
            for (int i = 0; i < 25; i++)
                add.Invoke(null, new object[] { new string('x', 512 * 1024), null, 0d, true, "auto" });
            Assert.That(GetHistoryTotal(), Is.EqualTo(16));
            ExecuteCode.HandleCommand(new JObject { ["action"] = "clear_history" });
            add.Invoke(null, new object[] { code, null, 0d, true, "auto" });
            Assert.That(GetHistoryTotal(), Is.EqualTo(1));
        }

        // ──────────────────── Execute: success cases ────────────────────

#if UNITY_EDITOR
        [TestCase(true)]
        [TestCase(false)]
        public void BudgetRefusalRechecksCancellationBeforeRecordingHistory(bool canceled)
        {
            var type = typeof(ExecuteCode).GetNestedType("Execution", BindingFlags.NonPublic);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var request = Activator.CreateInstance(type, flags, null, new object[] { "return 23;", "codedom", true }, null);
            var full = new MCPForUnity.Runtime.Helpers.DynamicCompilationCache(1);
            Assert.IsTrue(full.TryGetOrCompileSnippet("fixture", "used", () => typeof(ExecuteCode).Assembly, out _));
            type.GetField("cache", flags).SetValue(request, full);
            var token = new System.Threading.CancellationToken(canceled);
            object Start() => type.GetMethod("StartCore", flags).Invoke(request, new object[] { token, false });
            if (canceled)
            {
                var error = Assert.Throws<TargetInvocationException>(() => Start());
                Assert.IsInstanceOf<OperationCanceledException>(error.InnerException);
            }
            else
                Assert.IsFalse(ToJObject(Start()).Value<bool>("success"));
            Assert.AreEqual(canceled ? 0 : 1, GetHistoryTotal());
        }
#endif

        [Test]
        public void CodeDom_LongWindowsReferencesPreserveOriginalsAndCleanCopiesOnSuccessAndFailure()
        {
            if (Path.DirectorySeparatorChar != '\\')
                Assert.Ignore("Windows Mono compiler path-length regression.");
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            var type = typeof(ExecuteCode);
            var tempRoot = CreateTempDirectory();
            try
            {
                string marker = "LongReference" + Guid.NewGuid().ToString("N");
                string source = CompileVersionedAssembly(tempRoot, marker, "1.0.0.0", "public static class " + marker + " { public const int Value = 14; }");
                byte[] original = File.ReadAllBytes(source);
                string reference = Path.Combine(tempRoot, new string('x', 210) + ".dll");
                Assert.GreaterOrEqual(reference.Length, 260);
                File.Copy(source, reference);
                string copy = Path.Combine(tempRoot, "checked.dll");
                var getPaths = type.GetMethod("GetAssemblyPaths", flags);
                var pathsField = type.GetField("_cachedAssemblyPaths", flags);
                var filteredField = type.GetField("_cachedCodeDomAssemblyPaths", flags);
                string[] before = Directory.GetDirectories(Path.GetTempPath(), "mcp-codedom-refs-*");
                foreach (bool valid in new[] { true, false })
                {
                    var command = new JObject
                    {
                        ["action"] = "execute",
                        ["compiler"] = "codedom",
                        ["code"] = "return " + marker + (valid ? ".Value;" : ".Missing;"),
                    };
                    // Inject the discovery result only. The real filter,
                    // response file, compiler and history still run.
                    var paths = (string[])getPaths.Invoke(null, null);
                    pathsField.SetValue(null, paths.Union(new[] { reference }).ToArray());
                    filteredField.SetValue(null, null);
                    var response = ToJObject(ExecuteCode.HandleCommand(command));
                    Assert.AreEqual(valid, response.Value<bool>("success"), response.ToString());
                    if (valid)
                    {
                        Assert.AreEqual(14, (int)response["data"]["result"]);
                        var entries = ToJObject(ExecuteCode.HandleCommand(new JObject { ["action"] = "get_history" }))["data"]["entries"];
                        var replay = ToJObject(
                            ExecuteCode.HandleCommand(new JObject { ["action"] = "replay", ["history_id"] = (string)entries.Last["history_id"] })
                        );
                        Assert.AreEqual(14, (int)replay["data"]["result"], replay.ToString());
                    }
                    else
                        StringAssert.Contains("Missing", response.ToString());
                    // Embedded Mono FileStream may reject the original path.
                    File.Copy(reference, copy, true);
                    CollectionAssert.AreEqual(original, File.ReadAllBytes(copy));
                    CollectionAssert.AreEquivalent(before, Directory.GetDirectories(Path.GetTempPath(), "mcp-codedom-refs-*"));
                }
            }
            finally
            {
                type.GetMethod("OnDomainReload", flags).Invoke(null, null);
                Directory.Delete(tempRoot, true);
            }
        }

        [TestCase("auto")]
        [TestCase("codedom")]
        public void Execute_ObjectAliasResolvesUnityEngineObject(string compiler)
        {
            // Given both System and UnityEngine are imported by the wrapper.
            // When the snippet uses their otherwise ambiguous Object name.
            var result = ToJObject(
                ExecuteCode.HandleCommand(
                    new JObject
                    {
                        ["action"] = "execute",
                        ["code"] = "return typeof(Object).FullName;",
                        ["compiler"] = compiler,
                    }
                )
            );
            // Then the common Unity object spelling compiles on either backend.
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual("UnityEngine.Object", result["data"]["result"].Value<string>());
        }

        [TestCase("auto")]
        [TestCase("codedom")]
        public void Execute_DiagnosticsKeepSnippetLineNumbersAfterAlias(string compiler)
        {
            // Given an error on the second user line.
            // When the shared wrapper is compiled.
            var result = ToJObject(
                ExecuteCode.HandleCommand(
                    new JObject
                    {
                        ["action"] = "execute",
                        ["code"] = "int valid = 1;\nreturn MissingAliasRegressionSymbol;",
                        ["compiler"] = compiler,
                    }
                )
            );
            // Then wrapper imports do not shift the reported snippet line.
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("Line 2:", result["data"]["errors"].ToString());
            StringAssert.Contains("method body", result["data"].Value<string>("hint"));
            if (result["data"].Value<string>("compiler") == "codedom")
            {
                StringAssert.Contains("compiler='roslyn'", result["data"].Value<string>("hint"));
                StringAssert.DoesNotContain("C# 6", result["data"].Value<string>("hint"));
            }
        }

        [Test]
        public void Execute_ReturnString_ReturnsSuccess()
        {
            var result = Execute("return \"hello\";");

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual("hello", result["data"]["result"].Value<string>());
        }

        [Test]
        public void Execute_ReturnInt_ReturnsSuccess()
        {
            var result = Execute("return 42;");

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(42, result["data"]["result"].Value<int>());
        }

        [Test]
        public void Execute_ReturnNull_NoResultValue()
        {
            var result = Execute("int x = 1; return null;");

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            // data may contain compiler info but should not have a "result" key
            var data = result["data"] as JObject;
            if (data != null)
                Assert.IsNull(data["result"], "Expected no 'result' key when code returns null");
        }

        [Test]
        public void Execute_VoidReturn_Succeeds()
        {
            var result = Execute("UnityEngine.Debug.Log(\"test\");");

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.IsNull(result["data"]["result"]);
        }

        [TestCase("auto")]
        [TestCase("codedom")]
        public void Execute_ConditionalReturn_AllowsFallthrough(string compiler)
        {
            var result = ToJObject(
                ExecuteCode.HandleCommand(
                    new JObject
                    {
                        ["action"] = "execute",
                        ["code"] = "int x = 1; if (x == 2) return x; // final comment",
                        ["compiler"] = compiler,
                    }
                )
            );

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.IsNull(result["data"]["result"]);
        }

        [Test]
        public void Execute_NestedUnityValue_PreservesStructureAndPrecision()
        {
            var result = Execute("return new { position = new Vector3(1.234567f, 2.345678f, 3.456789f), count = 42 };");

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var value = result["data"]["result"];
            Assert.AreEqual(42, value["count"].Value<int>());
            Assert.AreEqual(1.234567f, value["position"]["x"].Value<float>());
            Assert.AreEqual(2.345678f, value["position"]["y"].Value<float>());
            Assert.AreEqual(3.456789f, value["position"]["z"].Value<float>());
        }

        [Test]
        public void Execute_MatrixResult_UsesRawElements()
        {
            var result = Execute("return new Matrix4x4();");

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var value = result["data"]["result"] as JObject;
            Assert.IsNotNull(value, result.ToString());
            Assert.AreEqual(16, value.Count);
            Assert.AreEqual(0f, value["m00"].Value<float>());
            Assert.AreEqual(0f, value["m33"].Value<float>());
        }

        [Test]
        public void Execute_UnityAPI_CanAccessSceneManager()
        {
            var result = Execute("var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();\n" + "return scene.name;");

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.IsNotNull(result["data"]["result"]);
        }

        [Test]
        public void Execute_Generics_ListOfString()
        {
            var result = Execute("var list = new System.Collections.Generic.List<string>();\n" + "list.Add(\"a\"); list.Add(\"b\");\n" + "return list;");

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var arr = result["data"]["result"] as JArray;
            Assert.IsNotNull(arr, "Expected array result");
            Assert.AreEqual(2, arr.Count);
        }

        [Test]
        public void Execute_LINQ_SelectWorks()
        {
            var result = Execute("var nums = new int[] { 1, 2, 3 };\n" + "return nums.Select(n => n * 2).ToList();");

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var arr = result["data"]["result"] as JArray;
            Assert.IsNotNull(arr);
            Assert.AreEqual(3, arr.Count);
            Assert.AreEqual(2, arr[0].Value<int>());
            Assert.AreEqual(6, arr[2].Value<int>());
        }

        [Test]
        public void Execute_Dictionary_ReturnsStructured()
        {
            var result = Execute("var dict = new Dictionary<string, int> { { \"a\", 1 }, { \"b\", 2 } };\n" + "return dict;");

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.IsNotNull(result["data"]["result"]);
        }

        // ──────────────────── Execute: error cases ────────────────────

        [Test]
        public void Execute_CompilationError_ReturnsErrors()
        {
            var result = Execute("int x = \"not an int\";");

            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("Compilation failed", result.Value<string>("error"));
            Assert.IsNotNull(result["data"]["errors"]);
        }

        [Test]
        public void Execute_RuntimeException_ReturnsError()
        {
            var result = Execute("throw new System.Exception(\"boom\");");

            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("boom", result.Value<string>("error"));
            Assert.IsNull(result["data"]["innerMessage"]);
        }

        [Test]
        public void Execute_NestedInvocationPreservesTheWrapperAndBoundedCause()
        {
            var result = Execute("var method = typeof(int).GetMethod(\"Parse\", new[] {typeof(string)}); return method.Invoke(null, new object[] {\"bad\"});");
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.AreEqual("TargetInvocationException", (string)result["data"]["exceptionType"]);
            Assert.AreEqual("FormatException", (string)result["data"]["innerExceptionType"]);
            Assert.IsNotEmpty((string)result["data"]["innerMessage"]);
            var longError = Execute("throw new System.Reflection.TargetInvocationException(new InvalidOperationException(new string('x', 2000)));");
            Assert.AreEqual(new string('x', 1024) + "…", (string)longError["data"]["innerMessage"]);
            var badCount = Execute("return typeof(int).GetMethod(\"Parse\", new[] {typeof(string)}).Invoke(null, null);");
            Assert.AreEqual("TargetParameterCountException", (string)badCount["data"]["exceptionType"]);
            Assert.IsNull(badCount["data"]["innerMessage"]);
        }

        [Test]
        public void Execute_MissingCode_ReturnsError()
        {
            var result = ToJObject(ExecuteCode.HandleCommand(new JObject { ["action"] = "execute" }));

            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("code", result.Value<string>("error").ToLowerInvariant());
        }

        [Test]
        public void Execute_EmptyCode_ReturnsError()
        {
            var result = ToJObject(ExecuteCode.HandleCommand(new JObject { ["action"] = "execute", ["code"] = "   " }));

            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
        }

        [TestCase("unknown")]
        [TestCase("")]
        public void Execute_InvalidCompiler_RejectsBeforeExecuting(string compiler)
        {
            var result = ToJObject(
                ExecuteCode.HandleCommand(
                    new JObject
                    {
                        ["action"] = "execute",
                        ["code"] = "return 1;",
                        ["compiler"] = compiler,
                    }
                )
            );

            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("compiler", result.Value<string>("error"));
            Assert.AreEqual(0, GetHistoryTotal());
        }

        // ──────────────────── Safety checks ────────────────────

        [Test]
        public void Execute_SafetyChecks_BlocksFileDelete()
        {
            var result = Execute("System.IO.File.Delete(\"x\");");

            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("Blocked pattern", result.Value<string>("error"));
        }

        [Test]
        public void Execute_SafetyChecks_BlocksProcessStart()
        {
            var result = Execute("Process.Start(\"cmd\");");

            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("Blocked pattern", result.Value<string>("error"));
        }

        [TestCase("EditorApplication.ExecuteMenuItem(\"File/Exit\");")]
        [TestCase("EditorApplication.ExecuteMenuItem(\"File/Quit\");")]
        [TestCase("System.Environment.Exit(0);")]
        [TestCase("EditorApplication.OpenProject(\"C:/Other\");")]
        [TestCase("EditorApplication.ExecuteMenuItem(\"File/Open Project...\");")]
        [TestCase("System.Environment.FailFast(\"stop\");")]
        [TestCase("System.Diagnostics.Process.GetCurrentProcess().Kill();")]
        public void Execute_SafetyChecks_BlocksEditorQuitRoutes(string code)
        {
            var result = Execute(code);

            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("Blocked pattern", result.Value<string>("error"));
        }

        [Test]
        public void Execute_SafetyChecks_BlocksInfiniteLoop()
        {
            var result = Execute("while (true) { }");

            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("Blocked pattern", result.Value<string>("error"));
        }

        [Test]
        public void Execute_SafetyChecksDisabled_AllowsBlockedPattern()
        {
            var result = ToJObject(
                ExecuteCode.HandleCommand(
                    new JObject
                    {
                        ["action"] = "execute",
                        ["code"] = "while (true) { break; }  return null;",
                        ["safety_checks"] = false,
                    }
                )
            );

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(0.5)]
        public void Execute_NumericSafetyFlag_RejectsBeforeExecuting(object safetyChecks)
        {
            var result = ToJObject(
                ExecuteCode.HandleCommand(
                    new JObject
                    {
                        ["action"] = "execute",
                        ["code"] = "while (true) { break; } return 1;",
                        ["safety_checks"] = JToken.FromObject(safetyChecks),
                    }
                )
            );

            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("safety_checks", result.Value<string>("error"));
            Assert.AreEqual(0, GetHistoryTotal());
        }

        // ──────────────────── History ────────────────────

        [Test]
        public void GetHistory_Empty_ReturnsZero()
        {
            var result = ToJObject(ExecuteCode.HandleCommand(new JObject { ["action"] = "get_history" }));

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(0, result["data"]["total"].Value<int>());
        }

        [Test]
        public void GetHistory_AfterExecution_RecordsEntry()
        {
            Execute("return 1;");

            var result = ToJObject(ExecuteCode.HandleCommand(new JObject { ["action"] = "get_history" }));

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(1, result["data"]["total"].Value<int>());
            var entries = result["data"]["entries"] as JArray;
            Assert.IsNotNull(entries);
            Assert.AreEqual(1, entries.Count);
            Assert.IsTrue(entries[0]["success"].Value<bool>());
        }

        [Test]
        public void GetHistory_Limit_RespectsParameter()
        {
            Execute("return 1;");
            Execute("return 2;");
            Execute("return 3;");

            var result = ToJObject(ExecuteCode.HandleCommand(new JObject { ["action"] = "get_history", ["limit"] = 2 }));

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(3, result["data"]["total"].Value<int>());
            var entries = result["data"]["entries"] as JArray;
            Assert.AreEqual(2, entries.Count);
        }

        [TestCase(0.5)]
        [TestCase(true)]
        public void GetHistory_NonIntegerLimit_ReturnsError(object limit)
        {
            var result = ToJObject(ExecuteCode.HandleCommand(new JObject { ["action"] = "get_history", ["limit"] = JToken.FromObject(limit) }));

            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("limit", result.Value<string>("error"));
        }

        [Test]
        public void ClearHistory_RemovesAll()
        {
            Execute("return 1;");
            Execute("return 2;");

            var clearResult = ToJObject(ExecuteCode.HandleCommand(new JObject { ["action"] = "clear_history" }));
            Assert.IsTrue(clearResult.Value<bool>("success"), clearResult.ToString());

            var historyResult = ToJObject(ExecuteCode.HandleCommand(new JObject { ["action"] = "get_history" }));
            Assert.AreEqual(0, historyResult["data"]["total"].Value<int>());
        }

        // ──────────────────── Replay ────────────────────

        [Test]
        public void Replay_ValidIndex_ReExecutes()
        {
            Execute("return 42;");

            var result = ToJObject(ExecuteCode.HandleCommand(new JObject { ["action"] = "replay", ["index"] = 0 }));

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(42, result["data"]["result"].Value<int>());
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReplayByIdentitySurvivesEvictionAndRefusesExpiredEntries(bool bySize)
        {
            var add = typeof(ExecuteCode).GetMethod("AddToHistory", BindingFlags.Static | BindingFlags.NonPublic);
            void Append(string text) => add.Invoke(null, new object[] { text, null, 0d, true, "auto" });
            JArray Entries() => (JArray)ToJObject(ExecuteCode.HandleCommand(new JObject { ["action"] = "get_history", ["limit"] = 50 }))["data"]["entries"];
            JObject Replay(string key) => ToJObject(ExecuteCode.HandleCommand(new JObject { ["action"] = "replay", ["history_id"] = key }));
            var filler = bySize ? new string('x', 512 * 1024) : "return 0;";
            for (int i = 0; i < (bySize ? 16 : 49); i++)
                Append(filler);
            var removed = (string)Entries().First["history_id"];
            Append("return 49;");
            var selected = (string)Entries().Last["history_id"];
            Append(filler);
            Assert.IsFalse((bool)Replay(removed)["success"]);
            Assert.AreEqual(49, (int)Replay(selected)["data"]["result"]);
            ExecuteCode.HandleCommand(new JObject { ["action"] = "clear_history" });
            Append("return 1;");
            Assert.IsFalse((bool)Replay(selected)["success"]);
            Assert.AreEqual(1, GetHistoryTotal());
        }

        [Test]
        public void HistoryPreviewKeepsSupplementaryCharactersIntact()
        {
            var add = typeof(ExecuteCode).GetMethod("AddToHistory", BindingFlags.Static | BindingFlags.NonPublic);
            var failure = new MCPForUnity.Editor.Helpers.ErrorResponse(new string('e', 199) + "\U0001f600");
            add.Invoke(null, new object[] { new string('a', 499) + "\U0001f600", failure, 1d, true, "auto" });
            var entry = ToJObject(ExecuteCode.HandleCommand(new JObject { ["action"] = "get_history" }))["data"]["entries"][0];
            Assert.AreEqual(new string('a', 499) + "...", (string)entry["codePreview"]);
            Assert.AreEqual(new string('e', 199) + "...", (string)entry["resultPreview"]);
        }

        [Test]
        public void Replay_InvalidIndex_ReturnsError()
        {
            Execute("return 1;");

            var result = ToJObject(ExecuteCode.HandleCommand(new JObject { ["action"] = "replay", ["index"] = 99 }));

            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("Invalid history index", result.Value<string>("error"));
        }

        [TestCase(-0.5)]
        [TestCase(0.5)]
        [TestCase(1.5)]
        [TestCase(true)]
        [TestCase(false)]
        public void Replay_NonIntegerIndex_DoesNotExecute(object index)
        {
            Execute("return 1;");
            Execute("return 2;");
            Execute("return 3;");

            var result = ToJObject(ExecuteCode.HandleCommand(new JObject { ["action"] = "replay", ["index"] = JToken.FromObject(index) }));

            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("index", result.Value<string>("error"));
            Assert.AreEqual(3, GetHistoryTotal(), "Invalid replay must not execute or append history.");
        }

        [Test]
        public void Replay_EmptyHistory_ReturnsError()
        {
            var result = ToJObject(ExecuteCode.HandleCommand(new JObject { ["action"] = "replay", ["index"] = 0 }));

            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
        }

        // ──────────────────── Action validation ────────────────────

        [Test]
        public void UnknownAction_ReturnsError()
        {
            var result = ToJObject(ExecuteCode.HandleCommand(new JObject { ["action"] = "invalid_action" }));

            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("Unknown action", result.Value<string>("error"));
        }

        [Test]
        public void NullParams_ReturnsError()
        {
            var result = ToJObject(ExecuteCode.HandleCommand(null));

            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
        }

        // ──────────────────── CodeDom backend ────────────────────

        [TestCase("", "\uFEFF", 0, 0, true)]
        [TestCase("", " \uFEFF\r\n", 0, 0, true)]
        [TestCase("", "", 0, 0, false)]
        [TestCase("", "Compiler failed", 0, 0, false)]
        [TestCase("CS0001", "\uFEFF", 0, 0, false)]
        [TestCase("", "\uFEFF", 1, 0, false)]
        [TestCase("", "\uFEFF", 0, 1, false)]
        public void FixtureCompiler_BomWorkaroundDoesNotHideRealDiagnostics(string number, string text, int line, int column, bool expected)
        {
            // Given either the observed Mono BOM artifact or a genuine diagnostic.
            var diagnostic = new CompilerError("", line, column, number, text);
            // When classifying the fixture compiler output.
            bool ignored = IsStandaloneBomDiagnostic(diagnostic);
            // Then only an unlocated BOM-only diagnostic is eligible for the workaround.
            Assert.AreEqual(expected, ignored);
        }

        // Regression for CoplayDev/unity-mcp#1144: large projects (~100+ asmdefs) blew past the
        // Windows 32 KB CreateProcess limit because every reference became an inline /r: flag.
        // The fix routes references through a @responsefile, so this just verifies that the
        // codedom path still compiles and runs end-to-end.
        [Test]
        public void Execute_CodedomBackend_CompilesAndRuns()
        {
            var result = ToJObject(
                ExecuteCode.HandleCommand(
                    new JObject
                    {
                        ["action"] = "execute",
                        ["code"] = "return 1 + 1;",
                        ["compiler"] = "codedom",
                    }
                )
            );

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(2, result["data"]["result"].Value<int>());
            Assert.AreEqual("codedom", result["data"]["compiler"].Value<string>());
        }

        [Test]
        public void Execute_CodedomBackend_ResolvesUnityTypes()
        {
            var result = ToJObject(
                ExecuteCode.HandleCommand(
                    new JObject
                    {
                        ["action"] = "execute",
                        ["code"] = "return UnityEngine.Application.unityVersion;",
                        ["compiler"] = "codedom",
                    }
                )
            );

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.IsNotNull(result["data"]["result"]);
        }

        [Test]
        public void FilterAssemblyPathsForCodeDom_WithNetstandard_PreservesSystemSecurity()
        {
            var tempRoot = CreateTempDirectory();
            try
            {
                var netstandardPath = CompileVersionedAssembly(tempRoot, "netstandard", "2.0.0.0");
                var securityFixturePath = CompileVersionedAssembly(tempRoot, "SystemSecurityFixture", "4.0.0.0");
                var systemSecurityPath = Path.Combine(Path.GetDirectoryName(securityFixturePath), "System.Security.dll");
                File.Copy(securityFixturePath, systemSecurityPath);

                var filtered = ExecuteCode.FilterAssemblyPathsForCodeDom(new[] { netstandardPath, systemSecurityPath });

                CollectionAssert.Contains(filtered, systemSecurityPath);
            }
            finally
            {
                Directory.Delete(tempRoot, true);
            }
        }

        [Test]
        public void FilterAssemblyPathsForCodeDom_DuplicateNames_PrefersReferencedVersion()
        {
            var tempRoot = CreateTempDirectory();
            try
            {
                var assemblyName = "McpCodeDomDuplicate" + Guid.NewGuid().ToString("N");
                var referencedPath = CompileVersionedAssembly(tempRoot, assemblyName, "1.0.0.0");
                var newerPath = CompileVersionedAssembly(tempRoot, assemblyName, "2.0.0.0");
                LoadAssemblyReferencing(referencedPath);

                var paths = new[] { newerPath, referencedPath };
                var cachedPaths = typeof(ExecuteCode).GetField("_cachedAssemblyPaths", BindingFlags.Static | BindingFlags.NonPublic);
                var cachedFilter = typeof(ExecuteCode).GetField("_cachedCodeDomAssemblyPaths", BindingFlags.Static | BindingFlags.NonPublic);
                var reload = typeof(ExecuteCode).GetMethod("OnDomainReload", BindingFlags.Static | BindingFlags.NonPublic);
                reload.Invoke(null, null);
                cachedPaths.SetValue(null, paths);
                string[] filtered;
                try
                {
                    var original = File.ReadAllBytes(referencedPath);
                    File.WriteAllText(referencedPath, "incomplete");
                    Assert.AreEqual(2, ExecuteCode.FilterAssemblyPathsForCodeDom(paths).Length);
                    Assert.IsNull(cachedFilter.GetValue(null), "Transient metadata failures cannot publish a final selection.");
                    File.WriteAllBytes(referencedPath, original);
                    filtered = ExecuteCode.FilterAssemblyPathsForCodeDom(paths);
                    Assert.AreSame(filtered, ExecuteCode.FilterAssemblyPathsForCodeDom(paths));
                }
                finally
                {
                    reload.Invoke(null, null);
                }
                Assert.AreEqual(1, filtered.Length);
                Assert.AreEqual(referencedPath, filtered[0]);
            }
            finally
            {
                Directory.Delete(tempRoot, true);
            }
        }

        [Test]
        public void FilterAssemblyPathsForCodeDom_CachedAssemblyPaths_ReusesResultUntilDomainReload()
        {
            var tempRoot = CreateTempDirectory();
            var cachedAssemblyPathsField = typeof(ExecuteCode).GetField("_cachedAssemblyPaths", BindingFlags.NonPublic | BindingFlags.Static);
            var cachedCodeDomAssemblyPathsField = typeof(ExecuteCode).GetField("_cachedCodeDomAssemblyPaths", BindingFlags.NonPublic | BindingFlags.Static);
            var onDomainReload = typeof(ExecuteCode).GetMethod("OnDomainReload", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(cachedAssemblyPathsField);
            Assert.IsNotNull(cachedCodeDomAssemblyPathsField);
            Assert.IsNotNull(onDomainReload);

            try
            {
                onDomainReload.Invoke(null, null);
                var assemblyName = "McpCodeDomCache" + Guid.NewGuid().ToString("N");
                var olderPath = CompileVersionedAssembly(tempRoot, assemblyName, "1.0.0.0");
                var newerPath = CompileVersionedAssembly(tempRoot, assemblyName, "2.0.0.0");
                var cachedAssemblyPaths = new[] { olderPath, newerPath };
                cachedAssemblyPathsField.SetValue(null, cachedAssemblyPaths);

                var first = ExecuteCode.FilterAssemblyPathsForCodeDom(cachedAssemblyPaths);
                Assert.AreEqual(1, first.Length);

                File.WriteAllText(olderPath, "invalidated");
                File.WriteAllText(newerPath, "invalidated");
                var second = ExecuteCode.FilterAssemblyPathsForCodeDom(cachedAssemblyPaths);
                Assert.AreSame(first, second);

                onDomainReload.Invoke(null, null);
                cachedAssemblyPathsField.SetValue(null, cachedAssemblyPaths);
                var afterReload = ExecuteCode.FilterAssemblyPathsForCodeDom(cachedAssemblyPaths);
                Assert.AreNotSame(first, afterReload);
                Assert.AreEqual(2, afterReload.Length);
            }
            finally
            {
                onDomainReload.Invoke(null, null);
                Directory.Delete(tempRoot, true);
            }
        }

        // ──────────────────── Helpers ────────────────────

        private static int GetHistoryTotal()
        {
            return ToJObject(ExecuteCode.HandleCommand(new JObject { ["action"] = "get_history" }))["data"]["total"].Value<int>();
        }

        private static string CreateTempDirectory()
        {
            var path = Path.Combine(Path.GetTempPath(), "UnityMCPTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        private static string CompileVersionedAssembly(
            string tempRoot,
            string assemblyName,
            string version,
            string declaration = "public sealed class VersionMarker { }"
        )
        {
            var outputDirectory = Path.Combine(tempRoot, version);
            Directory.CreateDirectory(outputDirectory);
            var outputPath = Path.Combine(outputDirectory, assemblyName + ".dll");
            var source = "using System.Reflection;\n" + "[assembly: AssemblyVersion(\"" + version + "\")]\n" + declaration;

            using (var provider = new CSharpCodeProvider())
            {
                var parameters = new CompilerParameters
                {
                    GenerateExecutable = false,
                    GenerateInMemory = false,
                    OutputAssembly = outputPath,
                };
                var results = provider.CompileAssemblyFromSource(parameters, source);
                AssertCompilerSuccess(results, outputPath);
                var identity = AssemblyName.GetAssemblyName(outputPath);
                Assert.AreEqual(assemblyName, identity.Name);
                Assert.AreEqual(new Version(version), identity.Version);
            }

            return outputPath;
        }

        private static void LoadAssemblyReferencing(string referencedAssemblyPath)
        {
            // Mono CodeDom can report the compiler's standalone BOM as an error and
            // then refuse CompiledAssembly even after successfully writing a DLL.
            // Keep the fixture on disk and verify the result before loading its bytes.
            string outputPath = Path.Combine(Path.GetDirectoryName(referencedAssemblyPath), "ReferenceHolder-" + Guid.NewGuid().ToString("N") + ".dll");
            using (var provider = new CSharpCodeProvider())
            {
                var parameters = new CompilerParameters
                {
                    GenerateExecutable = false,
                    GenerateInMemory = false,
                    OutputAssembly = outputPath,
                };
                parameters.ReferencedAssemblies.Add(referencedAssemblyPath);

                var results = provider.CompileAssemblyFromSource(
                    parameters,
                    "public static class ReferenceHolder { " + "public static System.Type Get() { return typeof(VersionMarker); } }"
                );
                AssertCompilerSuccess(results, outputPath);
                var assembly = UnityAssembliesCompat.LoadFromBytes(File.ReadAllBytes(outputPath));
                var expected = AssemblyName.GetAssemblyName(referencedAssemblyPath);
                Assert.IsTrue(
                    assembly.GetReferencedAssemblies().Any(reference => reference.Name == expected.Name && reference.Version.Equals(expected.Version)),
                    "The fixture must load a genuine reference to the requested assembly version."
                );
            }
        }

        private static void AssertCompilerSuccess(CompilerResults results, string outputPath)
        {
            var errors = results
                .Errors.Cast<CompilerError>()
                .Where(error => !error.IsWarning)
                .Where(error => !IsStandaloneBomDiagnostic(error))
                .Select(error => error.ToString())
                .ToArray();
            Assert.AreEqual(0, results.NativeCompilerReturnValue, "Fixture compiler failed: " + string.Join("\n", errors));
            CollectionAssert.IsEmpty(errors);
            Assert.IsTrue(File.Exists(outputPath), "Fixture compiler produced no DLL.");
            Assert.DoesNotThrow(() => AssemblyName.GetAssemblyName(outputPath), "Fixture compiler output must be a readable managed assembly.");
        }

        private static bool IsStandaloneBomDiagnostic(CompilerError error)
        {
            // Do not hide ordinary empty errors: this workaround is only for the
            // observed, unlocated BOM emitted by Unity's installed Mono compiler.
            string text = error.ErrorText ?? "";
            return string.IsNullOrEmpty(error.ErrorNumber)
                && error.Line == 0
                && error.Column == 0
                && text.IndexOf('\uFEFF') >= 0
                && text.Trim('\uFEFF', ' ', '\t', '\r', '\n').Length == 0;
        }

        private static JObject Execute(string code)
        {
            return ToJObject(ExecuteCode.HandleCommand(new JObject { ["action"] = "execute", ["code"] = code }));
        }

        // ──────────────────── Compiled-assembly cache (issue #1351) ────────────────────

        [Test]
        public void Execute_SameSnippetTwice_DoesNotLoadASecondAssembly()
        {
            // Every compile loads a fresh "MCPDynamic" image that Mono cannot
            // unload, so an uncached recompile leaks one assembly per call.
            const string snippet = "return 41 + 1;";

            // Warm the cache: this call is expected to add exactly one assembly.
            var first = Execute(snippet);
            Assert.IsTrue(first.Value<bool>("success"), first.ToString());

            int loadedBefore = UnityAssembliesCompat.GetLoadedAssemblies().Length;

            var second = Execute(snippet);
            Assert.IsTrue(second.Value<bool>("success"), second.ToString());
            Assert.AreEqual(42, second["data"]["result"].Value<int>());

            int loadedAfter = UnityAssembliesCompat.GetLoadedAssemblies().Length;
            Assert.AreEqual(loadedBefore, loadedAfter, "Re-executing an identical snippet loaded another assembly; the compile cache did not hit.");
        }

        [Test]
        public void Execute_DifferentSnippets_StillCompileIndependently()
        {
            var a = Execute("return 1;");
            var b = Execute("return 2;");

            Assert.IsTrue(a.Value<bool>("success"), a.ToString());
            Assert.IsTrue(b.Value<bool>("success"), b.ToString());
            Assert.AreEqual(1, a["data"]["result"].Value<int>());
            Assert.AreEqual(2, b["data"]["result"].Value<int>());
        }
    }
}

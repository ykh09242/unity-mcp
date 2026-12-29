using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Editor.Tools.Prefabs;
using MCPForUnity.Runtime.Helpers;
using MCPForUnityTests.Editor.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace MCPForUnityTests.Editor.Tools
{
    public class BatchTargetPreviewTests
    {
        private readonly PrefabTestSceneFixture fixture = new PrefabTestSceneFixture();
        private readonly Dictionary<string, bool> enabled = new Dictionary<string, bool>();
        private MCPForUnityTests.Editor.Services.ScopedConsentTestState consent;
        private GameObject root;
        private string folder;

        [OneTimeSetUp]
        public void Bootstrap() => fixture.PrepareRunnerBootstrap();

        [OneTimeTearDown]
        public void Restore() => fixture.RestoreRunnerBootstrap();

        [SetUp]
        public void SetUp()
        {
            fixture.Create("McpBatchPreview_", Guid.NewGuid().ToString("N"));
            root = new GameObject("BatchPreviewRoot");
            folder = "Assets/__McpBatchPreview_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", folder.Substring(7));
            consent = new MCPForUnityTests.Editor.Services.ScopedConsentTestState("batch_execute");
            foreach (string tool in new[] { "gameobject_edit", "asset_edit", "prefab_contents" })
            {
                enabled.Add(tool, MCPServiceLocator.ToolDiscovery.IsToolEnabled(tool));
                MCPServiceLocator.ToolDiscovery.SetToolEnabled(tool, true);
            }
            CommandRegistry.Initialize();
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var item in enabled)
                MCPServiceLocator.ToolDiscovery.SetToolEnabled(item.Key, item.Value);
            enabled.Clear();
            BatchPreviewCallbackProbe.OnDisabled = null;
            consent?.Dispose();
            Undo.ClearAll();
            fixture.Close();
            if (AssetDatabase.IsValidFolder(folder))
                AssetDatabase.DeleteAsset(folder);
        }

        private JObject Edit(GameObject target = null) =>
            new JObject
            {
                ["tool"] = "gameobject_edit",
                ["params"] = new JObject
                {
                    ["action"] = "modify",
                    ["target"] = (target != null ? target : root).GetInstanceIDCompat(),
                    ["search_method"] = "by_id",
                    ["position"] = new JArray(1, 2, 3),
                },
            };

        private JObject Move(string source, string destination) =>
            new JObject
            {
                ["tool"] = "asset_edit",
                ["params"] = new JObject
                {
                    ["action"] = "move",
                    ["path"] = source,
                    ["destination"] = destination,
                },
            };

        private static JObject Preview(JArray commands) =>
            JObject.FromObject(BatchExecute.ValidateCommand(new JObject { ["commands"] = commands, ["previewScope"] = "targets" }));

        private static async Task<JObject> Apply(JArray commands, JToken preview) =>
            JObject.FromObject(await BatchExecute.HandleCommand(new JObject { ["commands"] = commands, ["preview"] = preview.DeepClone() }));

        [Test]
        public async Task OversizedNumbersRejectOnlyTheirOwnObservationAndInvalidateForgedVersions()
        {
            var large = Edit();
            large["params"]["target"] = 99999999999L;
            var huge = Edit();
            huge["params"]["target"] = JToken.Parse("18446744073709551616");
            var vector = Edit();
            vector["params"]["position"][0] = JToken.Parse("18446744073709551616");
            var result = Preview(new JArray(large, huge, vector, Edit()));
            var items = result.SelectToken("data.validation.items");
            for (int index = 0; index < 3; index++)
                Assert.AreEqual("rejected", (string)items[index]["status"], result.ToString());
            Assert.AreEqual("valid", (string)items[3]["status"], result.ToString());
            var commands = new JArray(Edit());
            var guard = Guard(Preview(commands));
            foreach (string version in new[] { "99999999999", "18446744073709551616" })
            {
                guard["contractVersion"] = JToken.Parse(version);
                var rejected = await Apply(commands, guard);
                Assert.AreEqual(0, rejected["data"].Value<int>("attemptedCount"), rejected.ToString());
                Assert.AreEqual(Vector3.zero, root.transform.localPosition);
            }
        }

        [TestCase("{tool:'gameobject_edit',param:{action:'modify'}}", "param")]
        [TestCase("{tool:'gameobject_edit',params:{action:'modify',componentsToAdd:[{typeName:'Light',mass:1}]}}", "mass")]
        [TestCase("{tool:'gameobject_create',params:{action:'create',name:'Probe',components_to_add:[{typeName:'Light',type_name:'Camera'}]}}", "type_name")]
        [TestCase(
            "{tool:'prefab_contents',params:{action:'modify_contents',create_child:[{name:'A'},{name:'B',components_to_ad:['Light']}]}}",
            "components_to_ad"
        )]
        [TestCase("{tool:'manage_prefabs',params:{action:'modify_contents',createChild:{name:'B',componentsToAdd:[{type_name:'Light',mass:1}]}}}", "mass")]
        public async Task MalformedLaterCommandBlocksBothPreviewAndDispatch(string json, string key)
        {
            var commands = new JArray(Edit(), JObject.Parse(json));
            var input = new JObject { ["commands"] = commands };
            foreach (var response in new[] { Preview(commands), JObject.FromObject(await BatchExecute.HandleCommand(input)) })
            {
                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                Assert.AreEqual(0, response["data"].Value<int>("attemptedCount"));
                StringAssert.Contains($"'{key}'", (string)response.SelectToken("data.results[0].error"));
            }
            Assert.AreEqual(Vector3.zero, root.transform.localPosition);
        }

        [Test]
        public async Task ForeignCompilationBlocksEachTargetObservationAndGuardedApply()
        {
            var commands = new JArray(Edit());
            var guard = Guard(Preview(commands));
            var reservation = CompilationJobTracker.Reservation;
            Assert.IsNull(reservation.State);
            string generation = reservation.Reserve(Guid.NewGuid().ToString("N"), EditorApplication.timeSinceStartup + 1000);
            try
            {
                for (int request = 0; request < 3; request++)
                {
                    var preview = Preview(commands);
                    Assert.AreEqual("native_job_active", (string)preview.SelectToken("data.validation.items[0].reason"));
                    var apply = await Apply(commands, guard);
                    Assert.AreEqual("native_job_active", (string)apply.SelectToken("data.outcomes[0].reason"));
                    Assert.AreEqual(0, apply["data"].Value<int>("attemptedCount"));
                    Assert.AreEqual(Vector3.zero, root.transform.localPosition);
                    Assert.AreEqual(generation, reservation.State.Generation);
                }
            }
            finally
            {
                reservation.AbortBeforeStart(generation);
            }
        }

        private static JToken Guard(JObject response)
        {
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual("targets", (string)response.SelectToken("data.validation.scope"));
            Assert.IsNotNull(response.SelectToken("data.preview"));
            return response["data"]["preview"];
        }

        private string Asset(string name)
        {
            string path = folder + "/" + name + ".txt";
            File.WriteAllText(path, "original");
            AssetDatabase.ImportAsset(path);
            return path;
        }

        private string LargeAsset(int mebibytes = 8)
        {
            string path = Asset("LargeSource");
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None))
                stream.SetLength((long)mebibytes * 1024 * 1024);
            return path;
        }

        private static Task<object> BoundedPreview(JArray commands) =>
            BatchTargetPreview.PrepareCore(commands, true, new BatchTargetPreview.SynchronousHashBudget(), CancellationToken.None);

        private static void AssertBudgetExceeded(JObject response, int index)
        {
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.IsFalse(response.SelectToken("data.validation.complete").Value<bool>());
            Assert.AreEqual("incomplete", (string)response["data"]["validation"]["items"][index]["status"]);
            Assert.AreEqual("synchronous_hash_budget_exceeded", (string)response["data"]["validation"]["items"][index]["reason"]);
            Assert.AreEqual(JTokenType.Null, response["data"]["preview"].Type);
        }

        [Test]
        public async Task BoundedHashPreviewCountsSourceAndMetaAcrossCommands()
        {
            AssetDatabase.DisallowAutoRefresh();
            try
            {
                string first = Asset("First"),
                    second = Asset("Second");
                var commands = new JArray(Move(first, folder + "/FirstMoved.txt"), Move(second, folder + "/SecondMoved.txt"));
                long metaBytes = new FileInfo(first + ".meta").Length + new FileInfo(second + ".meta").Length;
                using (var stream = File.OpenWrite(first))
                    stream.SetLength(512 * 1024);
                using (var stream = File.OpenWrite(second))
                    stream.SetLength(512 * 1024 - metaBytes);
                JToken expected = Guard(Preview(commands));
                Assert.IsTrue(JToken.DeepEquals(expected, Guard(JObject.FromObject(await BoundedPreview(commands)))));

                // Both moves fit independently. One extra byte puts only the combined pass over budget.
                using (var stream = File.OpenWrite(second))
                    stream.SetLength(stream.Length + 1);
                AssertBudgetExceeded(JObject.FromObject(await BoundedPreview(commands)), 1);
                if (Application.platform != RuntimePlatform.WindowsEditor)
                {
                    AssertBudgetExceeded(Preview(commands), 1);
                    AssertBudgetExceeded(
                        JObject.FromObject(
                            await CommandRegistry.InvokeCommandAsync("batch_validate", new JObject { ["commands"] = commands, ["previewScope"] = "targets" })
                        ),
                        1
                    );
                    JObject applied = await Apply(commands, expected);
                    Assert.IsFalse(applied.Value<bool>("success"));
                    Assert.AreEqual(0, applied["data"].Value<int>("attemptedCount"));
                }
                using (File.Open(first, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                using (File.Open(second + ".meta", FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                Assert.IsFalse(File.Exists(folder + "/FirstMoved.txt"));
            }
            finally
            {
                AssetDatabase.AllowAutoRefresh();
            }
        }

        [Test]
        public async Task BoundedHashGuardDetectsSameLengthTailChanges()
        {
            string source = Asset("Source"),
                destination = folder + "/Moved.txt";
            var commands = new JArray(Edit(), Move(source, destination));
            AssetDatabase.DisallowAutoRefresh();
            try
            {
                using (var stream = File.OpenWrite(source))
                    stream.SetLength(512 * 1024);
                JToken guard = Guard(JObject.FromObject(await BoundedPreview(commands)));
                foreach (string path in new[] { source, source + ".meta" })
                {
                    var timestamp = File.GetLastWriteTimeUtc(path);
                    int original;
                    using (var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    {
                        stream.Seek(-1, SeekOrigin.End);
                        original = stream.ReadByte();
                        stream.Seek(-1, SeekOrigin.End);
                        stream.WriteByte((byte)(original ^ 1));
                    }
                    try
                    {
                        File.SetLastWriteTimeUtc(path, timestamp);
                        JToken changed = Guard(JObject.FromObject(await BoundedPreview(commands)));
                        Assert.IsFalse(JToken.DeepEquals(guard["revisions"][1], changed["revisions"][1]));
                        JObject result = await Apply(commands, guard);
                        Assert.IsFalse(result.Value<bool>("success"), result.ToString());
                        Assert.AreEqual(0, result["data"].Value<int>("attemptedCount"));
                        Assert.AreEqual(Vector3.zero, root.transform.localPosition);
                        Assert.IsFalse(File.Exists(destination));
                    }
                    finally
                    {
                        using (var stream = File.OpenWrite(path))
                        {
                            stream.Seek(-1, SeekOrigin.End);
                            stream.WriteByte((byte)original);
                        }
                        File.SetLastWriteTimeUtc(path, timestamp);
                    }
                }
            }
            finally
            {
                AssetDatabase.AllowAutoRefresh();
            }
        }

        [Test]
        public async Task AssetPreviewYieldsAndHonorsCancellationBeforeIssuingGuard()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor)
                Assert.Ignore("Cooperative file hashing requires the Windows read-sharing guarantee; other Editors retain synchronous hashing.");
            AssetDatabase.DisallowAutoRefresh();
            try
            {
                string path = LargeAsset();
                var commands = new JArray(Move(path, folder + "/Moved.txt"));
                using (var cancellation = new CancellationTokenSource())
                {
                    Task<object> pending = CommandRegistry.InvokeCommandAsync(
                        "batch_validate",
                        new JObject { ["commands"] = commands, ["previewScope"] = "targets" },
                        cancellation.Token
                    );
                    Assert.IsFalse(pending.IsCompleted, "Large-file hashing must yield the Editor thread.");
                    cancellation.Cancel();
                    try
                    {
                        await pending;
                        Assert.Fail("Cancellation must not issue a usable guard.");
                    }
                    catch (OperationCanceledException) { }
                }
                Assert.IsTrue(File.Exists(path));
                Assert.IsFalse(File.Exists(folder + "/Moved.txt"));
            }
            finally
            {
                AssetDatabase.AllowAutoRefresh();
            }
        }

        [Test]
        public async Task AsyncPreviewRechecksPermissionsAfterFileWork()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor)
                Assert.Ignore("Cooperative file hashing requires the Windows read-sharing guarantee; other Editors retain synchronous hashing.");
            AssetDatabase.DisallowAutoRefresh();
            try
            {
                string path = LargeAsset();
                Task<object> pending = CommandRegistry.InvokeCommandAsync(
                    "batch_validate",
                    new JObject { ["commands"] = new JArray(Move(path, folder + "/Moved.txt")), ["previewScope"] = "targets" }
                );
                MCPServiceLocator.ToolDiscovery.SetToolEnabled("asset_edit", false);
                JObject result = JObject.FromObject(await pending);
                Assert.IsFalse(result.Value<bool>("success"), result.ToString());
                Assert.IsTrue(File.Exists(path));
            }
            finally
            {
                AssetDatabase.AllowAutoRefresh();
            }
        }

        [Test]
        public async Task ParentRevocationDuringGuardVerificationNeverDispatchesFirstChild()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor)
                Assert.Ignore("Cooperative file hashing requires the Windows read-sharing guarantee; other Editors retain synchronous hashing.");
            AssetDatabase.DisallowAutoRefresh();
            try
            {
                string path = LargeAsset();
                string destination = folder + "/ConsentRevoked.txt";
                var commands = new JArray(Edit(), Move(path, destination));
                JToken guard = Guard(Preview(commands));
                Task<object> pending = BatchExecute.HandleCommand(new JObject { ["commands"] = commands, ["preview"] = guard });
                Assert.IsFalse(pending.IsCompleted, "Whole-batch verification must yield before child zero.");

                MCPServiceLocator.ToolDiscovery.SetToolEnabled("batch_execute", false);
                JObject response = JObject.FromObject(await pending);

                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                Assert.AreEqual(0, response.SelectToken("data.attemptedCount").Value<int>());
                Assert.AreEqual(2, response.SelectToken("data.notRunCount").Value<int>());
                Assert.AreEqual("not_started", (string)response.SelectToken("data.executionStatus"));
                Assert.AreEqual(Vector3.zero, root.transform.localPosition);
                Assert.IsTrue(File.Exists(path));
                Assert.IsFalse(File.Exists(destination));
                using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            }
            finally
            {
                AssetDatabase.AllowAutoRefresh();
            }
        }

        [Test]
        public async Task GuardedApplyCancellationSettlesFileWorkWithoutMutatingEarlierTarget()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor)
                Assert.Ignore("Cooperative file hashing requires the Windows read-sharing guarantee; other Editors retain synchronous hashing.");
            AssetDatabase.DisallowAutoRefresh();
            try
            {
                string path = LargeAsset();
                var commands = new JArray(Edit(), Move(path, folder + "/Moved.txt"));
                JToken guard = Guard(Preview(commands));
                using (var cancellation = new CancellationTokenSource())
                {
                    Task<object> pending = BatchExecute.HandleCommand(new JObject { ["commands"] = commands, ["preview"] = guard }, cancellation.Token);
                    Assert.IsFalse(pending.IsCompleted);
                    cancellation.Cancel();
                    try
                    {
                        await pending;
                        Assert.Fail("Canceled verification must not dispatch children.");
                    }
                    catch (OperationCanceledException) { }
                }
                Assert.AreEqual(Vector3.zero, root.transform.localPosition);
                using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                Assert.IsFalse(File.Exists(folder + "/Moved.txt"));
            }
            finally
            {
                AssetDatabase.AllowAutoRefresh();
            }
        }

        [Test]
        public async Task EarlierObjectChangeDuringLaterFilePreviewInvalidatesWholeGuard()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor)
                Assert.Ignore("Cooperative file hashing requires the Windows read-sharing guarantee; other Editors retain synchronous hashing.");
            AssetDatabase.DisallowAutoRefresh();
            try
            {
                string path = LargeAsset();
                var commands = new JArray(Edit(), Move(path, folder + "/Moved.txt"));
                Task<object> pending = CommandRegistry.InvokeCommandAsync(
                    "batch_validate",
                    new JObject { ["commands"] = commands, ["previewScope"] = "targets" }
                );
                root.name = "ChangedWhileHashing";
                JObject result = JObject.FromObject(await pending);
                Assert.IsFalse(result.Value<bool>("success"), result.ToString());
                Assert.AreEqual("target_changed_during_preparation", (string)result.SelectToken("data.validation.items[0].reason"));
                Assert.AreEqual(JTokenType.Null, result["data"]["preview"].Type);
                Assert.AreEqual(Vector3.zero, root.transform.localPosition);
            }
            finally
            {
                AssetDatabase.AllowAutoRefresh();
            }
        }

        [Test]
        public async Task EarlierObjectChangeDuringLaterFileVerificationRefusesAllMutations()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor)
                Assert.Ignore("Cooperative file hashing requires the Windows read-sharing guarantee; other Editors retain synchronous hashing.");
            AssetDatabase.DisallowAutoRefresh();
            try
            {
                string path = LargeAsset();
                var commands = new JArray(Edit(), Move(path, folder + "/Moved.txt"));
                JToken guard = Guard(Preview(commands));
                Task<JObject> pending = Apply(commands, guard);
                root.name = "ChangedWhileVerifying";
                JObject result = await pending;
                Assert.IsFalse(result.Value<bool>("success"), result.ToString());
                Assert.AreEqual(0, result["data"].Value<int>("attemptedCount"));
                Assert.AreEqual(Vector3.zero, root.transform.localPosition);
                Assert.IsTrue(File.Exists(path));
                Assert.IsFalse(File.Exists(folder + "/Moved.txt"));
            }
            finally
            {
                AssetDatabase.AllowAutoRefresh();
            }
        }

        [Test]
        public async Task EarlierFileCannotChangeUnnoticedWhileLaterFileIsVerified()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor)
                Assert.Ignore("Cooperative file hashing requires the Windows read-sharing guarantee; other Editors retain synchronous hashing.");
            AssetDatabase.DisallowAutoRefresh();
            EditorApplication.CallbackFunction callback = null;
            try
            {
                string earlier = Asset("Earlier"),
                    later = LargeAsset();
                var commands = new JArray(Edit(), Move(earlier, folder + "/EarlierMoved.txt"), Move(later, folder + "/LaterMoved.txt"));
                JToken guard = Guard(Preview(commands));
                bool attemptedWrite = false,
                    changed = false;
                callback = () =>
                {
                    if (attemptedWrite)
                        return;
                    // Wait for the actual later-file reader, without a scheduler-duration guess.
                    try
                    {
                        using (File.Open(later, FileMode.Open, FileAccess.Write, FileShare.None)) { }
                        return;
                    }
                    catch (IOException) { }
                    attemptedWrite = true;
                    try
                    {
                        File.AppendAllText(earlier, "changed during later hash");
                        changed = true;
                    }
                    catch (IOException) { /* A held read lease may prevent the write. */ }
                };
                EditorApplication.update += callback;
                var verify = typeof(BatchExecute)
                    .Assembly.GetType("MCPForUnity.Editor.Tools.BatchTargetPreview")
                    .GetMethod("VerifyAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                Task pending = (Task)verify.Invoke(null, new object[] { commands, guard, CancellationToken.None });
                await pending;
                object observation = pending.GetType().GetProperty("Result").GetValue(pending);
                bool current = observation != null;
                (observation as IDisposable)?.Dispose();
                Assert.IsTrue(attemptedWrite, "The fixture must exercise the actual later-file read interval.");
                Assert.AreEqual(!changed, current, "A byte change during another file read cannot retain a valid whole-batch observation.");
                using (File.Open(earlier, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                using (File.Open(later, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                Assert.AreEqual(Vector3.zero, root.transform.localPosition);
            }
            finally
            {
                if (callback != null)
                    EditorApplication.update -= callback;
                AssetDatabase.AllowAutoRefresh();
            }
        }

        [Test, Explicit("Controller-owned update/retention cohort using complete 128 MiB previews.")]
        public async Task LargePreviewCohortObservesUpdatesAndRetainedOwners()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor)
                Assert.Ignore("Cooperative file hashing currently has the Windows read-sharing guarantee.");
            AssetDatabase.DisallowAutoRefresh();
            try
            {
                string path = LargeAsset(128);
                var commands = new JArray(Move(path, folder + "/Moved.txt"));
                JToken expected = Guard(Preview(commands));
                int pending = 0;
                await WorkloadProbe.RunObservedAsync(
                    "batch_preview",
                    "strong_file",
                    128 * 1024 * 1024,
                    async () =>
                    {
                        pending++;
                        try
                        {
                            var result = JObject.FromObject(
                                await CommandRegistry.InvokeCommandAsync(
                                    "batch_validate",
                                    new JObject { ["commands"] = commands, ["previewScope"] = "targets" }
                                )
                            );
                            Assert.IsTrue(JToken.DeepEquals(expected, Guard(result)));
                            Assert.AreEqual(128L * 1024 * 1024, new FileInfo(path).Length);
                            using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                            Assert.IsFalse(File.Exists(folder + "/Moved.txt"));
                            // Include the strong source/meta descriptor; no output truncation.
                            return Guard(result).ToString(Newtonsoft.Json.Formatting.None);
                        }
                        finally
                        {
                            pending--;
                        }
                    },
                    () => new Dictionary<string, long> { ["pending_previews"] = pending, ["owned_files"] = Directory.GetFiles(folder).Length }
                );
            }
            finally
            {
                AssetDatabase.AllowAutoRefresh();
            }
        }

        [Test]
        public Task NativePreviewReportsEditorUpdateGapAtTheSynchronousHashBoundary() => MeasureNativePreview(8, 1);

        [Test, Explicit("Native Editor update-gap measurement for full-byte, bounded and registry previews.")]
        public Task LargeAssetPreviewMeasurementPreservesStrongRevision() => MeasureNativePreview(128, 3);

        private async Task MeasureNativePreview(int largeMebibytes, int rounds)
        {
            AssetDatabase.DisallowAutoRefresh();
            try
            {
                string path = Asset("Measured");
                var commands = new JArray(Move(path, folder + "/Moved.txt"));
                long metaBytes = new FileInfo(path + ".meta").Length;
                foreach (long bytes in new[] { 1024 * 1024 - metaBytes, (long)largeMebibytes * 1024 * 1024 })
                {
                    using (var stream = File.OpenWrite(path))
                        stream.SetLength(bytes);
                    Task<object> FullSync() => BatchTargetPreview.PrepareCore(commands, false, null, CancellationToken.None);
                    JToken expected = Guard(JObject.FromObject(await FullSync()));
                    // Rotate the three modes so each runs once at each position on the same warm files.
                    for (int round = 0; round < rounds; round++)
                    for (int position = 0; position < 3; position++)
                    {
                        string mode = new[] { "sync", "registry", "bounded" }[(round + position) % 3];
                        int updates = 0;
                        double maximumGap = 0,
                            previous = 0;
                        bool settled = false;
                        var timer = Stopwatch.StartNew();
                        var firstUpdate = new TaskCompletionSource<bool>();
                        var followingUpdate = new TaskCompletionSource<bool>();
                        void Observe()
                        {
                            double now = timer.Elapsed.TotalMilliseconds;
                            if (!firstUpdate.Task.IsCompleted)
                            {
                                previous = now;
                                firstUpdate.SetResult(true);
                                return;
                            }
                            maximumGap = Math.Max(maximumGap, now - previous);
                            previous = now;
                            if (settled)
                                followingUpdate.TrySetResult(true);
                            else
                                updates++;
                        }
                        EditorApplication.update += Observe;
                        try
                        {
                            await firstUpdate.Task;
                            double start = timer.Elapsed.TotalMilliseconds;
                            Task<object> pending = mode switch
                            {
                                "registry" => CommandRegistry.InvokeCommandAsync(
                                    "batch_validate",
                                    new JObject { ["commands"] = commands, ["previewScope"] = "targets" }
                                ),
                                "bounded" => BoundedPreview(commands),
                                _ => FullSync(),
                            };
                            double dispatchMs = timer.Elapsed.TotalMilliseconds - start;
                            object payload = await pending;
                            double totalMs = timer.Elapsed.TotalMilliseconds - start;
                            settled = true;
                            await followingUpdate.Task;
                            JObject response = JObject.FromObject(payload);
                            bool overBudget =
                                bytes + metaBytes > 1024 * 1024
                                && (mode == "bounded" || (mode == "registry" && Application.platform != RuntimePlatform.WindowsEditor));
                            if (overBudget)
                                AssertBudgetExceeded(response, 0);
                            else
                                Assert.IsTrue(JToken.DeepEquals(expected, Guard(response)), response.ToString());
                            TestContext.WriteLine(
                                $"BETA03 platform={Application.platform} unity={Application.unityVersion} batch_mode={Application.isBatchMode} mode={mode} round={round} bytes={bytes} meta_bytes={metaBytes} outcome={(overBudget ? "incomplete" : "valid")} dispatch_ms={dispatchMs:F3} total_ms={totalMs:F3} updates={updates} max_gap_ms={maximumGap:F3}"
                            );
                        }
                        finally
                        {
                            EditorApplication.update -= Observe;
                        }
                    }
                }
                Assert.IsTrue(File.Exists(path));
                Assert.IsFalse(File.Exists(folder + "/Moved.txt"));
            }
            finally
            {
                AssetDatabase.AllowAutoRefresh();
            }
        }

        [Test]
        public async Task PreviewDoesNotMutateAndCurrentObjectGuardApplies()
        {
            int dirty = EditorUtility.GetDirtyCount(root);
            var commands = new JArray(Edit());
            JToken guard = Guard(Preview(commands));
            Assert.AreEqual(Vector3.zero, root.transform.localPosition);
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(root));
            JObject result = await Apply(commands, guard);
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(new Vector3(1, 2, 3), root.transform.localPosition);
            Assert.IsFalse(result["data"].Value<bool>("rollbackPerformed"));
        }

        [Test]
        public async Task StaleLaterObjectRefusesBeforeEarlierMutation()
        {
            var other = new GameObject("Other");
            var commands = new JArray(Edit(), Edit(other));
            JToken guard = Guard(Preview(commands));
            other.name = "Changed";
            JObject result = await Apply(commands, guard);
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(0, result["data"].Value<int>("attemptedCount"));
            Assert.AreEqual(Vector3.zero, root.transform.localPosition);
        }

        [Test]
        public async Task TamperedGuardAndChangedCommandsRefuse()
        {
            var commands = new JArray(Edit());
            var guard = (JObject)Guard(Preview(commands)).DeepClone();
            guard["signature"] = "tampered";
            Assert.IsFalse((await Apply(commands, guard)).Value<bool>("success"));
            guard = (JObject)Guard(Preview(commands)).DeepClone();
            commands[0]["params"]["position"] = new JArray(8, 9, 10);
            Assert.IsFalse((await Apply(commands, guard)).Value<bool>("success"));
            Assert.AreEqual(Vector3.zero, root.transform.localPosition);
        }

        [Test]
        public async Task AssetMoveDetectsDestinationCollisionAndLateSourceBytes()
        {
            string source = Asset("Source"),
                destination = folder + "/Destination.txt";
            var commands = new JArray(Move(source, destination));
            JToken guard = Guard(Preview(commands));
            File.AppendAllText(source, "changed without import");
            Assert.IsFalse((await Apply(commands, guard)).Value<bool>("success"));
            using (File.Open(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            using (File.Open(source + ".meta", FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            Assert.IsTrue(File.Exists(source));
            Assert.IsFalse(File.Exists(destination));
            Asset("Destination");
            JObject collision = Preview(commands);
            Assert.IsFalse(collision.Value<bool>("success"));
            Assert.AreEqual("rejected", (string)collision.SelectToken("data.validation.items[0].status"));
        }

        [Test]
        public async Task CurrentAssetMoveGuardAppliesWithoutPreviewRefresh()
        {
            string source = Asset("Source"),
                destination = folder + "/Destination.txt";
            string guid = AssetDatabase.AssetPathToGUID(source);
            var commands = new JArray(Move(source, destination));
            JToken guard = Guard(Preview(commands));
            Assert.IsTrue(File.Exists(source));
            Assert.IsFalse(File.Exists(destination));
            JObject result = await Apply(commands, guard);
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(destination));
        }

        [Test]
        public void UnsupportedFutureAndRepeatedTargetsRemainIncomplete()
        {
            var future = Edit();
            future["params"]["target"] = "$future";
            JObject unresolved = Preview(new JArray(future));
            Assert.IsFalse(unresolved.Value<bool>("success"));
            Assert.IsFalse(unresolved.SelectToken("data.validation.complete").Value<bool>());
            Assert.AreEqual("incomplete", (string)unresolved.SelectToken("data.validation.items[0].status"));
            JObject repeated = Preview(new JArray(Edit(), Edit()));
            Assert.IsFalse(repeated.Value<bool>("success"));
            Assert.IsFalse(repeated.SelectToken("data.validation.complete").Value<bool>());
        }

        [Test]
        public async Task PreparedPrefabPlanIsObservedWithoutConsumptionAndRechecked()
        {
            string path = folder + "/Root.prefab";
            PrefabUtility.SaveAsPrefabAsset(root, path);
            JObject prepared = JObject.FromObject(
                ManagePrefabs.HandleCommand(
                    new JObject
                    {
                        ["action"] = "preview_modify_contents",
                        ["prefabPath"] = path,
                        ["position"] = new JArray(4, 5, 6),
                    }
                )
            );
            Assert.IsTrue(prepared.Value<bool>("success"), prepared.ToString());
            var commands = new JArray(
                new JObject
                {
                    ["tool"] = "prefab_contents",
                    ["params"] = new JObject { ["action"] = "apply_preview", ["preview_id"] = prepared["data"]["preview_id"] },
                }
            );
            byte[] before = File.ReadAllBytes(path);
            JToken guard = Guard(Preview(commands));
            CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
            JObject result = await Apply(commands, guard);
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(new Vector3(4, 5, 6), AssetDatabase.LoadAssetAtPath<GameObject>(path).transform.localPosition);
            Assert.IsFalse((await Apply(commands, guard)).Value<bool>("success"), "Consumed prefab plans cannot be replayed.");
        }

        [TestCase(true)]
        [TestCase(false)]
        public void KnownAncestorWriteDependenciesCannotProduceGuardInEitherOrder(bool parentFirst)
        {
            var middle = new GameObject("Middle");
            middle.transform.SetParent(root.transform);
            var child = new GameObject("Child");
            child.transform.SetParent(middle.transform);
            var commands = parentFirst ? new JArray(Edit(root), Edit(child)) : new JArray(Edit(child), Edit(root));
            JObject result = Preview(commands);
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            Assert.IsFalse(result.SelectToken("data.validation.complete").Value<bool>());
            Assert.AreEqual("dependent_target", (string)result.SelectToken("data.validation.items[1].reason"));
            Assert.AreEqual(JTokenType.Null, result["data"]["preview"].Type);
            Assert.AreEqual(0, result["data"].Value<int>("attemptedCount"));
            Assert.AreEqual(Vector3.zero, root.transform.localPosition);
            Assert.AreEqual(Vector3.zero, child.transform.localPosition);
        }

        [Test]
        public void AncestorActivationWriteIsDetectedBeforeMutation()
        {
            var child = new GameObject("Child");
            child.transform.SetParent(root.transform);
            var parent = Edit();
            ((JObject)parent["params"]).Remove("position");
            parent["params"]["set_active"] = false;
            JObject result = Preview(new JArray(parent, Edit(child)));
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual("dependent_target", (string)result.SelectToken("data.validation.items[1].reason"));
            Assert.IsTrue(root.activeSelf);
            Assert.IsTrue(child.activeInHierarchy);
        }

        [Test]
        public async Task SiblingsSharingReadOnlyAncestorsRemainIndependent()
        {
            var left = new GameObject("Left");
            var right = new GameObject("Right");
            left.transform.SetParent(root.transform);
            right.transform.SetParent(root.transform);
            var commands = new JArray(Edit(left), Edit(right));
            JObject result = await Apply(commands, Guard(Preview(commands)));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(2, result["data"].Value<int>("attemptedCount"));
            Assert.AreEqual(new Vector3(1, 2, 3), left.transform.localPosition);
            Assert.AreEqual(new Vector3(1, 2, 3), right.transform.localPosition);
        }

        [Test]
        public async Task AncestorNameOnlyEditDoesNotInventTransformDependency()
        {
            var child = new GameObject("Child");
            child.transform.SetParent(root.transform);
            var parent = Edit();
            ((JObject)parent["params"]).Remove("position");
            parent["params"]["name"] = "RenamedParent";
            var commands = new JArray(parent, Edit(child));
            JObject result = await Apply(commands, Guard(Preview(commands)));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual("RenamedParent", root.name);
            Assert.AreEqual(new Vector3(1, 2, 3), child.transform.localPosition);
        }

        [Test]
        public void SharedAssetDestinationCannotProduceGuard()
        {
            string first = Asset("First"),
                second = Asset("Second");
            string destination = folder + "/Shared.txt";
            JObject result = Preview(new JArray(Move(first, destination), Move(second, destination)));
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual("dependent_target", (string)result.SelectToken("data.validation.items[1].reason"));
            Assert.AreEqual(JTokenType.Null, result["data"]["preview"].Type);
            Assert.IsTrue(File.Exists(first));
            Assert.IsTrue(File.Exists(second));
            Assert.IsFalse(File.Exists(destination));
        }

        [Test]
        public async Task EarlierCallbackInvalidatesLaterTargetWithoutClaimingRollback()
        {
            var other = new GameObject("LaterTarget");
            root.AddComponent<BatchPreviewCallbackProbe>();
            var first = Edit();
            first["params"]["set_active"] = false;
            var commands = new JArray(first, Edit(other));
            JToken guard = Guard(Preview(commands));
            BatchPreviewCallbackProbe.OnDisabled = () => other.name = "ChangedByCallback";
            JObject result = JObject.FromObject(await BatchExecute.HandleCommand(new JObject { ["commands"] = commands, ["preview"] = guard.DeepClone() }));
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(1, result["data"].Value<int>("attemptedCount"));
            Assert.AreEqual("stale_preview", (string)result.SelectToken("data.outcomes[1].reason"));
            Assert.IsFalse(result["data"].Value<bool>("rollbackPerformed"));
            Assert.AreEqual(new Vector3(1, 2, 3), root.transform.localPosition);
            Assert.AreEqual(Vector3.zero, other.transform.localPosition);
        }

        [Test]
        public async Task ReplacedHandlerInvalidatesGuardWithoutDispatch()
        {
            var commands = new JArray(Edit());
            JToken guard = Guard(Preview(commands));
            var field = typeof(CommandRegistry).GetField("_handlers", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            var handlers = (System.Collections.IDictionary)field.GetValue(null);
            object previous = handlers["gameobject_edit"];
            try
            {
                Type handlerType = previous.GetType();
                var callback = new Func<JObject, object>(_ => throw new InvalidOperationException("Replacement must not execute"));
                handlers["gameobject_edit"] = Activator.CreateInstance(handlerType, new object[] { "gameobject_edit", callback, null });
                Assert.IsFalse((await Apply(commands, guard)).Value<bool>("success"));
                Assert.AreEqual(Vector3.zero, root.transform.localPosition);
            }
            finally
            {
                handlers["gameobject_edit"] = previous;
            }
        }

        [Test]
        public void DedicatedApplyRequiresGuardAndRejectsNestedAlias()
        {
            var commands = new JArray(Edit());
            JObject result = JObject.FromObject(
                CommandRegistry.InvokeCommandAsync("batch_apply_preview", new JObject { ["commands"] = commands }).GetAwaiter().GetResult()
            );
            Assert.IsFalse(result.Value<bool>("success"));
            result = Preview(
                new JArray(
                    new JObject
                    {
                        ["tool"] = "batch_apply_preview",
                        ["params"] = new JObject { ["commands"] = commands },
                    }
                )
            );
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.AreEqual(Vector3.zero, root.transform.localPosition);
        }

        [Test]
        public void InvalidVectorRejectsWithoutChangingTarget()
        {
            var edit = Edit();
            edit["params"]["position"] = new JArray(1, 2);
            JObject result = Preview(new JArray(edit));
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.AreEqual("rejected", (string)result.SelectToken("data.validation.items[0].status"));
            Assert.AreEqual(Vector3.zero, root.transform.localPosition);
        }

        [Test]
        public void UnsupportedNullFieldsCannotProduceGuard()
        {
            var parent = new GameObject("Parent");
            root.transform.SetParent(parent.transform);
            root.tag = "Player";
            foreach (string field in new[] { "parent", "tag" })
            {
                var edit = Edit();
                edit["params"][field] = JValue.CreateNull();
                JObject result = Preview(new JArray(edit));
                Assert.IsFalse(result.Value<bool>("success"), field + result);
                Assert.AreEqual("incomplete", (string)result.SelectToken("data.validation.items[0].status"));
                Assert.AreEqual(JTokenType.Null, result["data"]["preview"].Type);
                Assert.AreEqual(parent.transform, root.transform.parent);
                Assert.AreEqual("Player", root.tag);
            }
        }

        [Test]
        public void InactiveTargetRequiresExplicitActivation()
        {
            root.SetActive(false);
            JObject result = Preview(new JArray(Edit()));
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual("rejected", (string)result.SelectToken("data.validation.items[0].status"));
            Assert.AreEqual(Vector3.zero, root.transform.localPosition);
        }

        [Test]
        public async Task ExplicitActivationOfInactiveTargetRemainsSupported()
        {
            root.SetActive(false);
            var edit = Edit();
            edit["params"]["set_active"] = true;
            var commands = new JArray(edit);
            JObject result = await Apply(commands, Guard(Preview(commands)));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.IsTrue(root.activeSelf);
            Assert.AreEqual(new Vector3(1, 2, 3), root.transform.localPosition);
        }

        [Test]
        public void NonActiveAdditiveSceneTargetCannotProduceGuard()
        {
            Scene active = SceneManager.GetActiveScene();
            Assert.IsTrue(EditorSceneManager.SaveScene(active, folder + "/" + active.name + ".unity"));
            Scene additive = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            try
            {
                var other = new GameObject("OtherScene");
                SceneManager.MoveGameObjectToScene(other, additive);
                SceneManager.SetActiveScene(active);
                JObject result = Preview(new JArray(Edit(), Edit(other)));
                Assert.IsFalse(result.Value<bool>("success"), result.ToString());
                Assert.AreEqual("rejected", (string)result.SelectToken("data.validation.items[1].status"));
                Assert.AreEqual(Vector3.zero, root.transform.localPosition);
                Assert.AreEqual(Vector3.zero, other.transform.localPosition);
            }
            finally
            {
                SceneManager.SetActiveScene(active);
                EditorSceneManager.CloseScene(additive, true);
            }
        }

        [Test]
        public async Task ActiveSceneChangeRefusesBeforeFirstMutation()
        {
            var other = new GameObject("LaterTarget");
            var commands = new JArray(Edit(), Edit(other));
            Scene active = SceneManager.GetActiveScene();
            Assert.IsTrue(EditorSceneManager.SaveScene(active, folder + "/" + active.name + ".unity"));
            JToken guard = Guard(Preview(commands));
            Scene additive = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            try
            {
                SceneManager.SetActiveScene(additive);
                JObject result = JObject.FromObject(await BatchExecute.HandleCommand(new JObject { ["commands"] = commands, ["preview"] = guard }));
                Assert.IsFalse(result.Value<bool>("success"), result.ToString());
                Assert.AreEqual(0, result["data"].Value<int>("attemptedCount"));
                Assert.AreEqual(Vector3.zero, root.transform.localPosition);
                Assert.AreEqual(Vector3.zero, other.transform.localPosition);
            }
            finally
            {
                SceneManager.SetActiveScene(active);
                EditorSceneManager.CloseScene(additive, true);
            }
        }

        [Test]
        public async Task AncestorDeactivationRefusesBeforeFirstMutation()
        {
            var parent = new GameObject("Parent");
            var other = new GameObject("LaterTarget");
            other.transform.SetParent(parent.transform);
            var commands = new JArray(Edit(), Edit(other));
            JToken guard = Guard(Preview(commands));
            parent.SetActive(false);
            JObject result = JObject.FromObject(await BatchExecute.HandleCommand(new JObject { ["commands"] = commands, ["preview"] = guard }));
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(0, result["data"].Value<int>("attemptedCount"));
            Assert.AreEqual(Vector3.zero, root.transform.localPosition);
            Assert.AreEqual(Vector3.zero, other.transform.localPosition);
        }

        [Test]
        public async Task DisabledChildAfterPreviewRefusesWholeGuardedBatch()
        {
            var commands = new JArray(Edit());
            JToken guard = Guard(Preview(commands));
            MCPServiceLocator.ToolDiscovery.SetToolEnabled("gameobject_edit", false);
            Assert.IsFalse((await Apply(commands, guard)).Value<bool>("success"));
            Assert.AreEqual(Vector3.zero, root.transform.localPosition);
        }
    }

#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    [ExecuteAlways]
    public sealed class BatchPreviewCallbackProbe : MonoBehaviour
    {
        internal static Action OnDisabled;

        private void OnDisable() => OnDisabled?.Invoke();
    }
}

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Tools;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;

namespace MCPForUnityTests.Editor.Tools
{
    [Parallelizable(ParallelScope.None)]
    public class PackageResolveObservationTests
    {
        private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private readonly Dictionary<FieldInfo, object> originals = new Dictionary<FieldInfo, object>();
        private Dictionary<string, PackageJob> jobs;
        private Dictionary<string, PackageJob> priorJobs;
        private string session;
        private int invocations;
        private bool captured;
        private long clock;

        [Test]
        public void RegistryRewritesKeepTheManifestByteOrderMark([Values] bool bom, [Values("\n", "\r\n")] string newline, [Values] bool trailing)
        {
            string root = Path.Combine(Path.GetTempPath(), "McpRegistryBom_" + Guid.NewGuid().ToString("N"));
            string packages = Path.Combine(root, "Packages");
            Directory.CreateDirectory(packages);
            string path = Path.Combine(packages, "manifest.json");
            try
            {
                string original = "{" + newline + "  \"dependencies\": {}" + newline + "}" + (trailing ? newline : "");
                File.WriteAllText(path, original, new System.Text.UTF8Encoding(bom));
                byte[] expected = File.ReadAllBytes(path);
                Set(typeof(ManagePackages), "_registryDataPathForTests", (Func<string>)(() => Path.Combine(root, "Assets")));
                Set(typeof(ManagePackages), "ResolveInvoker", (Action)(() => invocations++));
                var added = JObject.FromObject(
                    ManagePackages.HandleCommand(
                        new JObject
                        {
                            ["action"] = "add_registry",
                            ["name"] = "Bom",
                            ["url"] = "https://example.test/bom",
                            ["scopes"] = new JArray("com.bom"),
                        }
                    )
                );
                Assert.IsTrue(added.Value<bool>("success"), added.ToString());
                byte[] bytes = File.ReadAllBytes(path);
                Assert.AreEqual(bom, bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
                string text = File.ReadAllText(path);
                Assert.AreEqual(trailing, text.EndsWith(newline, StringComparison.Ordinal));
                Assert.That(text.Replace(newline, ""), Does.Not.Contain("\n").And.Not.Contain("\r"));
                var removed = JObject.FromObject(ManagePackages.HandleCommand(new JObject { ["action"] = "remove_registry", ["name"] = "Bom" }));
                Assert.IsTrue(removed.Value<bool>("success"), removed.ToString());
                CollectionAssert.AreEqual(expected, File.ReadAllBytes(path));
            }
            finally
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, true);
            }
        }

        [Test]
        public void RegistryPathsRetainCaseAndRequireOnlyTheirOwnRemoval()
        {
            string root = Path.Combine(Path.GetTempPath(), "McpRegistryCase_" + Guid.NewGuid().ToString("N"));
            string packages = Path.Combine(root, "Packages");
            Directory.CreateDirectory(packages);
            string path = Path.Combine(packages, "manifest.json");
            try
            {
                File.WriteAllText(path, "{\"dependencies\":{}}");
                Set(typeof(ManagePackages), "_registryDataPathForTests", (Func<string>)(() => Path.Combine(root, "Assets")));
                Set(typeof(ManagePackages), "ResolveInvoker", (Action)(() => invocations++));
                foreach (string name in new[] { "Team", "team" })
                {
                    var added = JObject.FromObject(
                        ManagePackages.HandleCommand(
                            new JObject
                            {
                                ["action"] = "add_registry",
                                ["name"] = name == "Team" ? "First" : "Second",
                                ["url"] = "https://example.test/" + name,
                                ["scopes"] = new JArray("com." + name.ToLowerInvariant()),
                            }
                        )
                    );
                    Assert.IsTrue(added.Value<bool>("success"), added.ToString());
                }
                var bytes = File.ReadAllBytes(path);
                var mismatch = JObject.FromObject(
                    ManagePackages.HandleCommand(new JObject { ["action"] = "remove_registry", ["url"] = "https://example.test/Team/" })
                );
                Assert.IsFalse(mismatch.Value<bool>("success"));
                CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
                var removed = JObject.FromObject(
                    ManagePackages.HandleCommand(new JObject { ["action"] = "remove_registry", ["url"] = "https://EXAMPLE.test/Team" })
                );
                Assert.IsTrue(removed.Value<bool>("success"), removed.ToString());
                var remaining = (JArray)JObject.Parse(File.ReadAllText(path))["scopedRegistries"];
                Assert.AreEqual(1, remaining.Count);
                Assert.AreEqual("https://example.test/team", (string)remaining[0]["url"]);
            }
            finally
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, true);
            }
        }

        [SetUp]
        public void SetUp()
        {
            captured = false;
            originals.Clear();
            // Validate every seam before changing anything; the old product fails here safely.
            foreach (
                string name in new[]
                {
                    "ResolveInvoker",
                    "ResolveSnapshotReader",
                    "ResolveReadinessReader",
                    "ResolveClock",
                    "ResolveHasPendingRequests",
                    "_registryDataPathForTests",
                    "_beforeRegistryPublicationForTests",
                }
            )
                Capture(typeof(ManagePackages), name);
            Capture(typeof(PackageJobManager), "SessionReader");
            Capture(typeof(PackageJobManager), "SessionWriter");
            Capture(typeof(PackageJobManager), "ResolveRegistration");
            Capture(typeof(PackageJobManager), "MutationClock");
            Capture(typeof(PackageJobManager), "MutationReceipts");
            AssertReadPathHasNoDirectClientCalls();
            jobs = (Dictionary<string, PackageJob>)typeof(PackageJobManager).GetField("Jobs", Hidden).GetValue(null);
            priorJobs = new Dictionary<string, PackageJob>(jobs);
            jobs.Clear();
            captured = true;
            session = "";
            invocations = 0;
            clock = 1000;
            Set(typeof(ManagePackages), "ResolveInvoker", (Action)(() => invocations++));
            Set(typeof(ManagePackages), "ResolveSnapshotReader", (Func<JArray>)(() => Snapshot()));
            Set(typeof(ManagePackages), "ResolveReadinessReader", (Func<JObject>)(() => new JObject { ["is_compiling"] = false, ["is_updating"] = false }));
            Set(typeof(ManagePackages), "ResolveClock", (Func<long>)(() => clock));
            Set(typeof(ManagePackages), "ResolveHasPendingRequests", (Func<bool>)(() => false));
            Set(typeof(PackageJobManager), "SessionReader", (Func<string>)(() => session));
            Set(typeof(PackageJobManager), "SessionWriter", (Action<string>)(value => session = value));
            Set(typeof(PackageJobManager), "MutationClock", (Func<long>)(() => clock));
            var receipts = typeof(PackageJobManager).GetField("MutationReceipts", Hidden);
            receipts.SetValue(null, Activator.CreateInstance(receipts.FieldType));
        }

        [TearDown]
        public void TearDown()
        {
            if (!captured)
                return;
            foreach (var item in originals)
                item.Key.SetValue(null, item.Value);
            jobs.Clear();
            foreach (var item in priorJobs)
                jobs.Add(item.Key, item.Value);
        }

        private void Capture(Type type, string name)
        {
            var field = type.GetField(name, Hidden);
            Assert.IsNotNull(field, "Required explicit fake boundary: " + name);
            originals.Add(field, field.GetValue(null));
        }

        private static void Set(Type type, string name, object value) => type.GetField(name, Hidden).SetValue(null, value);

        private static JArray Snapshot() =>
            new JArray(
                new JObject
                {
                    ["name"] = "com.fixture.one",
                    ["version"] = "1.2.3",
                    ["source"] = "Registry",
                }
            );

        private static JObject Call(string action, string id = null) =>
            JObject.FromObject(ManagePackages.HandleCommand(new JObject { ["action"] = action, ["job_id"] = id }));

        private static JObject Evidence(JObject response) => (JObject)response["data"]["resolve"];

        [Test]
        public void ReplayedResolveIdentityObservesItsOwnReceiptAfterAnotherCallerAndReload()
        {
            const string firstId = "package-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            const string secondId = "package-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
            JObject Start(string id) => JObject.FromObject(ManagePackages.HandleCommand(new JObject { ["action"] = "resolve_packages", ["mutation_id"] = id }));
            Assert.AreEqual(firstId, (string)Start(firstId)["data"]["job_id"]);
            clock++;
            Assert.AreEqual(secondId, (string)Start(secondId)["data"]["job_id"]);
            jobs.Clear();
            typeof(PackageJobManager).GetMethod("TryRestoreFromSessionState", Hidden).Invoke(null, null);
            Assert.AreEqual(firstId, (string)Start(firstId)["data"]["job_id"]);
            Assert.AreEqual(firstId, (string)Call("status", firstId)["data"]["job_id"]);
            Assert.AreEqual(2, invocations);
            var conflict = JObject.FromObject(
                ManagePackages.HandleCommand(
                    new JObject
                    {
                        ["action"] = "add_package",
                        ["package"] = "com.fixture.tool",
                        ["mutation_id"] = firstId,
                    }
                )
            );
            Assert.AreEqual("job_id_conflict", (string)conflict["data"]["reason"]);
            Assert.AreEqual(2, jobs.Count);
        }

        private static string TimedId(long issued, int sequence) => $"package-{issued:x12}70008000{sequence:x12}";

        [TestCase(false)]
        [TestCase(true)]
        public void EvictedMutationRetainsBindingAcrossReloadAndTimedIdsExpire(bool legacy)
        {
            JObject Start(string id) => JObject.FromObject(ManagePackages.HandleCommand(new JObject { ["action"] = "resolve_packages", ["mutation_id"] = id }));
            string first = legacy ? "package-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" : TimedId(clock, 0);
            Assert.AreEqual(first, (string)Start(first)["data"]["job_id"]);
            if (legacy)
            {
                var oldSession = JObject.Parse(session);
                oldSession.Remove("mutation_receipts");
                session = oldSession.ToString();
                typeof(PackageJobManager).GetMethod("TryRestoreFromSessionState", Hidden).Invoke(null, null);
            }
            for (int i = 1; i <= 10; i++)
                Assert.IsTrue((bool)Start(TimedId(++clock, i))["success"]);
            Assert.IsNull(PackageJobManager.GetJob(first));
            jobs.Clear();
            typeof(PackageJobManager).GetMethod("TryRestoreFromSessionState", Hidden).Invoke(null, null);
            Assert.AreEqual("job_result_evicted", (string)Start(first)["data"]["reason"]);
            Assert.AreEqual("job_result_evicted", (string)Call("status", first)["data"]["reason"]);
            var conflict = JObject.FromObject(
                ManagePackages.HandleCommand(
                    new JObject
                    {
                        ["action"] = "add_package",
                        ["package"] = "com.fixture.tool",
                        ["mutation_id"] = first,
                    }
                )
            );
            Assert.AreEqual("job_id_conflict", (string)conflict["data"]["reason"]);
            if (!legacy)
            {
                clock += PackageJobManager.MutationHorizonSeconds * 1000L;
                Assert.AreEqual("mutation_id_expired", (string)Start(first)["data"]["reason"]);
                Assert.AreEqual("mutation_id_future", (string)Start(TimedId(clock + 300_001, 19))["data"]["reason"]);
            }
            Assert.AreEqual(11, invocations);
        }

        [Test]
        public void FullMutationReceiptWindowProtectsExistingBindingsWithoutStartingNewRequests()
        {
            var receipts = new JObject();
            for (int i = 0; i < PackageJobManager.MaxMutationReceipts; i++)
                receipts[TimedId(clock, i)] = new JObject { ["command_hash"] = "fixture", ["expires_unix_ms"] = clock + 1 };
            session = new JObject { ["jobs"] = new JArray(), ["mutation_receipts"] = receipts }.ToString();
            typeof(PackageJobManager).GetMethod("TryRestoreFromSessionState", Hidden).Invoke(null, null);
            var request = new JObject { ["action"] = "resolve_packages", ["mutation_id"] = TimedId(clock, PackageJobManager.MaxMutationReceipts) };
            Assert.AreEqual("mutation_receipt_capacity", (string)JObject.FromObject(ManagePackages.HandleCommand(request))["data"]["reason"]);
            Assert.AreEqual(0, invocations);
            clock++;
            Assert.IsTrue((bool)JObject.FromObject(ManagePackages.HandleCommand(request))["success"]);
            Assert.AreEqual(1, ((JObject)JObject.Parse(session)["mutation_receipts"]).Count);
            Assert.AreEqual(1, invocations);
        }

        [Test]
        public void StatusObservedInsideResolvePreservesItsLiveIntentAndRejectsAnotherTrigger()
        {
            JObject live = null;
            JObject blocked = null;
            bool owned = false;
            ManagePackages.ResolveInvoker = () =>
            {
                invocations++;
                owned = ManagePackages.HasNativeMutation;
                live = Call("status", jobs.Keys.Single());
                if (invocations == 1)
                    blocked = Call("resolve_packages");
            };
            JObject response = Call("resolve_packages");
            Assert.IsTrue(owned);
            Assert.AreEqual("running", (string)live["data"]["status"]);
            Assert.AreEqual("known_client_operation_pending", (string)blocked["data"]["reason"]);
            Assert.AreEqual(1, invocations);
            Assert.AreEqual("unknown", (string)response["data"]["status"]);
            Assert.IsFalse(ManagePackages.HasNativeMutation);
        }

        [Test]
        public void TriggerAcknowledgesOnce_StatusNeverRepeatsOrClaimsCompletion()
        {
            var initial = Call("resolve_packages");
            Assert.IsTrue((bool)initial["success"]);
            Assert.AreEqual("unknown", (string)initial["data"]["status"]);
            Assert.AreEqual("triggered", (string)Evidence(initial)["trigger_state"]);
            Assert.AreEqual("unknown", (string)Evidence(initial)["completion"]);
            Assert.AreEqual("editor_session", (string)Evidence(initial)["persistence_scope"]);
            Assert.AreEqual(1, invocations);
            string id = (string)initial["data"]["job_id"];
            clock += 900000;
            var status = Call("status", id);
            Assert.AreEqual("unknown", (string)Evidence(status)["completion"]);
            Assert.AreEqual(1, invocations);
            Assert.AreEqual("observed", (string)status["data"]["observations"]["installed_snapshot"]["status"]);
            Assert.AreEqual("idle", (string)status["data"]["observations"]["readiness"]["status"]);
        }

        [Test]
        public void PendingOwnedRequestRefusesBeforeMutation()
        {
            Set(typeof(ManagePackages), "ResolveHasPendingRequests", (Func<bool>)(() => true));
            var result = Call("resolve_packages");
            Assert.IsFalse((bool)result["success"]);
            Assert.AreEqual("known_client_operation_pending", (string)result["data"]["reason"]);
            Assert.AreEqual(0, invocations);
            Assert.AreEqual(0, jobs.Count);
        }

        [Test]
        public void IntentWriteFailureInvokesNothing()
        {
            Set(typeof(PackageJobManager), "SessionWriter", (Action<string>)(_ => throw new InvalidOperationException("owned-store-failure")));
            var result = Call("resolve_packages");
            Assert.IsFalse((bool)result["success"]);
            Assert.AreEqual("persistence_failed", (string)result["data"]["reason"]);
            Assert.AreEqual(0, invocations);
            Assert.AreEqual(0, jobs.Count);
        }

        [Test]
        public void ThrowingInvocationDoesNotProveNativeWorkNeverStarted()
        {
            Set(
                typeof(ManagePackages),
                "ResolveInvoker",
                (Action)(
                    () =>
                    {
                        invocations++;
                        throw new Exception("private-url-token-canary");
                    }
                )
            );
            var result = Call("resolve_packages");
            Assert.IsFalse((bool)result["success"]);
            Assert.AreEqual("failed", (string)result["data"]["status"]);
            Assert.AreEqual("unknown", (string)Evidence(result)["completion"]);
            Assert.AreEqual(JTokenType.Null, Evidence(result)["triggered"].Type);
            Assert.IsFalse(result.ToString().Contains("private-url-token-canary"));
            Assert.AreEqual(1, invocations);
        }

        [TestCase("add_registry", "throw")]
        [TestCase("remove_registry", "throw")]
        [TestCase("add_registry", "pending")]
        [TestCase("remove_registry", "pending")]
        [TestCase("add_registry", "persistence")]
        [TestCase("remove_registry", "persistence")]
        [TestCase("add_registry", "triggered")]
        [TestCase("remove_registry", "triggered")]
        public void RegistryPublication_RetainsManifestAndIndependentResolutionReceipt(string action, string resolution)
        {
            string root = Path.Combine(Path.GetTempPath(), "McpRegistryPublication_" + Guid.NewGuid().ToString("N"));
            string assets = Path.Combine(root, "Assets"),
                packages = Path.Combine(root, "Packages");
            string path = Path.Combine(packages, "manifest.json");
            Assert.IsFalse(Directory.Exists(root));
            Directory.CreateDirectory(assets);
            Directory.CreateDirectory(packages);
            var keep = new JObject
            {
                ["name"] = "Keep",
                ["url"] = "https://keep.example.test",
                ["scopes"] = new JArray("com.keep"),
                ["custom"] = false,
            };
            var target = new JObject
            {
                ["name"] = "Fixture",
                ["url"] = "https://fixture.example.test",
                ["scopes"] = new JArray("com.fixture"),
            };
            var manifest = new JObject
            {
                ["dependencies"] = new JObject { ["com.keep"] = "1.2.3" },
                ["zero"] = 0,
                ["enabled"] = false,
                ["scopedRegistries"] = new JArray(keep),
            };
            if (action == "remove_registry")
                ((JArray)manifest["scopedRegistries"]).Add(target);
            try
            {
                File.WriteAllText(path, manifest.ToString());
                Set(typeof(ManagePackages), "_registryDataPathForTests", (Func<string>)(() => assets));
                Set(
                    typeof(ManagePackages),
                    "ResolveInvoker",
                    (Action)(
                        () =>
                        {
                            invocations++;
                            var saved = JObject.Parse(File.ReadAllText(path));
                            Assert.AreEqual(
                                action == "add_registry" ? 2 : 1,
                                ((JArray)saved["scopedRegistries"]).Count,
                                "Publication must precede resolve invocation."
                            );
                            if (resolution == "throw")
                                throw new IOException("private-url-token-canary");
                        }
                    )
                );
                if (resolution == "pending")
                    Set(typeof(ManagePackages), "ResolveHasPendingRequests", (Func<bool>)(() => true));
                if (resolution == "persistence")
                    Set(typeof(PackageJobManager), "SessionWriter", (Action<string>)(_ => throw new IOException("private-store-canary")));
                var request = (JObject)target.DeepClone();
                request["action"] = action;
                var result = JObject.FromObject(ManagePackages.HandleCommand(request));
                Assert.IsTrue(result.Value<bool>("success"), result.ToString());
                var data = result["data"];
                Assert.IsTrue(data.Value<bool>("manifest_saved"), result.ToString());
                var savedManifest = JObject.Parse(File.ReadAllText(path));
                var expected = (JObject)manifest.DeepClone();
                if (action == "add_registry")
                    ((JArray)expected["scopedRegistries"]).Add(target);
                else
                    ((JArray)expected["scopedRegistries"])[1].Remove();
                Assert.IsTrue(JToken.DeepEquals(expected, savedManifest), "Unrelated manifest fields and registries must survive publication.");
                var resolve = (JObject)data["resolution"];
                Assert.AreEqual(resolution == "triggered", resolve.Value<bool>("success"), result.ToString());
                Assert.IsFalse(result.ToString().Contains("canary"));
                byte[] savedBytes = File.ReadAllBytes(path);
                DateTime savedTime = File.GetLastWriteTimeUtc(path);
                string jobId = resolve["data"]?.Value<string>("job_id");
                using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var repeated = JObject.FromObject(ManagePackages.HandleCommand(request));
                    Assert.IsFalse(repeated.Value<bool>("success"), "A repeated mutation must not be presented as recovery.");
                    if (jobId != null)
                    {
                        Assert.AreEqual("status", data["recovery"].Value<string>("action"));
                        Assert.AreEqual(jobId, data["recovery"].Value<string>("job_id"));
                        Assert.IsTrue(session.Contains(jobId), "Resolve intent must remain persisted after invocation failure.");
                        var status = Call("status", jobId);
                        Assert.AreEqual("unknown", Evidence(status).Value<string>("completion"));
                        Assert.AreEqual(resolution == "throw" ? "failed" : "unknown", status["data"].Value<string>("status"));
                        Assert.AreEqual(1, invocations, "Receipt queries must not invoke Resolve again.");
                    }
                    else
                    {
                        Assert.AreEqual(0, invocations);
                        Assert.AreEqual("resolve_packages", data["recovery"].Value<string>("action"));
                        Assert.AreEqual(
                            resolution == "pending" ? "known_client_operation_pending" : "persistence_failed",
                            resolve["data"].Value<string>("reason")
                        );
                        Set(typeof(ManagePackages), "ResolveHasPendingRequests", (Func<bool>)(() => false));
                        Set(typeof(PackageJobManager), "SessionWriter", (Action<string>)(value => session = value));
                        Assert.IsTrue(Call("resolve_packages").Value<bool>("success"));
                        Assert.AreEqual(1, invocations, "Recovery invokes only resolution, without republishing the manifest.");
                    }
                }
                CollectionAssert.AreEqual(savedBytes, File.ReadAllBytes(path));
                Assert.AreEqual(savedTime, File.GetLastWriteTimeUtc(path));
            }
            finally
            {
                if (File.Exists(path))
                    File.Delete(path);
                Directory.Delete(packages);
                Directory.Delete(assets);
                Directory.Delete(root);
            }
        }

        [TestCase("Alpha", "https://beta.test", false, false)]
        [TestCase("Alpha", "https://beta.test", true, false)]
        [TestCase("Alpha", null, false, true)]
        [TestCase(null, "https://alpha.test", true, true)]
        [TestCase("Alpha", null, false, true, "Beta", "https://beta.test", "json-null")]
        [TestCase(null, "https://alpha.test", true, true, "Beta", "https://beta.test", "omitted")]
        [TestCase("Alpha", "", false, false)]
        [TestCase("Alpha", "https://alpha.test", false, true)]
        [TestCase("Alpha", null, false, false, "Alpha")]
        [TestCase(null, "https://alpha.test", true, false, "Beta", "https://alpha.test")]
        public void RegistryRemovalRequiresOneConsistentRow(
            string name,
            string url,
            bool reverse,
            bool succeeds,
            string secondName = "Beta",
            string secondUrl = "https://beta.test",
            string missingEncoding = "typed-null"
        )
        {
            string root = Path.Combine(Path.GetTempPath(), "McpRegistrySelectors_" + Guid.NewGuid().ToString("N"));
            string packages = Path.Combine(root, "Packages");
            string path = Path.Combine(packages, "manifest.json");
            Directory.CreateDirectory(packages);
            try
            {
                var alpha = new JObject { ["name"] = "Alpha", ["url"] = "https://alpha.test" };
                var beta = new JObject { ["name"] = secondName, ["url"] = secondUrl };
                string original = new JObject { ["scopedRegistries"] = reverse ? new JArray(beta, alpha) : new JArray(alpha, beta) }.ToString();
                File.WriteAllText(path, original);
                Set(typeof(ManagePackages), "_registryDataPathForTests", (Func<string>)(() => Path.Combine(root, "Assets")));
                var request = new JObject
                {
                    ["action"] = "remove_registry",
                    ["name"] = name,
                    ["url"] = url,
                };
                string missingKey = name == null ? "name" : "url";
                if (missingEncoding == "omitted")
                    request.Remove(missingKey);
                else if (missingEncoding == "json-null")
                    request[missingKey] = JValue.CreateNull();
                var result = JObject.FromObject(ManagePackages.HandleCommand(request));
                Assert.AreEqual(succeeds, result.Value<bool>("success"), result.ToString());
                Assert.AreEqual(succeeds ? 1 : 0, invocations);
                if (succeeds)
                    Assert.IsTrue(JToken.DeepEquals(new JArray(beta), JObject.Parse(File.ReadAllText(path))["scopedRegistries"]));
                else
                    Assert.AreEqual(original, File.ReadAllText(path));
            }
            finally
            {
                File.Delete(path);
                Directory.Delete(packages);
                Directory.Delete(root);
            }
        }

        [TestCase("registering")]
        [TestCase("registered")]
        public void GlobalEventNeverCompletesResolve(string phase)
        {
            var initial = Call("resolve_packages");
            typeof(ManagePackages).GetMethod("RecordPackageRegistration", Hidden).Invoke(null, new object[] { phase });
            var status = Call("status", (string)initial["data"]["job_id"]);
            Assert.AreEqual("unknown", (string)Evidence(status)["completion"]);
            Assert.AreEqual("editor_global", (string)status["data"]["observations"]["scope"]);
            Assert.AreEqual(1, invocations);
        }

        [Test]
        public void SnapshotFailureLeavesAcknowledgmentUnknownAndRedacted()
        {
            Set(typeof(ManagePackages), "ResolveSnapshotReader", (Func<JArray>)(() => throw new Exception("private-path-canary")));
            var result = Call("resolve_packages");
            Assert.IsTrue((bool)result["success"]);
            Assert.AreEqual("unknown", (string)Evidence(result)["completion"]);
            Assert.AreEqual("unavailable", (string)result["data"]["observations"]["installed_snapshot"]["status"]);
            Assert.IsFalse(result.ToString().Contains("private-path-canary"));
        }

        [Test]
        public void SnapshotIsDeterministicAndDoesNotExposeExtraMetadata()
        {
            var one = Snapshot();
            one.Add(
                new JObject
                {
                    ["name"] = "com.fixture.two",
                    ["version"] = "2.0.0",
                    ["source"] = "Git",
                    ["packageId"] = "https://secret-canary",
                }
            );
            Set(typeof(ManagePackages), "ResolveSnapshotReader", (Func<JArray>)(() => one));
            var first = Call("resolve_packages");
            Set(typeof(ManagePackages), "ResolveSnapshotReader", (Func<JArray>)(() => new JArray(one[1].DeepClone(), one[0].DeepClone())));
            var second = Call("status", (string)first["data"]["job_id"]);
            Assert.AreEqual(
                (string)first["data"]["observations"]["installed_snapshot"]["digest"],
                (string)second["data"]["observations"]["installed_snapshot"]["digest"]
            );
            Assert.IsFalse(first.ToString().Contains("secret-canary"));
        }

        [TestCase("duplicate")]
        [TestCase("count")]
        [TestCase("bytes")]
        [TestCase("invalid")]
        public void InvalidOrOversizedSnapshotCannotProduceValidDigest(string kind)
        {
            var raw = Snapshot();
            if (kind == "duplicate")
                raw.Add(raw[0].DeepClone());
            if (kind == "count")
                for (int i = 1; i < 4097; i++)
                    raw.Add(
                        new JObject
                        {
                            ["name"] = "com.fixture.p" + i,
                            ["version"] = "1.0.0",
                            ["source"] = "Registry",
                        }
                    );
            if (kind == "bytes")
                for (int i = 1; i < 1500; i++)
                    raw.Add(
                        new JObject
                        {
                            ["name"] = "com.fixture." + new string('a', 190) + i,
                            ["version"] = "1." + new string('0', 77),
                            ["source"] = "Registry",
                        }
                    );
            if (kind == "invalid")
                raw[0]["name"] = "https://private-canary";
            Set(typeof(ManagePackages), "ResolveSnapshotReader", (Func<JArray>)(() => raw));
            var result = Call("resolve_packages");
            Assert.AreEqual("unavailable", (string)result["data"]["observations"]["installed_snapshot"]["status"]);
            Assert.IsNull(result["data"]["observations"]["installed_snapshot"]["digest"]);
            Assert.IsFalse(result.ToString().Contains("private-canary"));
        }

        [Test]
        public void SameSessionIntentRestoreIsUnknownAndMissingSessionNeverRepeats()
        {
            session = new JObject
            {
                ["jobs"] = new JArray(
                    new JObject
                    {
                        ["job_id"] = "interrupted",
                        ["status"] = "running",
                        ["operation"] = "resolve",
                        ["resolve"] = new JObject
                        {
                            ["trigger_state"] = "requested",
                            ["triggered"] = JValue.CreateNull(),
                            ["completion"] = "unknown",
                        },
                    }
                ),
            }.ToString();
            typeof(PackageJobManager).GetMethod("TryRestoreFromSessionState", Hidden).Invoke(null, null);
            var result = Call("status", "interrupted");
            Assert.AreEqual("unknown", (string)result["data"]["status"]);
            Assert.AreEqual("unknown", (string)Evidence(result)["trigger_state"]);
            Assert.AreEqual(0, invocations);
            session = "";
            jobs.Clear();
            var missing = Call("status", "interrupted");
            Assert.IsFalse((bool)missing["success"]);
            Assert.AreEqual(0, invocations);
        }

        [Test]
        public void IndependentRequestOutcomeSurvivesResolveObservation()
        {
            var resolve = Call("resolve_packages");
            string add = PackageJobManager.StartJob("add", "com.fixture.other");
            PackageJobManager.CompleteJob(add, true, version: "2.0.0", name: "com.fixture.other");
            var status = Call("status", (string)resolve["data"]["job_id"]);
            Assert.AreEqual("unknown", (string)Evidence(status)["completion"]);
            Assert.AreEqual(PackageJobStatus.Succeeded, PackageJobManager.GetJob(add).Status);
            Assert.AreEqual(1, invocations);
        }

        [TestCase(true, false, "blocked")]
        [TestCase(false, true, "blocked")]
        [TestCase(false, false, "idle")]
        public void ReadinessIsIndependentAndPingDoesNotTrigger(bool compiling, bool updating, string expected)
        {
            Set(
                typeof(ManagePackages),
                "ResolveReadinessReader",
                (Func<JObject>)(() => new JObject { ["is_compiling"] = compiling, ["is_updating"] = updating })
            );
            var initial = Call("resolve_packages");
            var ping = Call("ping");
            Assert.AreEqual(expected, (string)initial["data"]["observations"]["readiness"]["status"]);
            Assert.AreEqual("unknown", (string)Evidence(initial)["completion"]);
            Assert.IsTrue((bool)ping["success"]);
            Assert.AreEqual(1, invocations);
        }

        [Test]
        public void AcknowledgmentWriteFailureCannotPromoteRestoredIntentOrRepeat()
        {
            int writes = 0;
            Set(
                typeof(PackageJobManager),
                "SessionWriter",
                (Action<string>)(
                    value =>
                    {
                        if (++writes == 1)
                            session = value;
                        else
                            throw new Exception("owned-late-write-failure");
                    }
                )
            );
            var initial = Call("resolve_packages");
            Assert.IsTrue((bool)initial["success"]);
            Assert.AreEqual("triggered", (string)Evidence(initial)["trigger_state"]);
            jobs.Clear();
            typeof(PackageJobManager).GetMethod("TryRestoreFromSessionState", Hidden).Invoke(null, null);
            var restored = Call("status", (string)initial["data"]["job_id"]);
            Assert.AreEqual("unknown", (string)Evidence(restored)["trigger_state"]);
            Assert.AreEqual("unknown", (string)Evidence(restored)["completion"]);
            Assert.AreEqual(1, invocations);
        }

        private static void AssertReadPathHasNoDirectClientCalls()
        {
            var codes = typeof(OpCodes)
                .GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(field => field.FieldType == typeof(OpCode))
                .Select(field => (OpCode)field.GetValue(null))
                .GroupBy(code => (ushort)code.Value)
                .ToDictionary(group => group.Key, group => group.First());
            foreach (string name in new[] { "ResolvePackages", "ResolveJobData", "CaptureResolveObservations", "CaptureResolveSnapshot", "Ping", "GetStatus" })
            {
                var method = typeof(ManagePackages).GetMethod(name, Hidden);
                Assert.IsNotNull(method, name);
                byte[] il = method.GetMethodBody().GetILAsByteArray();
                for (int i = 0; i < il.Length; )
                {
                    ushort key = il[i++];
                    if (key == 0xfe)
                        key = (ushort)(0xfe00 | il[i++]);
                    var code = codes[key];
                    if (code.OperandType == OperandType.InlineMethod)
                    {
                        var called = method.Module.ResolveMethod(BitConverter.ToInt32(il, i));
                        Assert.AreNotEqual(
                            "UnityEditor.PackageManager.Client",
                            called.DeclaringType.FullName,
                            "An accidental direct Client call bypasses the explicit fake mutation boundary: " + name
                        );
                    }
                    int length = code.OperandType switch
                    {
                        OperandType.InlineNone => 0,
                        OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                        OperandType.InlineVar => 2,
                        OperandType.InlineI8 or OperandType.InlineR => 8,
                        OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, i),
                        _ => 4,
                    };
                    i += length;
                }
            }
        }

        [TestCase("PendingRequests")]
        [TestCase("PendingListRequests")]
        [TestCase("PendingSearchRequests")]
        public void ProductionOwnedRequestGuardRefusesWithoutAllocatingARequest(string field)
        {
            var pending = (IDictionary)typeof(ManagePackages).GetField(field, Hidden).GetValue(null);
            string owned = "dev05-guard-" + Guid.NewGuid().ToString("N");
            pending.Add(owned, null);
            try
            {
                Set(typeof(ManagePackages), "ResolveHasPendingRequests", originals[typeof(ManagePackages).GetField("ResolveHasPendingRequests", Hidden)]);
                Assert.IsFalse((bool)Call("resolve_packages")["success"]);
                Assert.AreEqual(0, invocations);
            }
            finally
            {
                pending.Remove(owned);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void MalformedOptionalSessionMetadataDoesNotRecoverCompletion(bool malformed)
        {
            session = new JObject
            {
                ["resolve_registration"] = malformed
                    ? (JToken)"private-canary"
                    : new JObject { ["phase"] = "registered", ["observed_unix_ms"] = JToken.Parse("999999999999999999999999999999999") },
                ["jobs"] = new JArray(
                    new JObject
                    {
                        ["job_id"] = "stale",
                        ["status"] = "unknown",
                        ["operation"] = "resolve",
                        ["resolve"] = "private-canary",
                    }
                ),
            }.ToString();
            typeof(PackageJobManager).GetMethod("TryRestoreFromSessionState", Hidden).Invoke(null, null);
            var result = Call("status", "stale");
            Assert.AreEqual("unknown", (string)Evidence(result)["completion"]);
            Assert.IsFalse(result.ToString().Contains("private-canary"));
            Assert.AreEqual(0, invocations);
        }

        [Test]
        public void GenericRequestCompletionCannotPromoteResolve()
        {
            var initial = Call("resolve_packages");
            string id = (string)initial["data"]["job_id"];
            PackageJobManager.CompleteJob(id, true);
            Assert.AreEqual("unknown", (string)Call("status", id)["data"]["status"]);
            Assert.AreEqual(1, invocations);
        }

        [Test]
        [Explicit("Only the separately reviewed owned-project read-only metadata characterization.")]
        public void ActualRegisteredMetadataAndReadiness_ReadOnlyOwnedProject()
        {
            string expected = Environment.GetEnvironmentVariable("UNITY_MCP_NATIVE_QA_PROJECT");
            string nonce = Environment.GetEnvironmentVariable("UNITY_MCP_NATIVE_QA_NONCE");
            Assert.IsTrue(Application.isBatchMode);
            Assert.IsTrue(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("UNITY_MCP_ALLOW_BATCH")));
            Assert.IsFalse(string.IsNullOrWhiteSpace(expected));
            Assert.IsTrue(Guid.TryParseExact(nonce, "N", out _));
            string actual = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            Assert.AreEqual(Path.GetFullPath(expected), actual, "Exact owned QA project required.");
            Assert.IsTrue(actual.Replace('\\', '/').Contains("/.unity-ci/"), "Use the identified disposable CI project.");
            var readers = new[] { "ResolveSnapshotReader", "ResolveReadinessReader", "ResolveClock" }
                .Select(name => typeof(ManagePackages).GetField(name, Hidden))
                .ToArray();
            object[] fakes = readers.Select(field => field.GetValue(null)).ToArray();
            var invoker = typeof(ManagePackages).GetField("ResolveInvoker", Hidden);
            object fakeMutation = invoker.GetValue(null);
            var sessionReader = typeof(PackageJobManager).GetField("SessionReader", Hidden).GetValue(null);
            var sessionWriter = typeof(PackageJobManager).GetField("SessionWriter", Hidden).GetValue(null);
            try
            {
                Set(typeof(ManagePackages), "ResolveInvoker", (Action)(() => Assert.Fail("Read-only observation attempted a mutation.")));
                foreach (var reader in readers)
                    reader.SetValue(null, originals[reader]);
                var ping = Call("ping");
                Assert.IsTrue((bool)ping["success"]);
                var observations = (JObject)ping["data"]["observations"];
                Assert.AreEqual("editor_global", (string)observations["scope"]);
                Assert.AreEqual("none", (string)observations["completion_effect"]);
                Assert.AreEqual("observed", (string)observations["installed_snapshot"]["status"]);
                Assert.GreaterOrEqual((int)observations["installed_snapshot"]["count"], 1);
                Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch((string)observations["installed_snapshot"]["digest"], @"\A[0-9a-f]{64}\z"));
                Assert.AreEqual(JTokenType.Boolean, observations["readiness"]["is_compiling"].Type);
                Assert.AreEqual(JTokenType.Boolean, observations["readiness"]["is_updating"].Type);
                Assert.IsTrue(new[] { "idle", "blocked" }.Contains((string)observations["readiness"]["status"]));
                Assert.AreEqual(0, invocations);
                Assert.AreEqual(0, jobs.Count);
                Assert.AreEqual("", session);
                Assert.AreSame(sessionReader, typeof(PackageJobManager).GetField("SessionReader", Hidden).GetValue(null));
                Assert.AreSame(sessionWriter, typeof(PackageJobManager).GetField("SessionWriter", Hidden).GetValue(null));
                TestContext.WriteLine("DEV05 actual read-only observation: " + observations.ToString(Newtonsoft.Json.Formatting.None));
            }
            finally
            {
                for (int i = 0; i < readers.Length; i++)
                    readers[i].SetValue(null, fakes[i]);
                invoker.SetValue(null, fakeMutation);
            }
        }

        [TestCase("add_registry", true)]
        [TestCase("remove_registry", true)]
        [TestCase("add_registry", false)]
        [TestCase("remove_registry", false)]
        public void RegistryRefusesMalformedBytesOrChangedSnapshotBeforeResolve(string action, bool malformed)
        {
            string root = Path.Combine(Path.GetTempPath(), "McpManifest_" + Guid.NewGuid().ToString("N"));
            string packages = Path.Combine(root, "Packages");
            Directory.CreateDirectory(packages);
            string path = Path.Combine(packages, "manifest.json");
            try
            {
                byte[] input = System.Text.Encoding.UTF8.GetBytes(
                    "{\"name\":\"qxz\",\"dependencies\":{},\"scopedRegistries\":[{\"name\":\"Old\",\"url\":\"https://example.test/old\",\"scopes\":[\"com.old\"]}]}"
                );
                var peer = System.Text.Encoding.UTF8.GetBytes("{\"dependencies\":{},\"peer\":true}");
                if (malformed)
                    input[Array.IndexOf(input, (byte)'x')] = 255;
                File.WriteAllBytes(path, input);
                Set(typeof(ManagePackages), "_registryDataPathForTests", (Func<string>)(() => Path.Combine(root, "Assets")));
                Set(typeof(ManagePackages), "ResolveInvoker", (Action)(() => invocations++));
                Set(typeof(ManagePackages), "_beforeRegistryPublicationForTests", (Action)(() => File.WriteAllBytes(path, peer)));
                var request = new JObject { ["action"] = action, ["name"] = "Old" };
                if (action == "add_registry")
                {
                    request["name"] = "New";
                    request["url"] = "https://example.test/new";
                    request["scopes"] = new JArray("com.new");
                }
                var result = JObject.FromObject(ManagePackages.HandleCommand(request));
                Assert.IsFalse(result.Value<bool>("success"), result.ToString());
                CollectionAssert.AreEqual(malformed ? input : peer, File.ReadAllBytes(path));
                Assert.AreEqual(0, invocations);
            }
            finally
            {
                Directory.Delete(root, true);
            }
        }
    }
}

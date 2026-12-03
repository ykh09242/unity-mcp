using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Tools;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;

namespace MCPForUnityTests.Editor.Services
{
    [Parallelizable(ParallelScope.None)]
    public class PackageQueryJobStoreTests
    {
        private string stored;
        private Func<string> reader;
        private Action<string> writer;
        private Func<long> clock;
        private Dictionary<string, JObject> original;
        private static Dictionary<string, JObject> Receipts =>
            (Dictionary<string, JObject>)typeof(PackageQueryJobStore).GetField("Receipts", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);

        [SetUp]
        public void Setup()
        {
            original = new Dictionary<string, JObject>(Receipts);
            reader = PackageQueryJobStore.SessionReader;
            writer = PackageQueryJobStore.SessionWriter;
            clock = PackageQueryJobStore.Clock;
            Receipts.Clear();
            stored = "";
            PackageQueryJobStore.SessionReader = () => stored;
            PackageQueryJobStore.SessionWriter = value => stored = value;
            PackageQueryJobStore.Clock = () => 1234;
        }

        [TearDown]
        public void Teardown()
        {
            Receipts.Clear();
            foreach (var pair in original)
                Receipts.Add(pair.Key, pair.Value);
            PackageQueryJobStore.SessionReader = reader;
            PackageQueryJobStore.SessionWriter = writer;
            PackageQueryJobStore.Clock = clock;
        }

        [TestCase("list_packages")]
        [TestCase("search_packages")]
        public void MissingQueryHandleFencesOnlyThePackageClientAndKeepsTheOriginalReceipt(string operation)
        {
            const string key = "MCPForUnity.Packages.NativeQueryV1";
            Assert.IsFalse(
                ManagePackages.HasNativeMutation
                    || ManagePackages.MutationRecoveryRequired
                    || ManagePackages.HasNativeQuery
                    || ManagePackages.QueryRecoveryRequired
            );
            var oldList = ManagePackages.ListInvoker;
            var oldSearch = ManagePackages.SearchInvoker;
            int calls = 0;
            bool reserved = false;
            void Enter()
            {
                calls++;
                reserved = ManagePackages.HasNativeQuery && SessionState.GetBool(key, false);
            }
            try
            {
                ManagePackages.ListInvoker = () =>
                {
                    Enter();
                    return null;
                };
                ManagePackages.SearchInvoker = _ =>
                {
                    Enter();
                    throw new InvalidOperationException("fixture");
                };
                var request = new JObject { ["action"] = operation, ["query"] = "fixture" };
                if (operation == "search_packages")
                {
                    var malformed = new JObject { ["action"] = operation, ["query"] = new JArray(123) };
                    Assert.AreEqual("'query' must be a string.", (string)JObject.FromObject(ManagePackages.HandleCommand(malformed))["error"]);
                    Assert.Zero(calls);
                }
                var writer = PackageQueryJobStore.SessionWriter;
                PackageQueryJobStore.SessionWriter = _ => { };
                Assert.IsFalse((bool)JObject.FromObject(ManagePackages.HandleCommand(request))["success"]);
                Assert.Zero(calls);
                PackageQueryJobStore.SessionWriter = writer;
                var response = JObject.FromObject(ManagePackages.HandleCommand(request));
                Assert.IsTrue(reserved);
                Assert.AreEqual("unknown", (string)response["data"]["status"]);
                Assert.IsTrue(ManagePackages.QueryRecoveryRequired);
                Assert.IsFalse(ManagePackages.MutationRecoveryRequired);
                Assert.IsFalse((bool)JObject.FromObject(ManagePackages.HandleCommand(request))["success"]);
                Reload();
                var status = JObject.FromObject(ManagePackages.HandleCommand(new JObject { ["action"] = "status", ["job_id"] = response["data"]["job_id"] }));
                Assert.IsTrue(JToken.DeepEquals(response["data"], status["data"]));
                Assert.AreEqual(1, calls);
            }
            finally
            {
                ManagePackages.ListInvoker = oldList;
                ManagePackages.SearchInvoker = oldSearch;
                typeof(ManagePackages).GetField("LostQueryOwner", BindingFlags.Static | BindingFlags.NonPublic).SetValue(null, false);
                SessionState.EraseBool(key);
            }
        }

        [TestCase("list_packages")]
        [TestCase("search_packages")]
        public void PendingQueryRetainsIdentityAndOriginalAdmissionAfterRestore(string operation)
        {
            string id = PackageQueryJobStore.Begin(operation);
            Assert.NotNull(id);
            Reload();
            JObject receipt = PackageQueryJobStore.Get(id);
            Assert.AreEqual(id, (string)receipt["data"]["job_id"]);
            Assert.AreEqual(operation, (string)receipt["data"]["operation"]);
            Assert.AreEqual("unknown", (string)receipt["data"]["status"]);
            Assert.AreEqual(1234, (long)receipt["data"]["started_unix_ms"]);
            Assert.IsNull(receipt["data"]["finished_unix_ms"]);
            Assert.AreEqual("request_lost_after_reload", (string)receipt["data"]["recovery"]["reason"]);
            Assert.IsFalse((bool)receipt["data"]["recovery"]["retry_safe"]);
            PackageQueryJobStore.Persist();
            Reload();
            Assert.AreEqual("unknown", (string)PackageQueryJobStore.Get(id)["data"]["status"]);
        }

        [TestCase("list_packages", true)]
        [TestCase("search_packages", true)]
        [TestCase("list_packages", false)]
        [TestCase("search_packages", false)]
        public void CompletedQueryRetainsItsOutcomeAndResult(string operation, bool success)
        {
            string id = PackageQueryJobStore.Begin(operation);
            var response = new JObject
            {
                ["success"] = success,
                ["data"] = new JObject { ["count"] = 1, ["packages"] = new JArray(new JObject { ["name"] = "com.fixture.tool" }) },
            };
            if (!success)
                response["error"] = "Owned error";
            JObject completed = PackageQueryJobStore.Complete(id, operation, response);
            Reload();
            Assert.IsTrue(JToken.DeepEquals(completed, PackageQueryJobStore.Get(id)));
            Assert.AreEqual(success ? "succeeded" : "failed", (string)completed["data"]["status"]);
            Assert.AreEqual("com.fixture.tool", (string)completed["data"]["packages"][0]["name"]);
        }

        [Test]
        public void RetryUsesOnlyItsMatchingReceiptAcrossReload()
        {
            const string first = "query-11111111111111111111111111111111";
            const string second = "query-22222222222222222222222222222222";
            Assert.AreEqual(first, PackageQueryJobStore.Begin("search_packages", first, "alpha"));
            Assert.AreEqual(second, PackageQueryJobStore.Begin("search_packages", second, "beta"));
            var completed = PackageQueryJobStore.Complete(second, "search_packages", new JObject { ["success"] = true });
            Reload();
            JObject Retry(string action, string id, string query) =>
                JObject.FromObject(
                    ManagePackages.HandleCommand(
                        new JObject
                        {
                            ["action"] = action,
                            ["query_id"] = id,
                            ["query"] = query,
                        }
                    )
                );
            Assert.AreEqual("unknown", (string)Retry("search_packages", first, "alpha")["data"]["status"]);
            Assert.IsTrue(JToken.DeepEquals(completed, Retry("search_packages", second, "beta")));
            Assert.IsFalse((bool)Retry("search_packages", second, "alpha")["success"]);
            Assert.IsFalse((bool)Retry("list_packages", second, "beta")["success"]);
            Assert.IsFalse((bool)Retry("list_packages", "invalid", "beta")["success"]);
            Assert.AreEqual(2, Receipts.Count);
        }

        [Test]
        public void BoundedHistoryRetainsPendingAndLostQueries()
        {
            string pending = PackageQueryJobStore.Begin("list_packages");
            for (int i = 0; i < 20; i++)
            {
                string id = PackageQueryJobStore.Begin("search_packages");
                PackageQueryJobStore.Complete(id, "search_packages", new JObject { ["success"] = true });
            }
            Reload();
            Assert.NotNull(PackageQueryJobStore.Get(pending));
            Assert.AreEqual(11, Receipts.Count);
            for (int i = 0; i < 63; i++)
                Assert.NotNull(PackageQueryJobStore.Begin("list_packages"));
            Assert.IsNull(PackageQueryJobStore.Begin("search_packages"));
            Reload();
            Assert.AreEqual(74, Receipts.Count);
            Assert.NotNull(PackageQueryJobStore.Get(pending));
        }

        [Test]
        public void OversizedResultRetainsProvedCompletionWithExplicitUnavailableResult()
        {
            string id = PackageQueryJobStore.Begin("list_packages");
            var response = new JObject
            {
                ["success"] = true,
                ["data"] = new JObject { ["large"] = new string('x', 140 * 1024) },
            };
            var timer = Stopwatch.StartNew();
            PackageQueryJobStore.Complete(id, "list_packages", response);
            Assert.Less(timer.ElapsedMilliseconds, 5000, "Oversized payloads must be discarded before credential pattern scans.");
            Reload();
            var data = PackageQueryJobStore.Get(id)["data"];
            Assert.AreEqual("succeeded", (string)data["status"]);
            Assert.AreEqual("size_limit", (string)data["result_availability"]);
            Assert.IsNull(data["large"]);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void QueryRetentionNeverStoresOrReturnsCredentials(bool oversized)
        {
            string id = PackageQueryJobStore.Begin("search_packages");
            var response = new JObject
            {
                ["success"] = false,
                ["error"] = "https://user:secret@host/repo.git?token=secret",
                ["data"] = new JObject { ["payload"] = oversized ? new string('x', 140 * 1024) : "user:secret@host:repo.git#secret" },
            };
            var timer = Stopwatch.StartNew();
            JObject completed = PackageQueryJobStore.Complete(id, "search_packages", response);
            Assert.Less(timer.ElapsedMilliseconds, 5000);
            StringAssert.DoesNotContain("secret", completed.ToString());
            StringAssert.DoesNotContain("secret", stored);
            Assert.AreEqual(oversized ? "size_limit" : "available", (string)completed["data"]["result_availability"]);
            Reload();
            StringAssert.DoesNotContain("secret", PackageQueryJobStore.Get(id).ToString());
            Assert.AreEqual("failed", (string)PackageQueryJobStore.Get(id)["data"]["status"]);
        }

        [TestCase("{")]
        [TestCase("{\"version\":1,\"jobs\":[{}]}")]
        [TestCase("{\"version\":2,\"jobs\":[]}")]
        [TestCase("{\"version\":1,\"version\":1,\"jobs\":[]}")]
        [TestCase("{\"version\":1,\"jobs\":[]} false")]
        public void MalformedStorageDoesNotCreateReceipts(string text)
        {
            stored = text;
            Reload();
            Assert.AreEqual(0, Receipts.Count);
        }

        [Test]
        public void OversizedStorageDoesNotCreateReceipts()
        {
            stored = new string(' ', 2 * 1024 * 1024 + 1);
            Reload();
            Assert.AreEqual(0, Receipts.Count);
        }

        [Test]
        public void FailedAdmissionPersistenceDoesNotAdmitWork()
        {
            PackageQueryJobStore.SessionWriter = value => throw new InvalidOperationException("owned fixture");
            Assert.IsNull(PackageQueryJobStore.Begin("list_packages"));
            Assert.AreEqual(0, Receipts.Count);
        }

        private static void Reload()
        {
            Receipts.Clear();
            PackageQueryJobStore.Restore();
        }
    }
}

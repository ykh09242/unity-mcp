using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;

namespace MCPForUnityTests.Editor.Tools
{
    /// <summary>
    /// Tests for RunTests tool functionality.
    /// Injects a test service so request validation never launches recursive test runs.
    /// </summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    public class RunTestsTests
    {
        private const BindingFlags StaticPrivate = BindingFlags.NonPublic | BindingFlags.Static;
        private static readonly FieldInfo ServiceField = typeof(MCPServiceLocator).GetField("_testRunnerService", StaticPrivate);
        private static readonly FieldInfo CurrentField = typeof(TestJobManager).GetField("_currentJobId", StaticPrivate);
        private static readonly FieldInfo PersistField = typeof(TestJobManager).GetField("_lastPersistUnixMs", StaticPrivate);
        private static Dictionary<string, TestJob> Jobs => (Dictionary<string, TestJob>)typeof(TestJobManager).GetField("Jobs", StaticPrivate).GetValue(null);
        private Dictionary<string, TestJob> originalJobs;
        private object originalService;
        private object originalCurrent;
        private object originalPersist;
        private string originalJobsSession;
        private string originalCurrentSession;
        private CapturingTestService service;

        [SetUp]
        public void SetUp()
        {
            originalJobs = new Dictionary<string, TestJob>(Jobs);
            originalCurrent = CurrentField.GetValue(null);
            originalPersist = PersistField.GetValue(null);
            originalService = ServiceField.GetValue(null);
            originalJobsSession = SessionState.GetString("MCPForUnity.TestJobsV1", "");
            originalCurrentSession = SessionState.GetString("MCPForUnity.CurrentTestJobIdV1", "");
            Jobs.Clear();
            CurrentField.SetValue(null, null);
            service = new CapturingTestService();
            ServiceField.SetValue(null, service);
        }

        [TearDown]
        public void TearDown()
        {
            Jobs.Clear();
            foreach (var pair in originalJobs)
                Jobs.Add(pair.Key, pair.Value);
            CurrentField.SetValue(null, originalCurrent);
            PersistField.SetValue(null, originalPersist);
            ServiceField.SetValue(null, originalService);
            SessionState.SetString("MCPForUnity.TestJobsV1", originalJobsSession);
            SessionState.SetString("MCPForUnity.CurrentTestJobIdV1", originalCurrentSession);
        }

        [TestCase(1, false)]
        [TestCase(9, false)]
        [TestCase(2048, false)]
        [TestCase(1, true)]
        public void OwnedStartReplaysAcrossRestoreAndRefusesConflictingForeignAndEvictedIds(int count, bool longName)
        {
            const string floorKey = "MCPForUnity.TestJobRetiredThroughV1";
            string oldFloor = SessionState.GetString(floorKey, "0");
            string Allocate(long timestamp) => timestamp.ToString("x12") + "7aaa8" + Guid.NewGuid().ToString("N").Substring(17);
            JObject Start(JObject request) => JObject.FromObject(MCPForUnity.Editor.Tools.RunTests.HandleCommand(request).GetAwaiter().GetResult());
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string id = Allocate(now);
            var options = new JObject
            {
                ["name"] = "EditMode",
                ["job_id"] = id,
                ["job_session"] = CompilationJobTracker.Ledger.SessionId,
            };
            string first = longName ? new string('s', 3500) : "First";
            var request = new JObject
            {
                ["source_token"] = new string('a', 64),
                ["mode"] = options,
                ["testNames"] =
                    count == 1
                        ? new JValue(first)
                        : new JArray(
                            Enumerable.Range(0, count).Select(i => count == 9 ? new string((char)('a' + i), 500) : "Selected.Long.Name.For.Queued.Test" + i)
                        ),
            };
            try
            {
                SessionState.SetString(floorKey, "0");
                Assert.AreEqual(id, (string)Start(request)["data"]["job_id"]);
                Assert.AreEqual(id, (string)Start(request)["data"]["job_id"]);
                var original = request["testNames"];
                request["testNames"] = new JArray("Second");
                StringAssert.Contains("test_request_conflict", Start(request).ToString());
                request["testNames"] = count == 1 ? new JArray(first) : original;
                options["job_id"] = Allocate(now + 1);
                StringAssert.Contains("tests_running", Start(request).ToString());
                options["job_id"] = id;

                Jobs.Clear();
                CurrentField.SetValue(null, null);
                typeof(TestJobManager).GetMethod("TryRestoreFromSessionState", StaticPrivate).Invoke(null, null);
                Assert.AreEqual(id, (string)Start(request)["data"]["job_id"]);
                Assert.AreEqual(1, service.Calls);
                Assert.AreEqual(count, Jobs[id].RunAdmission["filters"]["TestNames"].Count());
                Assert.AreEqual(new string('a', 64), (string)Jobs[id].RunAdmission["filters"]["SourceToken"]);

                Jobs[id].Status = TestJobStatus.Succeeded;
                Jobs[id].LastUpdateUnixMs = 1;
                CurrentField.SetValue(null, null);
                for (int i = 0; i < 10; i++)
                {
                    string other = Guid.NewGuid().ToString("N");
                    Jobs[other] = new TestJob
                    {
                        JobId = other,
                        Mode = "EditMode",
                        Status = TestJobStatus.Succeeded,
                        StartedUnixMs = now,
                        LastUpdateUnixMs = now,
                    };
                }
                Assert.IsTrue(TestJobManager.PersistResultArtifactMetadata());
                Assert.IsFalse(Jobs.ContainsKey(id));
                StringAssert.Contains("test_request_expired", Start(request).ToString());
                Assert.AreEqual(1, service.Calls);
            }
            finally
            {
                SessionState.SetString(floorKey, oldFloor);
            }
        }

        private static readonly string[] SelectorKeys =
        {
            "testNames",
            "test_names",
            "groupNames",
            "group_names",
            "categoryNames",
            "category_names",
            "assemblyNames",
            "assembly_names",
        };

        private static IEnumerable<TestCaseData> MalformedSelectors()
        {
            foreach (string key in SelectorKeys)
            foreach (
                string json in new[]
                {
                    "42",
                    "true",
                    "{}",
                    "[]",
                    "\"\"",
                    "\" \"",
                    "[\"\",\" \"]",
                    "\"[]\"",
                    "[[]]",
                    "[\"Valid\",42]",
                    "[\"Valid\",true]",
                    "[\"Valid\",{}]",
                    "[\"Valid\",null]",
                    "\"[\\\"Valid\\\",42]\"",
                    "[\"[\\\"Valid\\\",42]\"]",
                    "[[\"Valid\",42]]",
                }
            )
                yield return new TestCaseData(key, json);
        }

        [TestCaseSource(nameof(MalformedSelectors))]
        public void MalformedSelector_RejectsBeforeJobReservationOrServiceCall(string key, string json)
        {
            string jobsSession = SessionState.GetString("MCPForUnity.TestJobsV1", "");
            string currentSession = SessionState.GetString("MCPForUnity.CurrentTestJobIdV1", "");
            var response = MCPForUnity.Editor.Tools.RunTests.HandleCommand(new JObject { [key] = JToken.Parse(json) }).GetAwaiter().GetResult();
            Assert.AreEqual(0, service.Calls, "Malformed selector reached the test runner before rejection.");
            Assert.IsInstanceOf<ErrorResponse>(response, "Malformed selectors must not start an unfiltered or altered test run.");
            Assert.AreEqual(false, (bool?)JObject.FromObject(((ErrorResponse)response).Data)["test_job_created"]);
            StringAssert.Contains(key.Replace("_", "").ToLowerInvariant(), ((ErrorResponse)response).Error.Replace("_", "").ToLowerInvariant());
            Assert.AreEqual(0, Jobs.Count);
            Assert.IsNull(TestJobManager.CurrentJobId);
            Assert.AreEqual(jobsSession, SessionState.GetString("MCPForUnity.TestJobsV1", ""));
            Assert.AreEqual(currentSession, SessionState.GetString("MCPForUnity.CurrentTestJobIdV1", ""));
        }

        [TestCase("scene_save_policy")]
        [TestCase("sceneSavePolicy")]
        [TestCase("case_id")]
        [TestCase("caseId")]
        [TestCase("snapshot")]
        public void MisplacedExplicitOptionsCannotStartALegacyRun(string field)
        {
            var parameters = new JObject
            {
                ["mode"] = "EditMode",
                [field] = "x",
                ["source_token"] = new string('a', 64),
            };
            var response = JObject.FromObject(MCPForUnity.Editor.Tools.RunTests.HandleCommand(parameters).GetAwaiter().GetResult());
            Assert.AreEqual(false, (bool?)response["data"]["test_job_created"]);
            Assert.AreEqual(0, service.Calls);
        }

        [Test]
        public void LegacyModeParserRejectsStructuredSingleCaseBeforeJobCreation()
        {
            var options = new JObject
            {
                ["name"] = "EditMode",
                ["case_id"] = "id:a",
                ["snapshot"] = new string('a', 32),
            };
            Assert.IsFalse(MCPForUnity.Editor.Resources.Tests.ModeParser.TryParse(options.ToString(), out _, out _));
        }

        private static IEnumerable<TestCaseData> ValidSelectors()
        {
            foreach (string key in SelectorKeys)
            foreach (
                string json in new[] { "\"Valid\"", "[\"Valid\"]", "\"[\\\"Valid\\\"]\"", "[\"[\\\"Valid\\\"]\"]", "[[\"Valid\"]]", "[\"\",\"Valid\",\" \"]" }
            )
                yield return new TestCaseData(key, json);
        }

        [TestCaseSource(nameof(ValidSelectors))]
        public void ValidSelector_PreservesSupportedEncodingsAndAliases(string key, string json)
        {
            var response = MCPForUnity
                .Editor.Tools.RunTests.HandleCommand(new JObject { [key] = JToken.Parse(json), ["source_token"] = new string('a', 64) })
                .GetAwaiter()
                .GetResult();
            Assert.IsInstanceOf<SuccessResponse>(response);
            Assert.AreEqual(1, service.Calls);
            string[] selected =
                key.StartsWith("test") ? service.Options.TestNames
                : key.StartsWith("group") ? service.Options.GroupNames
                : key.StartsWith("category") ? service.Options.CategoryNames
                : service.Options.AssemblyNames;
            CollectionAssert.AreEqual(new[] { "Valid" }, selected);
        }

        [TestCase(null)]
        [TestCase("null")]
        public void OptionalSelectorDefaults_RemainUnfiltered(string json)
        {
            var request = new JObject { ["source_token"] = new string('a', 64) };
            if (json != null)
                foreach (string key in new[] { "testNames", "groupNames", "categoryNames", "assemblyNames" })
                    request[key] = JToken.Parse(json);
            var response = MCPForUnity.Editor.Tools.RunTests.HandleCommand(request).GetAwaiter().GetResult();
            Assert.IsInstanceOf<SuccessResponse>(response);
            Assert.AreEqual(1, service.Calls);
            Assert.IsNull(service.Options.TestNames);
            Assert.IsNull(service.Options.GroupNames);
            Assert.IsNull(service.Options.CategoryNames);
            Assert.IsNull(service.Options.AssemblyNames);
            Assert.IsTrue(service.Options.RequireSourceFreshness);
            Assert.AreEqual(new string('a', 64), service.Options.SourceToken);
        }

        private sealed class CapturingTestService : ITestRunnerService
        {
            public int Calls;
            public TestFilterOptions Options;
            public Exception StartupError;
            private readonly TaskCompletionSource<TestRunResult> completion = new TaskCompletionSource<TestRunResult>();

            public Task<TestRunResult> RunTestsAsync(TestMode mode, TestFilterOptions filterOptions = null)
            {
                Calls++;
                Options = filterOptions;
                if (StartupError != null)
                    throw StartupError;
                return completion.Task;
            }

            public Task<IReadOnlyList<Dictionary<string, string>>> GetTestsAsync(TestMode? mode) => throw new NotSupportedException();
        }

        [Test]
        public void HandleCommand_WhenTestsAlreadyRunning_ReturnsBusyError()
        {
            // Arrange: Force TestJobManager into a "busy" state without starting a real run.
            // We do this via reflection because TestJobManager is internal.
            var asm = typeof(MCPForUnity.Editor.Services.MCPServiceLocator).Assembly;
            var testJobManagerType = asm.GetType("MCPForUnity.Editor.Services.TestJobManager");
            Assert.NotNull(testJobManagerType, "Could not locate TestJobManager type via reflection");

            var currentJobIdField = testJobManagerType.GetField("_currentJobId", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(currentJobIdField, "Could not locate TestJobManager._currentJobId field");

            var originalJobId = currentJobIdField.GetValue(null) as string;
            currentJobIdField.SetValue(null, "busy-test-job-id");

            try
            {
                var resultObj = MCPForUnity
                    .Editor.Tools.RunTests.HandleCommand(new JObject { ["source_token"] = new string('a', 64) })
                    .GetAwaiter()
                    .GetResult();

                Assert.IsInstanceOf<ErrorResponse>(resultObj);
                var err = (ErrorResponse)resultObj;
                Assert.AreEqual(false, err.Success);
                Assert.AreEqual("tests_running", err.Code);

                var data = err.Data != null ? JObject.FromObject(err.Data) : null;
                Assert.NotNull(data, "Expected data payload on tests_running error");
                Assert.AreEqual("tests_running", data["reason"]?.ToString());
                Assert.AreEqual(false, (bool?)data["test_job_created"]);
                Assert.GreaterOrEqual(data["retry_after_ms"]?.Value<int>() ?? 0, 500);
            }
            finally
            {
                currentJobIdField.SetValue(null, originalJobId);
            }
        }

        [Test]
        public void SynchronousFailureAfterJobCreationCannotClaimBusyRefusal()
        {
            service.StartupError = new InvalidOperationException("Native execution is already in progress.");
            var reply = JObject.FromObject(
                MCPForUnity.Editor.Tools.RunTests.HandleCommand(new JObject { ["source_token"] = new string('a', 64) }).GetAwaiter().GetResult()
            );
            Assert.AreEqual(1, service.Calls);
            Assert.AreEqual(false, (bool?)reply["success"]);
            Assert.AreNotEqual("tests_running", (string)reply["error"]);
            Assert.IsNull(reply["data"]?["test_job_created"]);
        }

        [Test]
        public void HandleCommand_WithInvalidMode_ReturnsError()
        {
            var resultObj = MCPForUnity.Editor.Tools.RunTests.HandleCommand(new JObject { ["mode"] = "NotARealMode" }).GetAwaiter().GetResult();

            Assert.IsInstanceOf<ErrorResponse>(resultObj);
            var err = (ErrorResponse)resultObj;
            Assert.AreEqual(false, err.Success);
            Assert.IsTrue(err.Error.Contains("Unknown test mode", StringComparison.OrdinalIgnoreCase));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void OnlyDeterministicAdmissionRollbackProvesNoJob(bool persistenceUncertain)
        {
            const string marker = "MCPForUnity.TestAdmissionWriteV1";
            var previous = SessionState.GetString(marker, "");
            try
            {
                var request = new JObject { ["source_token"] = new string('a', 64) };
                if (persistenceUncertain)
                    SessionState.SetString(marker, "previous-write-outcome-unknown");
                else
                {
                    // The former 9 x 500-byte list now fits the queued selection budget.
                    request["testNames"] = new JArray("Other", new string('x', 4097));
                }
                var reply = JObject.FromObject(MCPForUnity.Editor.Tools.RunTests.HandleCommand(request).GetAwaiter().GetResult());
                Assert.AreEqual(false, (bool?)reply["success"]);
                Assert.AreEqual(0, service.Calls);
                Assert.AreEqual(0, Jobs.Count);
                Assert.IsNull(TestJobManager.CurrentJobId);
                if (persistenceUncertain)
                {
                    StringAssert.Contains("could not be persisted", (string)reply["error"]);
                    Assert.IsNull(reply["data"]?["test_job_created"]);
                }
                else
                {
                    StringAssert.Contains("exceeds bounded metadata", (string)reply["error"]);
                    Assert.AreEqual(false, (bool?)reply["data"]["test_job_created"]);
                }
            }
            finally
            {
                SessionState.SetString(marker, previous);
            }
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("old-source")]
        public void SourceEvidenceMissingRefusesBeforeReservingAJob(string token)
        {
            var response = MCPForUnity.Editor.Tools.RunTests.HandleCommand(new JObject { ["source_token"] = token }).GetAwaiter().GetResult();
            Assert.IsInstanceOf<ErrorResponse>(response);
            Assert.AreEqual("source_freshness_required", ((ErrorResponse)response).Code);
            Assert.AreEqual(0, service.Calls);
            Assert.AreEqual(0, Jobs.Count);
        }
    }
}

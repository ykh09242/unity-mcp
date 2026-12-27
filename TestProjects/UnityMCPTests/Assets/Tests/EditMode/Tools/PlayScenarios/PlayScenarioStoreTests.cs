using System;
using System.IO;
using System.Linq;
using MCPForUnity.Editor.Services.PlayScenarios;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace MCPForUnityTests.Editor.Tools.PlayScenarios
{
    public class PlayScenarioStoreTests
    {
        private string root;
        private PlayScenarioStore store;
        private string Definitions => Path.Combine(root, "ProjectSettings/MCPForUnity/PlayScenarios");
        private string Reports => Path.Combine(root, "Library/MCPForUnity/PlayScenarioRuns");

        [SetUp]
        public void SetUp()
        {
            root = Path.Combine(Path.GetTempPath(), "unity-mcp-play-scenario-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            store = new PlayScenarioStore(root);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }

        [Test]
        public void InvalidCopyNamesDoNotHideDefinitionsOrPreventSaves()
        {
            Directory.CreateDirectory(Definitions);
            File.WriteAllText(Path.Combine(Definitions, "menu - Copy.json"), "unrelated");
            string suites = Path.Combine(root, "ProjectSettings/MCPForUnity/PlayScenarioSuites");
            Directory.CreateDirectory(suites);
            File.WriteAllText(Path.Combine(suites, "suite - Copy.json"), "unrelated");
            store.Save(Definition());
            CollectionAssert.AreEqual(new[] { "menu-start" }, store.List());
            Assert.IsEmpty(store.Suites.List());
            Assert.AreEqual("unrelated", File.ReadAllText(Path.Combine(Definitions, "menu - Copy.json")));
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void DraftSaveRechecksVersionAfterEnumeration(bool suite, bool remove)
        {
            const string name = "menu-start";
            var definition = Definition();
            var group = new PlayScenarioSuiteDefinition
            {
                Name = name,
                Scenarios = new System.Collections.Generic.List<string> { name },
            };
            string Save(string expected) => suite ? store.Suites.SaveDraft(group, expected) : store.SaveDraft(definition, expected);
            string version = Save(null);
            string directory = suite ? Path.Combine(root, "ProjectSettings/MCPForUnity/PlayScenarioSuites") : Definitions;
            string path = Path.Combine(directory, name + ".json");
            Assert.AreEqual(version, Save(version));
            File.WriteAllText(Path.Combine(directory, "peer - Copy.json"), "unrelated");
            bool fired = false;
            void Change(string message, string trace, UnityEngine.LogType type)
            {
                if (fired || !message.Contains("peer - Copy.json"))
                    return;
                fired = true;
                if (remove)
                    File.Delete(path);
                else
                    File.WriteAllText(path, "replacement");
            }
            UnityEngine.Application.logMessageReceived += Change;
            try
            {
                Assert.Throws<IOException>(() => Save(version));
            }
            finally
            {
                UnityEngine.Application.logMessageReceived -= Change;
            }
            Assert.IsTrue(fired);
            Assert.AreEqual(!remove, File.Exists(path));
            if (!remove)
                Assert.AreEqual("replacement", File.ReadAllText(path));
            Assert.IsEmpty(Directory.GetFiles(directory, "*.tmp"));
        }

        private static PlayScenarioDefinition Definition(string name = "menu-start") => PlayScenarioDefinition.Parse(PlayScenarioDefinitionTests.Valid(name));

        [Test]
        public void MalformedGameTextCannotBreakStrictReportWriters()
        {
            var run = Run(Guid.NewGuid().ToString("N"));
            var buffer = new PlayScenarioLogBuffer();
            buffer.Add(101, "Error", "start\uD800x\uDC00\U0001F680", "bad\uDC00");
            buffer.Add(102, "Log", new string('x', 1023) + "\U0001F680", "\U0001F680");
            buffer.DrainTo(run);
            store.SaveReport(run);
            var read = new PlayScenarioStore(root).GetReport(run.JobId);
            StringAssert.Contains("[invalid UTF-16 replaced] start\uFFFDx\uFFFD\U0001F680", read.Logs[0].Message);
            StringAssert.EndsWith("bad\uFFFD", read.Logs[0].StackTrace);
            Assert.AreEqual(1023, read.Logs[1].Message.Length);
            Assert.AreEqual("\U0001F680", read.Logs[1].StackTrace);
            string path = Path.Combine(root, "run.json");
            MCPForUnity.Runtime.PlayScenarios.PlayScenarioPlayerFiles.WriteNew(path, JObject.FromObject(run).ToString(), 1024 * 1024);
            StringAssert.Contains("invalid UTF-16 replaced", File.ReadAllText(path));
        }

        private static PlayScenarioRun Run(string jobId) =>
            new PlayScenarioRun
            {
                JobId = jobId,
                Scenario = Definition(),
                RepeatCount = 1,
                Status = "succeeded",
                Phase = "finished",
                StartedUnixMs = 100,
                DeadlineUnixMs = 1000,
                FinishedUnixMs = 500,
            };

        [Test]
        public void RoundTripReplacementListingAndDeleteAreDetached()
        {
            CollectionAssert.IsEmpty(store.List());
            store.Save(Definition("z"));
            store.Save(Definition("a"));
            CollectionAssert.AreEqual(new[] { "a", "z" }, store.List());
            var value = store.Get("a");
            value.PollIntervalMs = 700;
            Assert.AreEqual(250, store.Get("a").PollIntervalMs);
            store.Save(value);
            Assert.AreEqual(700, store.Get("a").PollIntervalMs);
            Assert.AreEqual(0, Directory.GetFiles(Definitions, "*.tmp").Length);
            Assert.IsTrue(store.Delete("a"));
            Assert.IsFalse(store.Delete("a"));
            Assert.Throws<ArgumentException>(() => store.Get("../a"));
            Assert.Throws<ArgumentException>(() => store.Delete("../a"));
        }

        [Test]
        public void DefinitionCountAndByteLimitsPreserveExistingFiles()
        {
            store.Save(Definition("scenario-0"));
            for (int i = 1; i < 1000; i++)
                File.WriteAllText(Path.Combine(Definitions, "scenario-" + i + ".json"), JsonConvert.SerializeObject(Definition("scenario-" + i)));
            Assert.Throws<InvalidOperationException>(() => store.Save(Definition("overflow")));
            store.Save(Definition("scenario-0"));
            Assert.AreEqual(1000, store.List().Count);
            Assert.That(store.Get("scenario-999").Name, Is.EqualTo("scenario-999"));
            File.WriteAllText(Path.Combine(Definitions, "scenario-0.json"), new string(' ', PlayScenarioDefinition.MaximumDefinitionBytes + 1));
            Assert.Throws<InvalidDataException>(() => store.Get("scenario-0"));
            var huge = Definition("scenario-1");
            huge.Steps = Enumerable
                .Range(0, 128)
                .Select(_ => new PlayScenarioStep
                {
                    Name = "object",
                    Action = "wait_object",
                    Target = new string('a', 4000),
                    Scene = "Assets/" + new string('a', 4000) + ".unity",
                })
                .ToList();
            huge.SetupSteps = Enumerable
                .Range(0, 32)
                .Select(_ => new PlayScenarioStep
                {
                    Name = "load",
                    Action = "load_scene",
                    Scene = "Assets/" + new string('a', 4000) + ".unity",
                })
                .ToList();
            Assert.Throws<ArgumentException>(() => store.Save(huge));
            Assert.AreEqual(4, store.Get("scenario-1").Steps.Count);
            Assert.AreEqual(0, Directory.GetFiles(Definitions, "*.tmp").Length);
        }

        [Test]
        public void RejectsStoredUnknownFieldsDuplicateKeysAndMismatchedName()
        {
            store.Save(Definition());
            string path = Path.Combine(Definitions, "menu-start.json");
            var value = PlayScenarioDefinitionTests.Valid();
            value["extra"] = 1;
            File.WriteAllText(path, value.ToString());
            Assert.Throws<ArgumentException>(() => store.Get("menu-start"));
            File.WriteAllText(path, "{\"name\":\"a\",\"name\":\"b\"}");
            Assert.Throws<JsonReaderException>(() => store.Get("menu-start"));
            File.WriteAllText(path, PlayScenarioDefinitionTests.Valid("different").ToString());
            Assert.Throws<InvalidDataException>(() => store.Get("menu-start"));
            CollectionAssert.AreEqual(new[] { "menu-start" }, store.List());
        }

        [TestCase("target_missing")]
        [TestCase("target_ambiguous")]
        [TestCase("condition_unmet")]
        [TestCase("property_mismatch")]
        [TestCase("input_blocked")]
        [TestCase("capability_unavailable")]
        [TestCase("action_exception")]
        [TestCase("step_timeout")]
        [TestCase("run_timeout")]
        [TestCase("play_start_timeout")]
        [TestCase("unexpected_log")]
        [TestCase("cancelled")]
        [TestCase("interrupted")]
        [TestCase("cleanup_timeout")]
        [TestCase("resource_assertion_failed")]
        [TestCase("resource_measurement_failed")]
        [TestCase("query_budget_exceeded")]
        [TestCase("reset_participant_unavailable")]
        [TestCase("state_provider_unavailable")]
        [TestCase("state_provider_error")]
        [TestCase("performance_budget_failed")]
        [TestCase("screenshot_checkpoint_failed")]
        [TestCase("event_stream_unavailable")]
        [TestCase("event_sequence_exhausted")]
        [TestCase("event_history_unavailable")]
        [TestCase("event_journal_overflow")]
        [TestCase("input_lease_expired")]
        public void FailureEvidenceSurvivesNextSaveAndReopen(string code)
        {
            var definition = PlayScenarioDefinition.Parse(
                JObject.Parse(
                    "{'name':'capture','steps':[{'name':'load','action':'load_scene','scene':'Assets/Menu.unity','screenshot':{'name':'menu','width':1,'height':1}}]}"
                )
            );
            var run = PlayScenarioEngine.Create(definition, Guid.NewGuid().ToString("N"), 1, 30, 1000);
            var step = run.Steps[0];
            step.Status = "failed";
            step.Screenshot = new PlayScenarioScreenshotResult
            {
                Name = "menu",
                Status = "captured",
                RequestedWidth = 1,
                RequestedHeight = 1,
                Width = 1,
                Height = 1,
                Sha256 = PlayScenarioReportHistory.Digest(new byte[] { 1 }, 1),
            };
            step.Screenshot.Path = store.SaveCheckpointScreenshot(run.JobId, step, new byte[] { 1 });
            run.Failure = new PlayScenarioFailure { Code = code, Stage = code == "play_start_timeout" ? "starting" : "main" };
            run.CleanupFailures.Add(new PlayScenarioFailure { Code = code, Stage = code == "play_start_timeout" ? "starting" : "cleanup" });
            store.SaveReport(run);
            store.SaveReport(Run(Guid.NewGuid().ToString("N")));
            var restored = new PlayScenarioStore(root).GetReport(run.JobId);
            Assert.AreEqual(code, restored.Failure.Code);
            Assert.AreEqual(code, restored.CleanupFailures.Single().Code);
            CollectionAssert.AreEqual(new byte[] { 1 }, File.ReadAllBytes(Path.Combine(Reports, step.Screenshot.Path)));
            run.Failure.Code = "unsupported";
            Assert.Throws<ArgumentException>(() => store.SaveReport(run));
        }

        [Test]
        public void ReportsRoundTripRetainTwentyAndRejectUnboundedPayloads()
        {
            for (int i = 0; i < 25; i++)
            {
                string jobId = i.ToString("x32");
                var run = Run(jobId);
                string relative = store.SaveReport(run);
                Assert.AreEqual(relative, run.ReportPath);
                Assert.AreEqual(relative, store.GetReport(jobId).ReportPath);
            }
            Assert.AreEqual(20, Directory.GetFiles(Reports, "*.json").Length);
            var latest = Run(24.ToString("x32"));
            store.SaveReport(latest);
            Assert.AreEqual(20, Directory.GetFiles(Reports, "*.json").Length);
            latest.Error = new string('a', 2 * 1024 * 1024);
            Assert.Throws<ArgumentException>(() => store.SaveReport(latest));
            Assert.AreEqual(store.GetReport(latest.JobId).ReportPath, latest.ReportPath);
            Assert.IsNull(store.GetReport(latest.JobId).Error);
            Assert.AreEqual(0, Directory.GetFiles(Reports, "*.tmp").Length);
            Assert.Throws<ArgumentException>(() => store.GetReport("../x"));
        }

        [Test]
        public void PagedHistoryListsTwentyLongRunsAndReadsOneSelectedReport()
        {
            string[] ids = Enumerable.Range(0, 20).Select(i => i.ToString("x32")).ToArray();
            var run = Run(ids[0]);
            run.Scenario.Steps = Enumerable.Repeat(run.Scenario.Steps[0], PlayScenarioDefinition.MaximumSteps).ToList();
            run.RepeatCount = PlayScenarioDefinition.MaximumRepeats;
            run.Steps = PlayScenarioEngine.CreatePendingSteps(run.Scenario, run.RepeatCount);
            foreach (var step in run.Steps)
                step.Status = "passed";
            string template = File.ReadAllText(Path.Combine(root, store.SaveReport(run)));
            foreach (string id in ids.Skip(1))
                File.WriteAllText(Path.Combine(Reports, id + ".json"), template.Replace(ids[0], id));

            var found = new System.Collections.Generic.List<string>();
            int? offset = 0;
            do
            {
                var args = new JObject { ["offset"] = offset, ["page_size"] = 7 };
                var page = PlayScenarioReportSummary.Page(args, () => store.ListReportSummaries("menu-start"), "job_id");
                Assert.AreEqual(20, (int)page["total"]);
                Assert.That(page.ToString(Formatting.None).Length, Is.LessThan(4096));
                found.AddRange(page["reports"].Select(row => (string)row["job_id"]));
                offset = (int?)page["next_offset"];
            } while (offset.HasValue);
            CollectionAssert.AreEqual(ids, found);
            Assert.AreEqual(run.Steps.Count, store.GetReport(found[12]).Steps.Count);
        }

        [Test]
        public void FirstJobReportPathRemainsNullUntilValidationAndPublicationSucceed()
        {
            var run = Run(Guid.NewGuid().ToString("N"));
            run.RepeatCount = -1;
            Assert.Throws<ArgumentException>(() => store.SaveReport(run));
            Assert.IsNull(run.ReportPath);
            run.RepeatCount = 1;
            string target = Path.Combine(Reports, run.JobId + ".json");
            Directory.CreateDirectory(target);
            Assert.Catch(() => store.SaveReport(run));
            Assert.IsNull(run.ReportPath);
            Assert.IsFalse(File.Exists(target));
            Directory.Delete(target);
            string path = store.SaveReport(run);
            Assert.AreEqual(path, run.ReportPath);
            Assert.AreEqual(path, store.GetReport(run.JobId).ReportPath);
        }

        [Test]
        public void EvictedJobIdRefusesAdmissionAfterTwentyNewerReportsAndRestart()
        {
            string first = Guid.NewGuid().ToString("N");
            string path = Path.Combine(root, store.SaveReport(Run(first)));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-1));
            for (int i = 0; i < 20; i++)
                store.SaveReport(Run(Guid.NewGuid().ToString("N")));

            Assert.IsFalse(File.Exists(path));
            var reopened = new PlayScenarioStore(root);
            Assert.That(Assert.Throws<InvalidOperationException>(() => reopened.FindReportForStart(first)).Message, Does.Contain("job_id was already used"));
            Assert.IsNull(reopened.FindReportForStart(Guid.NewGuid().ToString("N")));
            Assert.AreEqual(20, reopened.ListReports().Count);
        }

        [Test]
        public void FailedRetirementPreservesFullReportAndNextSaveRepairsHistory()
        {
            string first = Guid.NewGuid().ToString("N");
            string firstPath = Path.Combine(root, store.SaveReport(Run(first)));
            File.SetLastWriteTimeUtc(firstPath, DateTime.UtcNow.AddDays(-1));
            for (int i = 0; i < 19; i++)
                store.SaveReport(Run(Guid.NewGuid().ToString("N")));
            string retired = Path.Combine(Reports, "retired.ids");
            File.WriteAllText(retired, "damaged");
            var committed = Run(Guid.NewGuid().ToString("N"));
            Assert.Throws<InvalidDataException>(() => store.SaveReport(committed));
            Assert.IsNotNull(committed.ReportPath);
            Assert.AreEqual(committed.ReportPath, store.GetReport(committed.JobId).ReportPath);
            Assert.AreEqual(first, store.FindReportForStart(first).JobId);
            Assert.Throws<InvalidDataException>(() => store.FindReportForStart(Guid.NewGuid().ToString("N")));

            File.Delete(retired);
            Assert.AreEqual(20, new PlayScenarioStore(root).ListReports().Count);
            new PlayScenarioStore(root).SaveReport(Run(Guid.NewGuid().ToString("N")));
            Assert.AreEqual(20, store.ListReports().Count);
            Assert.Throws<InvalidOperationException>(() => store.FindReportForStart(first));
        }

        [Test]
        public void RetiredJobHistoryForgetsOnlyTheOldestOf256RetiredIds()
        {
            string first = 0.ToString("x32");
            string second = 1.ToString("x32");
            for (int i = 0; i <= PlayScenarioReportHistory.RetiredLimit + 20; i++)
            {
                string id = i.ToString("x32");
                string path = Path.Combine(root, store.SaveReport(Run(id)));
                File.SetLastWriteTimeUtc(path, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(i));
                if (i == PlayScenarioReportHistory.RetiredLimit + 19)
                    Assert.Throws<InvalidOperationException>(() => store.FindReportForStart(first));
            }
            Assert.IsNull(store.FindReportForStart(first));
            Assert.Throws<InvalidOperationException>(() => store.FindReportForStart(second));
            Assert.AreEqual(256 * 32, new FileInfo(Path.Combine(Reports, "retired.ids")).Length);
        }

        [Test]
        public void StoredReportValidationRejectsCoercionUnknownFieldsAndMismatch()
        {
            var run = Run(Guid.NewGuid().ToString("N"));
            store.SaveReport(run);
            string path = Path.Combine(Reports, run.JobId + ".json");
            var value = JObject.FromObject(run);
            value["repeat_count"] = "1";
            File.WriteAllText(path, value.ToString());
            Assert.Throws<ArgumentException>(() => store.GetReport(run.JobId));
            value = JObject.FromObject(run);
            value["surprise"] = true;
            File.WriteAllText(path, value.ToString());
            Assert.Throws<ArgumentException>(() => store.GetReport(run.JobId));
            value = JObject.FromObject(run);
            value["job_id"] = Guid.NewGuid().ToString("N");
            File.WriteAllText(path, value.ToString());
            Assert.Throws<InvalidDataException>(() => store.GetReport(run.JobId));
            run.Logs = Enumerable.Range(0, 51).Select(_ => new PlayScenarioLog()).ToList();
            Assert.Throws<ArgumentException>(() => store.SaveReport(run));
        }

        [Test]
        public void ExactByteLimitReadsAndTrailingContentIsRejected()
        {
            store.Save(Definition());
            string path = Path.Combine(Definitions, "menu-start.json");
            string json = File.ReadAllText(path);
            File.WriteAllText(path, json + new string(' ', 65536 - System.Text.Encoding.UTF8.GetByteCount(json)), new System.Text.UTF8Encoding(false));
            Assert.AreEqual(65536, new FileInfo(path).Length);
            Assert.AreEqual(4, store.Get("menu-start").Steps.Count);
            File.WriteAllText(path, json + " {}");
            Assert.Catch(() => store.Get("menu-start"));
        }

        [Test]
        public void FailedAtomicCommitRemovesItsTemporaryFile()
        {
            store.Save(Definition());
            Directory.CreateDirectory(Path.Combine(Definitions, "blocked.json"));
            Assert.Catch(() => store.Save(Definition("blocked")));
            Assert.AreEqual(0, Directory.GetFiles(Definitions, "*.tmp").Length);
            Assert.AreEqual(4, store.Get("menu-start").Steps.Count);
        }

        [Test]
        public void LinkedDefinitionFileIsRejectedWithoutTouchingItsTarget()
        {
            store.Save(Definition());
            string target = Path.Combine(root, "borrowed.json");
            File.WriteAllText(target, "borrowed");
            string link = Path.Combine(Definitions, "linked.json");
            try
            {
                // Reflection keeps this test compilable on Unity's older .NET profile.
                var create = typeof(File).GetMethod("CreateSymbolicLink", new[] { typeof(string), typeof(string) });
                if (create == null)
                    Assert.Ignore("This runtime does not expose symbolic-link creation.");
                create.Invoke(null, new object[] { link, target });
            }
            catch (Exception error)
            {
                Assert.Ignore("Symbolic-link creation unavailable: " + error.Message);
            }
            try
            {
                Assert.Throws<InvalidOperationException>(() => store.Get("linked"));
                Assert.Throws<InvalidOperationException>(() => store.Save(Definition("linked")));
                Assert.Throws<InvalidOperationException>(() => store.Delete("linked"));
                Assert.AreEqual("borrowed", File.ReadAllText(target));
            }
            finally
            {
                File.Delete(link);
            }
        }

        [Test]
        public void OlderReportsDefaultNewFieldsAndKeepStrictExistingValidation()
        {
            var run = Run(new string('c', 32));
            run.Steps.Add(
                new PlayScenarioStepResult
                {
                    Iteration = 1,
                    StepIndex = 0,
                    Name = "Load menu",
                    Action = "load_scene",
                    Status = "passed",
                }
            );
            store.SaveReport(run);
            var legacy = JObject.FromObject(run);
            foreach (
                string key in new[]
                {
                    "pending_status",
                    "pending_error",
                    "cleanup_deadline_unix_ms",
                    "settle_deadline_unix_ms",
                    "cleanup_error",
                    "unexpected_log_count",
                    "unexpected_log_error",
                    "last_unexpected_log_error",
                    "metrics",
                    "metric_warnings",
                    "metrics_summary",
                    "failure_diagnostics",
                    "runner_resources_released",
                }
            )
                legacy.Remove(key);
            ((JObject)legacy["steps"][0]).Remove("stage");
            ((JObject)legacy["steps"][0]).Remove("stable_since_unix_ms");
            legacy["steps"][0]["detail"] = new string('d', 3000);
            foreach (
                string key in new[]
                {
                    "setup_steps",
                    "cleanup_steps",
                    "cleanup_timeout_seconds",
                    "completion_stable_ms",
                    "log_policy",
                    "metrics",
                    "diagnostics",
                }
            )
                ((JObject)legacy["scenario"]).Remove(key);
            string path = Path.Combine(Reports, run.JobId + ".json");
            File.WriteAllText(path, legacy.ToString());
            var restored = store.GetReport(run.JobId);
            Assert.AreEqual("main", restored.Steps[0].Stage);
            Assert.IsEmpty(restored.Metrics);
            Assert.AreEqual(0, restored.UnexpectedLogCount);
            Assert.IsNull(restored.FailureDiagnostics);
            Assert.IsNull(restored.RunnerResourcesReleased);
            legacy.Remove("repeat_count");
            File.WriteAllText(path, legacy.ToString());
            Assert.Throws<ArgumentException>(() => store.GetReport(run.JobId));
        }

        [Test]
        public void HistoryIsFilteredOrderedDetachedAndTerminalOnly()
        {
            var first = Run(new string('a', 32));
            first.FinishedUnixMs = 400;
            store.SaveReport(first);
            var second = Run(new string('b', 32));
            second.FinishedUnixMs = 600;
            second.Status = "failed";
            store.SaveReport(second);
            var other = Run(new string('c', 32));
            other.Scenario = Definition("other");
            other.FinishedUnixMs = 700;
            store.SaveReport(other);
            var active = Run(new string('d', 32));
            active.Status = "running";
            active.Phase = "starting";
            store.SaveReport(active);
            CollectionAssert.AreEqual(new[] { other.JobId, second.JobId, first.JobId }, store.ListReports().Select(run => run.JobId));
            CollectionAssert.AreEqual(new[] { second.JobId }, store.ListReports("menu-start", 1).Select(run => run.JobId));
            var reports = store.ListReports("menu-start");
            reports[0].Error = "mutated";
            Assert.IsNull(store.GetReport(second.JobId).Error);
            Assert.Throws<ArgumentException>(() => store.ListReports("../bad"));
            Assert.Throws<ArgumentException>(() => store.ListReports(limit: 21));
        }

        [Test]
        public void HistoryReadsABoundedPrefixAndLoadsOnlyReturnedReportBodies()
        {
            var large = Run(new string('a', 32));
            large.Scenario = Definition("route--legacy");
            large.Logs = Enumerable.Range(0, 50).Select(_ => new PlayScenarioLog { StackTrace = new string('s', 2048) }).ToList();
            string path = Path.Combine(root, store.SaveReport(large));
            using (var stream = File.OpenRead(path))
            {
                Assert.Greater(stream.Length, 100 * 1024);
                Assert.AreEqual(large.JobId, PlayScenarioReportSummary.Read(stream, large.JobId).JobId);
                Assert.LessOrEqual(stream.Position, 4096, "History must stop at the compact header even for an unrequested name containing '--'.");
            }
            var newest = Run(new string('b', 32));
            newest.FinishedUnixMs = large.FinishedUnixMs + 1;
            store.SaveReport(newest);
            var invalidDetail = JObject.Parse(File.ReadAllText(path));
            invalidDetail["logs"][0]["type"] = new JObject();
            File.WriteAllText(path, invalidDetail.ToString(Formatting.None));
            var reopened = new PlayScenarioStore(root);
            CollectionAssert.AreEqual(new[] { newest.JobId, large.JobId }, reopened.ListReportSummaries().Select(row => row.JobId));
            Assert.AreEqual(newest.JobId, reopened.ListReports(limit: 1).Single().JobId);
            Assert.Catch(() => reopened.ListReports(large.Scenario.Name), "A selected report still goes through full validation.");
        }

        [Test]
        public void LegacyHistoryProjectsReorderedFieldsAndOptionalDatasetNames()
        {
            var run = Run(new string('c', 32));
            run.RequestedName = "route";
            run.RequestedDataset = "large";
            run.Scenario = Definition("route--large");
            run.FinishedUnixMs = null;
            string path = Path.Combine(root, store.SaveReport(run));
            var oldReport = JObject.FromObject(run);
            var requested = oldReport.Property("requested_name");
            requested.Remove();
            oldReport.Add(requested);
            File.WriteAllText(path, oldReport.ToString(Formatting.None));
            var row = store.ListReportSummaries("route").Single();
            Assert.AreEqual(run.JobId, row.JobId);
            Assert.AreEqual(run.StartedUnixMs, row.SortTime);
            Assert.AreEqual(run.JobId, store.ListReportSummaries("route--large").Single().JobId);

            oldReport.Remove("requested_name");
            oldReport.Remove("requested_dataset");
            File.WriteAllText(path, oldReport.ToString(Formatting.None));
            Assert.IsEmpty(store.ListReportSummaries("route"));
            Assert.AreEqual(run.JobId, store.ListReports("route--large").Single().JobId);
        }

        [TestCase("wrong-route", null, false)]
        [TestCase("wrong-route", null, true)]
        [TestCase("real-route", "other", false)]
        [TestCase(null, "other", true)]
        public void HistoryRejectsRequestedNamesOrDatasetsThatDoNotMatchTheScenario(string requestedName, string dataset, bool legacy)
        {
            var run = Run(new string('e', 32));
            run.Scenario = Definition("real-route");
            string path = Path.Combine(root, store.SaveReport(run));
            var saved = JObject.Parse(File.ReadAllText(path));
            saved["requested_name"] = requestedName;
            saved["requested_dataset"] = dataset;
            if (legacy)
            {
                saved.Remove("requested_name");
                saved.Remove("requested_dataset");
                if (requestedName != null)
                    saved.Add("requested_name", requestedName);
                if (dataset != null)
                    saved.Add("requested_dataset", dataset);
            }
            File.WriteAllText(path, saved.ToString(Formatting.None));
            Assert.Throws<ArgumentException>(() => store.GetReport(run.JobId));
            Assert.Throws<ArgumentException>(() => store.ListReportSummaries(requestedName ?? run.Scenario.Name));
        }

        [Test]
        public void HistoryRequiresTheEndOfALegacyObjectBeforeInferringAbsentLaunchOptions()
        {
            var run = Run(new string('e', 32));
            string path = Path.Combine(root, store.SaveReport(run));
            var legacy = JObject.Parse(File.ReadAllText(path));
            legacy.Remove("requested_name");
            legacy.Remove("requested_dataset");
            string json = legacy.ToString(Formatting.None);
            Assert.IsTrue(json.EndsWith("}"));
            File.WriteAllText(path, json.Substring(0, json.Length - 1) + ",");
            Assert.Catch(() => store.GetReport(run.JobId));
            Assert.Throws<InvalidDataException>(() => store.ListReportSummaries());
        }

        [TestCase("started_unix_ms", "9223372036854775808")]
        [TestCase("started_unix_ms", "-9223372036854775809")]
        [TestCase("finished_unix_ms", "9223372036854775808")]
        [TestCase("finished_unix_ms", "-9223372036854775809")]
        public void HistoryChecksEachTimestampAgainstTheSigned64BitRange(string field, string integer)
        {
            var run = Run(new string('f', 32));
            string path = Path.Combine(root, store.SaveReport(run));
            var saved = JObject.Parse(File.ReadAllText(path));
            saved[field] = JToken.Parse(integer);
            File.WriteAllText(path, saved.ToString(Formatting.None));
            Assert.Throws<ArgumentException>(() => store.GetReport(run.JobId));
            Assert.Throws<ArgumentException>(() => store.ListReportSummaries());
        }

        [Test]
        public void DatasetHistoryMatchesTheSavedNameAndExactMaterializedOrLegacyNames()
        {
            foreach (string dataset in new[] { "small", "large" })
            {
                var run = Run(Guid.NewGuid().ToString("N"));
                run.RequestedName = "route";
                run.RequestedDataset = dataset;
                run.Scenario = Definition("route--" + dataset);
                store.SaveReport(run);
            }
            var legacy = Run(Guid.NewGuid().ToString("N"));
            legacy.Scenario = Definition("route--legacy");
            store.SaveReport(legacy);
            var other = Run(Guid.NewGuid().ToString("N"));
            other.Scenario = Definition("route-extra");
            store.SaveReport(other);

            CollectionAssert.AreEquivalent(new[] { "small", "large" }, store.ListReports("route").Select(run => run.RequestedDataset));
            Assert.AreEqual("small", store.ListReports("route--small").Single().RequestedDataset);
            Assert.AreEqual(legacy.JobId, store.ListReports("route--legacy").Single().JobId);
        }

        [Test]
        public void RetentionRemovesOnlyOwnedScreenshotAndScreenshotBytesAreBounded()
        {
            string oldest = 0.ToString("x32");
            string screenshot = store.SaveFailureScreenshot(oldest, new byte[] { 137, 80, 78, 71 });
            for (int i = 0; i < 25; i++)
            {
                var run = Run(i.ToString("x32"));
                run.FinishedUnixMs = i;
                store.SaveReport(run);
                if (i == 0)
                    File.SetLastWriteTimeUtc(Path.Combine(Reports, oldest + ".json"), DateTime.UtcNow.AddDays(-1));
            }
            Assert.IsFalse(File.Exists(Path.Combine(root, screenshot)));
            string latest = 24.ToString("x32");
            string path = store.SaveFailureScreenshot(latest, new byte[] { 137, 80, 78, 71 });
            Assert.IsTrue(File.Exists(Path.Combine(root, path)));
            Assert.Throws<ArgumentException>(() => store.SaveFailureScreenshot(latest, new byte[5], 4));
            Assert.Throws<ArgumentException>(() => store.SaveFailureScreenshot("../bad", new byte[] { 1 }));
            Assert.AreEqual(4, File.ReadAllBytes(Path.Combine(root, path)).Length);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReopenedStoreRetiresOnlyVerifiedUnpublishedImages(bool replaced)
        {
            string job = Guid.NewGuid().ToString("N");
            string active = Guid.NewGuid().ToString("N");
            var bytes = new byte[] { 1, 2, 3 };
            var step = new PlayScenarioStepResult
            {
                Iteration = 1,
                Stage = "main",
                StepIndex = 0,
                Screenshot = new PlayScenarioScreenshotResult { Name = "menu" },
            };
            string checkpoint = Path.Combine(Reports, store.SaveCheckpointScreenshot(job, step, bytes));
            string failed = Path.Combine(root, store.SaveFailureScreenshot(job, bytes));
            string live = Path.Combine(root, store.SaveFailureScreenshot(active, bytes));
            store.RememberUnpublishedJob(job);
            Assert.IsTrue(File.Exists(failed) && File.Exists(checkpoint));
            if (replaced)
            {
                File.WriteAllBytes(failed, new byte[] { 3, 2, 1 });
                File.WriteAllBytes(checkpoint, new byte[] { 3, 2, 1 });
                Assert.Throws<IOException>(() => store.SaveFailureScreenshot(job, bytes));
            }
            var reopened = new PlayScenarioStore(root);
            for (int i = 0; i < 21; i++)
                reopened.SaveReport(Run(Guid.NewGuid().ToString("N")));
            Assert.AreEqual(replaced, File.Exists(failed));
            Assert.AreEqual(replaced, File.Exists(checkpoint));
            Assert.IsTrue(File.Exists(live));
            Assert.AreEqual(20, reopened.ListReports().Count);
        }

        [Test]
        public void InterruptedCaptureWaitsForANewCoordinatorBeforeReclamation()
        {
            string interrupted = Guid.NewGuid().ToString("N");
            var path = Path.Combine(root, store.SaveFailureScreenshot(interrupted, new byte[] { 1, 2, 3 }));
            var reopened = new PlayScenarioStore(root);
            Assert.Throws<InvalidOperationException>(() => reopened.FindReportForStart(interrupted));
            reopened.SaveReport(Run(Guid.NewGuid().ToString("N")));
            Assert.IsTrue(File.Exists(path));
            reopened.SaveReport(Run(Guid.NewGuid().ToString("N")), deferCleanupError: true, ownsCoordinator: true);
            Assert.IsFalse(File.Exists(path));
            Assert.Throws<InvalidOperationException>(() => reopened.FindReportForStart(interrupted));
        }

        [Test]
        public void LockedUnpublishedImageIsRetriedAndReplacedPublishedImageSurvives()
        {
            var job = Guid.NewGuid().ToString("N");
            string path = Path.Combine(root, store.SaveFailureScreenshot(job, new byte[] { 1 }));
            store.RememberUnpublishedJob(job);
            var published = Run(Guid.NewGuid().ToString("N"));
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                store.SaveReport(published, deferCleanupError: true);
            Assert.IsTrue(File.Exists(path));
            // Age the retired ID out of the bounded replay window without losing cleanup debt.
            File.WriteAllText(
                Path.Combine(Reports, "retired.ids"),
                string.Concat(Enumerable.Range(0, PlayScenarioReportHistory.RetiredLimit).Select(i => i.ToString("x32")))
            );
            string image = Path.Combine(root, store.SaveFailureScreenshot(published.JobId, new byte[] { 1 }));
            File.WriteAllBytes(image, new byte[] { 2 });
            File.SetLastWriteTimeUtc(Path.Combine(root, published.ReportPath), DateTime.UtcNow.AddDays(-1));
            for (int i = 0; i < 20; i++)
                store.SaveReport(Run(Guid.NewGuid().ToString("N")));
            Assert.IsFalse(File.Exists(path));
            CollectionAssert.AreEqual(new byte[] { 2 }, File.ReadAllBytes(image));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void EvictionDeletesOnlyCapturedCheckpointsFromAnOwnedReport(bool tamper)
        {
            PlayScenarioDefinition definition = PlayScenarioDefinition.Parse(
                JObject.Parse(
                    "{'name':'capture','steps':[{'name':'load','action':'load_scene','scene':'Assets/Menu.unity','screenshot':{'name':'menu','width':1,'height':1}}]}"
                )
            );
            var run = PlayScenarioEngine.Create(definition, Guid.NewGuid().ToString("N"), 1, 30, 1000);
            var step = run.Steps[0];
            step.Status = "passed";
            step.Screenshot = new PlayScenarioScreenshotResult
            {
                Name = "menu",
                Status = "captured",
                RequestedWidth = 1,
                RequestedHeight = 1,
                Width = 1,
                Height = 1,
                Sha256 = PlayScenarioReportHistory.Digest(new byte[] { 1 }, 1),
            };
            step.Screenshot.Path = store.SaveCheckpointScreenshot(run.JobId, step, new byte[] { 1 });
            string file = Path.Combine(root, store.SaveReport(run));
            string unrelated = Path.Combine(Reports, run.JobId + "-1-main-0-other.png");
            File.WriteAllText(unrelated, "unrelated");
            if (tamper)
            {
                JObject value = JObject.Parse(File.ReadAllText(file));
                value["steps"][0]["screenshot"]["path"] = Path.GetFileName(unrelated);
                File.WriteAllText(file, value.ToString());
            }
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-1));
            for (int i = 0; i < 20; i++)
                store.SaveReport(Run(Guid.NewGuid().ToString("N")));
            Assert.That(File.Exists(file), Is.False);
            Assert.That(File.Exists(Path.Combine(Reports, step.Screenshot.Path)), Is.EqualTo(tamper));
            Assert.That(File.ReadAllText(unrelated), Is.EqualTo("unrelated"));
        }

        [TestCase(true)]
        [TestCase(false)]
        [Platform("Win")]
        public void LockedScreenshotLeavesItsReportForNextSaveToRetire(bool lockReport)
        {
            var first = Run(Guid.NewGuid().ToString("N"));
            string report = Path.Combine(root, store.SaveReport(first));
            File.SetLastWriteTimeUtc(report, DateTime.UtcNow.AddDays(-1));
            string image = Path.Combine(root, store.SaveFailureScreenshot(first.JobId, new byte[] { 1 }));
            string unrelated = Path.Combine(Reports, first.JobId + "-1-main-0-unrelated.png");
            File.WriteAllText(unrelated, "unrelated");
            for (int i = 0; i < 19; i++)
                store.SaveReport(Run(Guid.NewGuid().ToString("N")));
            using (File.Open(lockReport ? report : image, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.Throws<IOException>(() => store.SaveReport(Run(Guid.NewGuid().ToString("N"))));
                Assert.That(File.Exists(report), Is.True);
                Assert.IsTrue(File.Exists(image));
            }
            var reopened = new PlayScenarioStore(root);
            Assert.AreEqual(20, reopened.ListReports().Count);
            Assert.AreEqual(20, reopened.ListReportSummaries().Count);
            Assert.IsTrue(File.Exists(report));
            new PlayScenarioStore(root).SaveReport(Run(Guid.NewGuid().ToString("N")));
            Assert.That(File.Exists(image) || File.Exists(report), Is.False);
            Assert.That(File.ReadAllText(unrelated), Is.EqualTo("unrelated"));
        }

        [Test]
        public void FinalizationKeepsThePublishedRunAndRetriesLockedCleanup()
        {
            var first = Run(Guid.NewGuid().ToString("N"));
            string prior = Path.Combine(root, store.SaveReport(first));
            File.SetLastWriteTimeUtc(prior, DateTime.UtcNow.AddDays(-1));
            for (int i = 0; i < 19; i++)
                store.SaveReport(Run(Guid.NewGuid().ToString("N")));
            var latest = Run(Guid.NewGuid().ToString("N"));
            using (File.Open(prior, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                store.SaveReport(latest, deferCleanupError: true);
                Assert.Throws<InvalidOperationException>(() => store.SaveReport(first));
            }
            Assert.IsNull(latest.ReportError);
            var fresh = new PlayScenarioStore(root);
            Assert.AreEqual(latest.Status, fresh.GetReport(latest.JobId).Status);
            fresh.SaveReport(Run(Guid.NewGuid().ToString("N")));
            Assert.IsFalse(File.Exists(prior));
        }

        [Test]
        public void AdvancedReportShapeAndDiagnosticPathsRejectUnboundedOrCoercedValues()
        {
            var run = Run(new string('e', 32));
            run.FailureDiagnostics = new PlayScenarioFailureDiagnostics { ScreenshotPath = "../borrowed.png" };
            Assert.Throws<ArgumentException>(() => store.SaveReport(run));
            run.FailureDiagnostics.ScreenshotPath = "Library/MCPForUnity/PlayScenarioRuns/" + run.JobId + ".png";
            run.Metrics.Add(
                new PlayScenarioMetricsSnapshot
                {
                    Iteration = 1,
                    ManagedBytes = 500,
                    ObjectCount = 2,
                }
            );
            run.MetricWarnings.Add("diagnostic only");
            run.RunnerResourcesReleased = true;
            store.SaveReport(run);
            Assert.AreEqual(500, store.GetReport(run.JobId).Metrics[0].ManagedBytes);
            var value = JObject.FromObject(run);
            value["metrics"][0]["managed_bytes"] = "500";
            string path = Path.Combine(Reports, run.JobId + ".json");
            File.WriteAllText(path, value.ToString());
            Assert.Throws<ArgumentException>(() => store.GetReport(run.JobId));
            value = JObject.FromObject(run);
            value["runner_resources_released"] = 1;
            File.WriteAllText(path, value.ToString());
            Assert.Throws<ArgumentException>(() => store.GetReport(run.JobId));
            run.MetricWarnings = Enumerable.Repeat("warning", 17).ToList();
            Assert.Throws<ArgumentException>(() => store.SaveReport(run));
        }

        private static PlayScenarioRun LedgerRun(string jobId)
        {
            PlayScenarioRun run = Run(jobId);
            run.IterationResultsVersion = 1;
            run.IterationResults = new System.Collections.Generic.List<PlayScenarioIterationResult>
            {
                new PlayScenarioIterationResult
                {
                    Iteration = 1,
                    Status = "passed",
                    StartedUnixMs = 100,
                    FinishedUnixMs = 500,
                },
            };
            return run;
        }

        [TestCase(-1, 500)]
        [TestCase(100, -1)]
        [TestCase(100, 99)]
        [TestCase(100, 499)]
        [TestCase(101, 500)]
        public void HistoryUsesTheStoredIterationContractForReportTimeBounds(int started, int finished)
        {
            var run = LedgerRun(new string('d', 32));
            string path = Path.Combine(root, store.SaveReport(run));
            var saved = JObject.Parse(File.ReadAllText(path));
            saved["started_unix_ms"] = started;
            saved["finished_unix_ms"] = finished;
            File.WriteAllText(path, saved.ToString(Formatting.None));
            Assert.Throws<ArgumentException>(() => store.GetReport(run.JobId));
            Assert.Throws<ArgumentException>(() => store.ListReportSummaries());

            foreach (string key in new[] { "iteration_results_version", "iteration_results" })
            {
                var property = saved.Property(key);
                property.Remove();
                saved.Add(property);
            }
            File.WriteAllText(path, saved.ToString(Formatting.None));
            Assert.Throws<ArgumentException>(() => store.ListReportSummaries(), "Older files may place the ledger after the summary fields.");

            saved.Remove("iteration_results_version");
            saved.Remove("iteration_results");
            File.WriteAllText(path, saved.ToString(Formatting.None));
            Assert.AreEqual(finished, store.GetReport(run.JobId).FinishedUnixMs);
            Assert.AreEqual(finished, store.ListReportSummaries().Single().SortTime);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void AppendedIterationRowsAreValidatedAfterReorderingOrMovingTheStorageMarker(bool retainStorageMarker)
        {
            var run = Run(new string('c', 32));
            run.FinishedUnixMs = 499;
            string path = Path.Combine(root, store.SaveReport(run));
            string original = File.ReadAllText(path);
            if (!retainStorageMarker)
            {
                var saved = JObject.Parse(original);
                var repeats = saved.Property("repeat_count");
                repeats.Remove();
                saved.AddFirst(repeats);
                original = saved.ToString(Formatting.None);
                File.WriteAllText(path, original);
            }
            Assert.AreEqual(499, store.ListReportSummaries().Single().SortTime);

            var ledger = JObject.FromObject(LedgerRun(run.JobId));
            string appended = ",\"iteration_results_version\":1,\"iteration_results\":" + ledger["iteration_results"].ToString(Formatting.None) + "}";
            File.WriteAllText(path, original.Substring(0, original.Length - 1) + appended);
            Assert.Throws<ArgumentException>(() => store.GetReport(run.JobId));
            Assert.Throws<ArgumentException>(() => store.ListReportSummaries());
        }

        [TestCase(false)]
        [TestCase(true)]
        public void HistoryStorageLayoutPreservesOriginalJsonKeysAndValues(bool withIterations)
        {
            string id = new string('e', 32);
            var run = withIterations ? LedgerRun(id) : Run(id);
            string path = Path.Combine(root, store.SaveReport(run));
            var stored = JObject.Parse(File.ReadAllText(path));
            var expected = JObject.FromObject(run);
            Assert.IsTrue(JToken.DeepEquals(expected, stored));
            Assert.IsTrue(JToken.DeepEquals(expected, JObject.FromObject(store.GetReport(id))));
            Assert.IsTrue(JToken.DeepEquals(expected, JObject.FromObject(store.ListReports().Single())));
        }

        [Test]
        public void LargestValidIterationLedgerFitsInTheHistoryPrefix()
        {
            var run = LedgerRun(new string('d', 32));
            run.RepeatCount = PlayScenarioDefinition.MaximumRepeats;
            run.IterationResults = Enumerable
                .Range(1, run.RepeatCount)
                .Select(iteration => new PlayScenarioIterationResult
                {
                    Iteration = iteration,
                    Status = "passed",
                    StartedUnixMs = long.MaxValue,
                    FinishedUnixMs = long.MaxValue,
                })
                .ToList();
            run.FinishedUnixMs = long.MaxValue;
            run.Logs = Enumerable.Range(0, 50).Select(_ => new PlayScenarioLog { StackTrace = new string('s', 2048) }).ToList();
            string path = Path.Combine(root, store.SaveReport(run));
            using (var stream = File.OpenRead(path))
            {
                Assert.AreEqual(long.MaxValue, PlayScenarioReportSummary.Read(stream, run.JobId).SortTime);
                Assert.LessOrEqual(stream.Position, 16 * 1024);
                Assert.Greater(stream.Length, 100 * 1024);
            }
            var oversized = JObject.Parse(File.ReadAllText(path));
            var rows = (JArray)oversized["iteration_results"];
            rows.Add(rows[0].DeepClone());
            File.WriteAllText(path, oversized.ToString(Formatting.None));
            using (var stream = File.OpenRead(path))
            {
                Assert.Throws<ArgumentException>(() => PlayScenarioReportSummary.Read(stream, run.JobId));
                Assert.LessOrEqual(stream.Position, 16 * 1024);
            }
        }

        [Test]
        public void LegacyReportWithoutEitherLedgerFieldSavesLoadsAndListsWithoutInventedRows()
        {
            PlayScenarioRun run = Run(new string('1', 32));
            store.SaveReport(run);
            JObject saved = JObject.Parse(File.ReadAllText(Path.Combine(Reports, run.JobId + ".json")));
            Assert.IsNull(saved.Property("iteration_results_version"));
            Assert.IsNull(saved.Property("iteration_results"));
            PlayScenarioRun restored = store.GetReport(run.JobId);
            Assert.IsNull(restored.IterationResultsVersion);
            Assert.IsNull(restored.IterationResults);
            Assert.AreEqual(run.JobId, store.ListReports().Single().JobId);
            store.SaveReport(restored);
            Assert.IsNull(JObject.Parse(File.ReadAllText(Path.Combine(Reports, run.JobId + ".json"))).Property("iteration_results"));
        }

        [Test]
        public void VersionOneLedgerRoundTripsAndKeepsDetachedScalarRows()
        {
            PlayScenarioRun run = LedgerRun(new string('2', 32));
            store.SaveReport(run);
            PlayScenarioRun restored = store.GetReport(run.JobId);
            Assert.AreEqual(1, restored.IterationResultsVersion);
            Assert.AreEqual("passed", restored.IterationResults.Single().Status);
            Assert.AreEqual(100, restored.IterationResults[0].StartedUnixMs);
            Assert.AreEqual(500, restored.IterationResults[0].FinishedUnixMs);
            restored.IterationResults[0].Status = "failed";
            Assert.AreEqual("passed", store.GetReport(run.JobId).IterationResults[0].Status);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LiveLedgerAllowsPendingAndRunningCheckpoints(bool started)
        {
            PlayScenarioRun run = PlayScenarioEngine.Create(Definition(), new string('3', 32), 2, 30, 1000);
            if (started)
            {
                run.IterationResults[0].Status = "running";
                run.IterationResults[0].StartedUnixMs = 1250;
            }
            store.SaveReport(run);
            PlayScenarioRun restored = store.GetReport(run.JobId);
            CollectionAssert.AreEqual(new[] { started ? "running" : "pending", "pending" }, restored.IterationResults.Select(result => result.Status));
            Assert.IsEmpty(store.ListReports());
        }

        [Test]
        public void FailedLedgerAcceptsActualAttemptThenUntouchedSkippedRows()
        {
            PlayScenarioRun run = LedgerRun(new string('4', 32));
            run.RepeatCount = 3;
            run.Status = "failed";
            run.IterationResults.Add(
                new PlayScenarioIterationResult
                {
                    Iteration = 2,
                    Status = "failed",
                    StartedUnixMs = 500,
                    FinishedUnixMs = 500,
                }
            );
            run.IterationResults.Add(new PlayScenarioIterationResult { Iteration = 3, Status = "skipped" });
            store.SaveReport(run);
            CollectionAssert.AreEqual(new[] { "passed", "failed", "skipped" }, store.GetReport(run.JobId).IterationResults.Select(result => result.Status));
        }

        [TestCase("missing_version")]
        [TestCase("missing_results")]
        [TestCase("null_version")]
        [TestCase("null_results")]
        [TestCase("wrong_version")]
        [TestCase("string_version")]
        [TestCase("oversized_results")]
        [TestCase("wrong_count")]
        [TestCase("wrong_iteration")]
        [TestCase("unknown_status")]
        [TestCase("string_timestamp")]
        [TestCase("unknown_row_field")]
        [TestCase("missing_row_field")]
        [TestCase("passed_without_start")]
        [TestCase("finish_before_start")]
        [TestCase("finish_after_report")]
        [TestCase("terminal_pending")]
        [TestCase("succeeded_failed")]
        public void StoredLedgerRejectsPartialMalformedOrInconsistentResults(string mutation)
        {
            PlayScenarioRun run = LedgerRun(new string('5', 32));
            store.SaveReport(run);
            JObject value = JObject.FromObject(run);
            var results = (JArray)value["iteration_results"];
            var row = (JObject)results[0];
            switch (mutation)
            {
                case "missing_version":
                    value.Remove("iteration_results_version");
                    break;
                case "missing_results":
                    value.Remove("iteration_results");
                    break;
                case "null_version":
                    value["iteration_results_version"] = null;
                    break;
                case "null_results":
                    value["iteration_results"] = null;
                    break;
                case "wrong_version":
                    value["iteration_results_version"] = 2;
                    break;
                case "string_version":
                    value["iteration_results_version"] = "1";
                    break;
                case "oversized_results":
                    for (int index = 0; index < 10; index++)
                        results.Add(row.DeepClone());
                    break;
                case "wrong_count":
                    results.Clear();
                    break;
                case "wrong_iteration":
                    row["iteration"] = 2;
                    break;
                case "unknown_status":
                    row["status"] = "succeeded";
                    break;
                case "string_timestamp":
                    row["started_unix_ms"] = "100";
                    break;
                case "unknown_row_field":
                    row["unexpected"] = true;
                    break;
                case "missing_row_field":
                    row.Remove("finished_unix_ms");
                    break;
                case "passed_without_start":
                    row["started_unix_ms"] = null;
                    break;
                case "finish_before_start":
                    row["finished_unix_ms"] = 99;
                    break;
                case "finish_after_report":
                    row["finished_unix_ms"] = 501;
                    break;
                case "terminal_pending":
                    row["status"] = "pending";
                    row["started_unix_ms"] = null;
                    row["finished_unix_ms"] = null;
                    break;
                case "succeeded_failed":
                    row["status"] = "failed";
                    break;
                default:
                    Assert.Fail("Unknown mutation.");
                    break;
            }
            File.WriteAllText(Path.Combine(Reports, run.JobId + ".json"), value.ToString());
            Assert.Throws<ArgumentException>(() => store.GetReport(run.JobId));
            Assert.Throws<ArgumentException>(() => store.ListReportSummaries());
        }
    }
}

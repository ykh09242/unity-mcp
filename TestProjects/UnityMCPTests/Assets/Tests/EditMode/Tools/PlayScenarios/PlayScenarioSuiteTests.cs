using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services.PlayScenarios;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Runtime.PlayScenarios;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;

namespace MCPForUnityTests.EditMode.Tools.PlayScenarios
{
    public class PlayScenarioSuiteTests
    {
        private string root;
        private PlayScenarioStore scenarios;
        private PlayScenarioSuiteStore suites;

        [SetUp]
        public void SetUp()
        {
            root = Path.Combine(Path.GetTempPath(), "MCPForUnitySuiteTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            scenarios = new PlayScenarioStore(root);
            suites = new PlayScenarioSuiteStore(root);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }

        [Test]
        public void SelectionKeepsExplicitOrderThenOrdinalTagMatchesAndFreezesAdmissionValues()
        {
            foreach (string name in new[] { "zulu", "alpha", "beta", "untagged" })
            {
                PlayScenarioDefinition definition = Definition(name);
                if (name != "untagged")
                    definition.Tags.Add("smoke");
                scenarios.Save(definition);
            }
            var suite = new PlayScenarioSuiteDefinition
            {
                Name = "ordered",
                Scenarios = new List<string> { "zulu", "beta" },
                Tags = new List<string> { "smoke" },
            };
            IReadOnlyList<PlayScenarioDefinition> selected = suite.Resolve(scenarios);
            Assert.That(selected.Select(item => item.Name), Is.EqualTo(new[] { "zulu", "beta", "alpha" }));
            PlayScenarioSuiteState state = PlayScenarioSuiteRunner.Create(suite, selected, 1, 30, "caller-label", 1000);
            string admittedHash = state.Report.Scenarios[0].DefinitionHash;
            selected[0].Steps[0].Scene = "Assets/Changed.unity";
            scenarios.Delete("beta");
            Assert.That(state.Definitions[0].Steps[0].Scene, Is.EqualTo("Assets/Menu.unity"));
            Assert.That(state.Definitions[1].Name, Is.EqualTo("beta"));
            Assert.That(state.Report.SourceRevision, Is.EqualTo("caller-label"));
            Assert.That(state.Report.Scenarios[0].DefinitionHash, Is.EqualTo(admittedHash));
            Assert.That(admittedHash, Is.EqualTo(PlayScenarioReproduction.Hash(state.Definitions[0])));
        }

        [Test]
        public void ParameterizedDefaultSuiteRunsItsFrozenValuesAndReopensSuccessfulChildAndSuiteReports()
        {
            var template = ParameterizedDefinition();
            scenarios.Save(template);
            var suite = PlayScenarioSuiteDefinition.Parse(new JObject { ["name"] = "suite", ["scenarios"] = new JArray(template.Name) });
            var state = PlayScenarioSuiteRunner.Create(suite, suite.Resolve(scenarios), 1, 30, null, 1000);
            string expectedHash = PlayScenarioReproduction.Hash(PlayScenarioParameters.Materialize(template));
            template.Parameters["limit"]["default"] = 12;
            scenarios.Save(template);
            var host = new DefaultCaseHost();
            var runner = new PlayScenarioSuiteRunner(
                state,
                (definition, repeats, timeout, id, revision) =>
                {
                    var engine = new PlayScenarioEngine(PlayScenarioEngine.Create(definition, id, repeats, timeout, 1001), host);
                    engine.EnteredPlayMode();
                    for (long now = 1001; now < 2000 && engine.Running; now += 250)
                        engine.Tick(now, true);
                    engine.Release();
                    scenarios.SaveReport(engine.State);
                    return JObject.FromObject(engine.State);
                },
                id => JObject.FromObject(scenarios.GetReport(id)),
                null,
                () => { },
                () => false
            );
            runner.Tick(1001, true);
            runner.Tick(2000, true);
            Assert.That(host.ObservedTimeout, Is.EqualTo(9));
            suites.SaveReport(state.Report);
            var reopened = suites.GetReport(state.Report.SuiteId);
            var child = reopened.Scenarios.Single();
            Assert.That(reopened.Status, Is.EqualTo("succeeded"));
            Assert.That(child.DefinitionHash, Is.EqualTo(expectedHash));
            Assert.That((string)child.Report["reproduction"]["definition_hash"], Is.EqualTo(expectedHash));
            Assert.That(scenarios.GetReport(child.JobId).Scenario.Parameters, Is.Null);

            // An older checkpoint may already have embedded the effective child while its queue still contains the admitted template.
            var legacy = JObject.FromObject(state);
            template.Parameters["limit"]["default"] = 9;
            legacy["definitions"][0] = JObject.FromObject(template);
            legacy["report"]["scenarios"][0]["definition_hash"] = PlayScenarioReproduction.Hash(template);
            JObject corrupt = (JObject)legacy.DeepClone();
            corrupt["definitions"][0]["parameters"]["limit"]["default"] = 11;
            Assert.Throws<InvalidDataException>(() => PlayScenarioSuiteService.ReadFrozenDefinitions(corrupt));
            var migrated = PlayScenarioSuiteService.ReadFrozenDefinitions(legacy);
            Assert.That(PlayScenarioReproduction.Hash(migrated.Single()), Is.EqualTo(expectedHash));
            PlayScenarioSuiteStore.ValidateReport((JObject)legacy["report"]);
        }

        private static PlayScenarioDefinition ParameterizedDefinition()
        {
            JObject definition = JObject.FromObject(Definition("default-case"));
            definition["parameters"] = JObject.Parse("{'limit':{'type':'integer','default':9}}");
            definition["parameter_bindings"] = JArray.Parse("[{'parameter':'limit','path':'/steps/0/timeout_seconds'}]");
            return PlayScenarioDefinition.Parse(definition);
        }

        private sealed class DefaultCaseHost : IPlayScenarioHost
        {
            internal int ObservedTimeout;
            internal string Detail = "ready";

            public PlayScenarioObservation Evaluate(PlayScenarioStep step, bool first)
            {
                ObservedTimeout = step.TimeoutSeconds;
                return new PlayScenarioObservation(true, Detail);
            }

            public void Release() { }
        }

        [TestCase("nulls")]
        [TestCase("defaults")]
        [TestCase("types")]
        [TestCase("references")]
        [TestCase("auto")]
        [Parallelizable(ParallelScope.None)]
        public void FrozenPlayerAndSuiteDataIgnoreProjectJsonSettings(string setting)
        {
            var previous = JsonConvert.DefaultSettings;
            try
            {
                JsonConvert.DefaultSettings = null;
                var definition = Definition("frozen");
                scenarios.Save(definition);
                string hash = PlayScenarioReproduction.Hash(definition);
                string baseline = PlayScenarioPlayerBundle.Create(definition, "2022.3", "1.0", new string('a', 32)).ToString(Formatting.None);
                JsonConvert.DefaultSettings = () =>
                    setting switch
                    {
                        "nulls" => new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore },
                        "defaults" => new JsonSerializerSettings { DefaultValueHandling = DefaultValueHandling.Ignore },
                        "types" => new JsonSerializerSettings { TypeNameHandling = TypeNameHandling.All },
                        "references" => new JsonSerializerSettings { PreserveReferencesHandling = PreserveReferencesHandling.Objects },
                        _ => new JsonSerializerSettings { TypeNameHandling = TypeNameHandling.Auto },
                    };
                Assert.AreEqual(hash, PlayScenarioReproduction.Hash(definition));
                Assert.AreEqual(hash, PlayScenarioPlayerBundle.Parse(baseline).DefinitionHash);
                Assert.AreEqual(baseline, PlayScenarioPlayerBundle.Create(definition, "2022.3", "1.0", new string('a', 32)).ToString(Formatting.None));
                var suite = PlayScenarioSuiteDefinition.Parse(new JObject { ["name"] = "test", ["scenarios"] = new JArray(definition.Name) });
                suites.Save(suite);
                var state = PlayScenarioSuiteRunner.Create(suite, suite.Resolve(scenarios), 1, 30, null, 1000);
                suites.SaveReport(state.Report);
                Assert.AreEqual(hash, new PlayScenarioSuiteStore(root).GetReport(state.Report.SuiteId).Scenarios.Single().DefinitionHash);
                var metrics = new PlayScenarioPlayerSoakMetrics(new PlayScenarioMetricsOptions { Enabled = true, WarmupIterations = 0 });
                var run = new PlayScenarioRun();
                run.Metrics.Add(new PlayScenarioMetricsSnapshot { ManagedBytes = 25 });
                metrics.Observe(metrics.Boundary(run, 1), 1);
                Assert.AreEqual(1, (int)metrics.Snapshot()["usable_samples"]);
            }
            finally
            {
                JsonConvert.DefaultSettings = previous;
            }
        }

        [Test]
        public void SubstantialSuiteKeepsEverySelectedChildThroughSavedAdmission()
        {
            var names = Enumerable.Range(0, 64).Select(i => "scenario-" + i.ToString("D2")).ToList();
            foreach (string name in names)
                scenarios.Save(Definition(name));
            var suite = PlayScenarioSuiteDefinition.Parse(new JObject { ["name"] = "large", ["scenarios"] = new JArray(names) });
            var selected = suite.Resolve(scenarios);
            Assert.AreEqual(64, selected.Count);
            var state = PlayScenarioSuiteRunner.Create(suite, selected, 100, 86400, "large-build", 1000);
            suites.Save(suite);
            suites.SaveReport(state.Report);
            var restored = suites.GetReport(state.Report.SuiteId);
            Assert.AreEqual(64, restored.Scenarios.Count);
            Assert.AreEqual(names.Last(), restored.Scenarios.Last().Name);
            Assert.AreEqual(100, restored.RepeatCount);
        }

        [TestCase("{'name':'suite','scenarios':['a','a']}")]
        [TestCase("{'name':'suite','tags':['smoke','smoke']}")]
        [TestCase("{'name':'suite','scenarios':[],'tags':[]}")]
        [TestCase("{'name':'suite','scenarios':['a'],'schema_version':2}")]
        [TestCase("{'name':'suite','scenarios':['a'],'failure_policy':'retry'}")]
        [TestCase("{'name':'suite','scenarios':['a'],'timeout_seconds':5}")]
        [TestCase("{'name':'suite','scenarios':[null]}")]
        public void DefinitionRejectsInvalidSelectorsAndUnownedFields(string input) =>
            Assert.Throws<ArgumentException>(() => PlayScenarioSuiteDefinition.Parse(JObject.Parse(input)));

        [Test]
        public void EmptyAndExcessiveResolvedSelectionsFailBeforeExecution()
        {
            var suite = new PlayScenarioSuiteDefinition
            {
                Name = "suite",
                Tags = new List<string> { "smoke" },
            };
            Assert.Throws<ArgumentException>(() => suite.Resolve(scenarios));
            for (int i = 0; i < 65; i++)
            {
                PlayScenarioDefinition definition = Definition("scenario-" + i);
                definition.Tags.Add("smoke");
                scenarios.Save(definition);
            }
            Assert.Throws<ArgumentException>(() => suite.Resolve(scenarios));
        }

        [Test]
        public void SavedSuitesRoundTripAndRejectTamperedNamesAndTrailingJson()
        {
            suites.Save(Suite("stop"));
            Assert.That(suites.List(), Is.EqualTo(new[] { "suite" }));
            Assert.That(suites.Get("suite").Scenarios, Is.EqualTo(new[] { "first", "second" }));
            string path = Path.Combine(root, "ProjectSettings/MCPForUnity/PlayScenarioSuites/suite.json");
            File.WriteAllText(path, "{'name':'other','scenarios':['first']}");
            Assert.Throws<InvalidDataException>(() => suites.Get("suite"));
            File.WriteAllText(path, "{'name':'suite','scenarios':['first']} {}");
            Assert.That(() => suites.Get("suite"), Throws.Exception);
            Assert.Throws<ArgumentException>(() => suites.Get("../outside"));
        }

        [TestCase("stop", "skipped", 1)]
        [TestCase("continue", "succeeded", 2)]
        public void FailurePolicyPreservesFirstFailureAndWaitsForFinalizedChild(string policy, string secondStatus, int launches)
        {
            var harness = new Harness(Suite(policy));
            harness.Runner.Tick(1001, true);
            Assert.That(harness.Starts, Is.EqualTo(1));
            harness.Snapshot = new JObject
            {
                ["status"] = "running",
                ["phase"] = "finalizing",
                ["pending_status"] = "failed",
                ["runner_resources_released"] = false,
            };
            harness.Runner.Tick(1002, true);
            Assert.That(harness.Starts, Is.EqualTo(1));
            Assert.That(harness.Runner.State.Cursor, Is.Zero);
            harness.Complete("failed", "first failure");
            harness.Runner.Tick(1003, true);
            harness.Runner.Tick(1004, true);
            if (policy == "continue")
            {
                harness.Complete("succeeded", null);
                harness.Runner.Tick(1005, true);
            }
            Assert.That(harness.Starts, Is.EqualTo(launches));
            Assert.That(harness.Runner.State.Report.Status, Is.EqualTo("failed"));
            Assert.That(harness.Runner.State.Report.Error, Is.EqualTo("first failure"));
            Assert.That(harness.Runner.State.Report.Scenarios[1].Status, Is.EqualTo(secondStatus));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void TerminalUnreleasedChildStopsSuiteAfterDeadlineAndRetainsEvidence(bool busy)
        {
            var harness = new Harness(Suite("continue"));
            harness.Busy = busy;
            harness.Runner.Tick(1001, true);
            harness.Complete("failed", "child failed");
            harness.Snapshot["runner_resources_released"] = false;
            harness.Snapshot["report_error"] = "Host release failed";
            harness.Runner.Tick(1002, true);
            long deadline = harness.Runner.State.FinalizationDeadlineUnixMs.Value;
            harness.Runner.Tick(deadline - 1, true);
            Assert.That(harness.Runner.Running, Is.True);
            harness.Runner.Tick(deadline, true);
            Assert.That(harness.Runner.State.Report.Status, Is.EqualTo("failed"));
            Assert.That(harness.Runner.State.Report.Scenarios[0].Report.Value<bool>("runner_resources_released"), Is.False);
            Assert.That((string)harness.Runner.State.Report.Scenarios[0].Report["report_error"], Is.EqualTo("Host release failed"));
            Assert.That(harness.Runner.State.Report.Scenarios[1].Status, Is.EqualTo("skipped"));
            Assert.That(harness.Starts, Is.EqualTo(1));
            suites.SaveReport(harness.Runner.State.Report);
            Assert.That(suites.GetReport(harness.Runner.State.Report.SuiteId).Scenarios[0].Report.Value<bool>("runner_resources_released"), Is.False);
        }

        [Test]
        public void TerminalReleaseDelayCanRecoverWithoutStoppingQueue()
        {
            var harness = new Harness(Suite("continue"));
            harness.Runner.Tick(1001, true);
            harness.Complete("succeeded", null);
            harness.Snapshot["runner_resources_released"] = false;
            harness.Runner.Tick(1002, true);
            Assert.That(harness.Runner.Running, Is.True);
            harness.Snapshot["runner_resources_released"] = true;
            harness.Runner.Tick(1003, true);
            harness.Runner.Tick(1004, true);
            Assert.That(harness.Starts, Is.EqualTo(2));
            Assert.That(harness.Runner.State.RequestedStatus, Is.Null);
        }

        [Test]
        public void RunningChildRemainsProtectedBeyondFinalizationDeadline()
        {
            var harness = new Harness(Suite("continue"));
            harness.Runner.Tick(1001, true);
            harness.Runner.RequestStop("cancelled", "requested stop", 1002);
            harness.Runner.Tick(harness.Runner.State.FinalizationDeadlineUnixMs.Value + 1, true);
            Assert.That(harness.Runner.Running, Is.True);
            Assert.That(harness.Starts, Is.EqualTo(1));
        }

        [TestCase("cancelled")]
        [TestCase("timed_out")]
        public void CancellationAndTimeoutWaitThroughChildCleanupAndCancelOnlyOnce(string reason)
        {
            var harness = new Harness(Suite("continue"));
            harness.Runner.Tick(1001, true);
            harness.Runner.RequestStop(reason, "requested stop", 1002);
            harness.Runner.Tick(1003, true);
            harness.Runner.Tick(1004, true);
            Assert.That(harness.Cancels, Is.EqualTo(1));
            Assert.That(harness.Runner.Running, Is.True);
            Assert.That(harness.Starts, Is.EqualTo(1));
            harness.Complete("cancelled", "child cancelled");
            harness.Runner.Tick(1005, true);
            Assert.That(harness.Runner.State.Report.Status, Is.EqualTo(reason));
            Assert.That(harness.Runner.State.Report.Scenarios[1].Status, Is.EqualTo("skipped"));
            Assert.That(harness.Runner.State.Report.Scenarios[0].Report, Is.Not.Null);
        }

        [Test]
        public void ConfirmedUnattemptedCancellationRetriesAfterRestoreAndRecordsAcceptance()
        {
            var harness = new Harness(Suite("continue"));
            harness.Runner.Tick(1001, true);
            harness.Runner.RequestStop("cancelled", "requested stop", 1002);
            harness.CancelAction = () => throw new PlayScenarioCancellationNotAttemptedException("child unavailable");
            harness.Runner.Tick(1003, true);
            Assert.That(harness.Runner.State.CancelAttemptState, Is.EqualTo("not_attempted"));
            PlayScenarioSuiteState restored = JsonConvert.DeserializeObject<PlayScenarioSuiteState>(JsonConvert.SerializeObject(harness.Runner.State));
            int attempts = 0;
            var runner = new PlayScenarioSuiteRunner(
                restored,
                (definition, repeat, timeout, id, revision) => throw new AssertionException("Unexpected admission"),
                id => new JObject { ["status"] = "running" },
                id =>
                {
                    attempts++;
                    return new JObject { ["status"] = "running", ["pending_status"] = "cancelled" };
                },
                () => { },
                () => true
            );
            runner.Tick(1004, true);
            runner.Tick(1005, true);
            Assert.That(attempts, Is.EqualTo(1));
            Assert.That(restored.CancelAttempts, Is.EqualTo(2));
            Assert.That(restored.CancelAttemptState, Is.EqualTo("accepted"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void UnknownOrInterruptedCancellationIsNotReplayedAfterRestore(bool interrupted)
        {
            var harness = new Harness(Suite("continue"));
            harness.Runner.Tick(1001, true);
            harness.Runner.RequestStop("cancelled", "requested stop", 1002);
            harness.CancelAction = () => throw new InvalidOperationException("unknown effect");
            harness.Runner.Tick(1003, true);
            if (interrupted)
                harness.Runner.State.CancelAttemptState = "attempted";
            PlayScenarioSuiteState restored = JsonConvert.DeserializeObject<PlayScenarioSuiteState>(JsonConvert.SerializeObject(harness.Runner.State));
            int attempts = 0;
            var runner = new PlayScenarioSuiteRunner(
                restored,
                (definition, repeat, timeout, id, revision) => null,
                id => harness.Snapshot,
                id =>
                {
                    attempts++;
                    return null;
                },
                () => { },
                () => true
            );
            runner.Tick(1004, true);
            runner.Tick(1005, true);
            Assert.That(attempts, Is.Zero);
            Assert.That(restored.CancelAttemptState, Is.EqualTo(interrupted ? "interrupted" : "unknown"));
            Assert.That(restored.Report.Status, Is.EqualTo("running"));
        }

        [Test]
        public void ConfirmedUnattemptedCancellationRetriesAreBounded()
        {
            var harness = new Harness(Suite("continue"));
            harness.Runner.Tick(1001, true);
            harness.Runner.RequestStop("cancelled", "requested stop", 1002);
            harness.CancelAction = () => throw new PlayScenarioCancellationNotAttemptedException("unavailable");
            for (int i = 0; i < 5; i++)
                harness.Runner.Tick(1003 + i, true);
            Assert.That(harness.Cancels, Is.EqualTo(3));
            Assert.That(harness.Runner.State.CancelAttemptState, Is.EqualTo("not_attempted"));
            Assert.That(harness.Runner.Running, Is.True);
        }

        [TestCase("cancelled", 1)]
        [TestCase("cancelled", 50)]
        [TestCase("timed_out", 1)]
        [TestCase("timed_out", 50)]
        public void SynchronousChildCancellationCannotFinishAfterThePersistedSuite(string outcome, int clockAdvance)
        {
            var harness = new Harness(Suite("continue"));
            harness.Runner.Tick(1001, true);
            long sampledNow = outcome == "timed_out" ? harness.Runner.State.DeadlineUnixMs : 1003;
            harness.SynchronousCancelFinishedUnixMs = sampledNow + clockAdvance;
            if (outcome == "cancelled")
                harness.Runner.RequestStop(outcome, "requested stop", sampledNow);
            harness.Runner.Tick(sampledNow, true);
            Assert.That(harness.Cancels, Is.EqualTo(1));
            Assert.That(harness.Starts, Is.EqualTo(1));
            Assert.That(harness.Runner.State.Report.Status, Is.EqualTo(outcome));
            Assert.That(harness.Runner.State.Report.Scenarios[1].Status, Is.EqualTo("skipped"));
            long childFinished = (long)harness.Runner.State.Report.Scenarios[0].Report["finished_unix_ms"];
            Assert.That(childFinished, Is.EqualTo(sampledNow + clockAdvance));
            Assert.That(harness.Runner.State.Report.FinishedUnixMs, Is.EqualTo(childFinished));
            suites.SaveReport(harness.Runner.State.Report);
            Assert.That(suites.GetReport(harness.Runner.State.Report.SuiteId).FinishedUnixMs, Is.EqualTo(childFinished));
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
        public void EngineFailuresDoNotInterruptContinueSuites(string code)
        {
            var harness = new Harness(Suite("continue"));
            harness.Runner.Tick(1001, true);
            harness.Complete("failed", "original failure");
            harness.Snapshot["failure"] = JObject.FromObject(
                new PlayScenarioFailure { Code = code, Stage = code == "play_start_timeout" ? "starting" : "main" }
            );
            var run = harness.Snapshot.ToObject<PlayScenarioRun>();
            var image = scenarios.SaveFailureScreenshot(run.JobId, new byte[] { 1, 2, 3 });
            run.FailureDiagnostics = new PlayScenarioFailureDiagnostics { ScreenshotPath = image };
            scenarios.SaveReport(run);
            harness.Snapshot = JObject.FromObject(run);
            harness.Runner.Tick(1002, true);
            harness.Runner.Tick(1003, true);
            Assert.AreEqual(2, harness.Starts);
            harness.Complete("succeeded", null, 1004);
            harness.Runner.Tick(1005, true);
            var report = harness.Runner.State.Report;
            suites.SaveReport(report);
            var saved = new PlayScenarioStore(root).Suites.GetReport(report.SuiteId);
            Assert.AreEqual("failed", saved.Status);
            var child = saved.Scenarios[0].Report.ToObject<PlayScenarioRun>();
            Assert.AreEqual(code, child.Failure.Code);
            Assert.AreEqual(image, child.FailureDiagnostics.ScreenshotPath);
            Assert.AreEqual("succeeded", saved.Scenarios[1].Status);
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(root, image)));
        }

        [Test]
        public void LaterCancellationCannotMaskAnEarlierContinuedFailure()
        {
            var harness = new Harness(Suite("continue"));
            harness.Runner.Tick(1001, true);
            harness.Complete("failed", "original failure");
            harness.Runner.Tick(1002, true);
            harness.Runner.Tick(1003, true);
            harness.Runner.RequestStop("cancelled", "later cancellation", 1004);
            harness.Complete("cancelled", "child cancelled");
            harness.Runner.Tick(1005, true);
            Assert.That(harness.Runner.State.Report.Status, Is.EqualTo("failed"));
            Assert.That(harness.Runner.State.Report.Error, Is.EqualTo("original failure"));
        }

        [Test]
        public void TotalDeadlineStopsQueueBeforeAnyNewChild()
        {
            var harness = new Harness(Suite("continue"));
            harness.Runner.Tick(harness.Runner.State.DeadlineUnixMs, true);
            Assert.That(harness.Starts, Is.Zero);
            Assert.That(harness.Runner.State.Report.Status, Is.EqualTo("timed_out"));
            Assert.That(harness.Runner.State.Report.Scenarios.All(child => child.Status == "skipped"), Is.True);
        }

        [TestCase(31000, 0)]
        [TestCase(31001, 0)]
        [TestCase(29001, 2)]
        public void ReservationCheckpointConsumesSuiteBudget(long afterWrite, int expectedTimeout)
        {
            var harness = new Harness(Suite("continue"));
            harness.Runner.Tick(1001, true, () =>
            {
                Assert.That(harness.Checkpoints, Is.GreaterThan(0));
                return afterWrite;
            });
            Assert.That(harness.StartTimeout, Is.EqualTo(expectedTimeout));
            Assert.That(harness.Starts, Is.EqualTo(expectedTimeout == 0 ? 0 : 1));
            Assert.That(harness.Cancels, Is.Zero);
            if (expectedTimeout == 0)
            {
                var report = harness.Runner.State.Report;
                Assert.That(report.Status, Is.EqualTo("timed_out"));
                Assert.That(report.FinishedUnixMs, Is.EqualTo(afterWrite));
                Assert.That(report.Scenarios.All(child => child.Status == "skipped"), Is.True);
                harness.Runner.Tick(afterWrite + 1, true);
                Assert.That(harness.Starts, Is.Zero);
            }
        }

        [Test]
        public void RestoreOfRunningReservationObservesChildWithoutReplayingStart()
        {
            var harness = new Harness(Suite("continue"));
            harness.Runner.Tick(1001, true);
            string checkpoint = JsonConvert.SerializeObject(harness.Runner.State);
            PlayScenarioSuiteState restored = JsonConvert.DeserializeObject<PlayScenarioSuiteState>(checkpoint);
            int replayed = 0;
            var runner = new PlayScenarioSuiteRunner(
                restored,
                (definition, repeat, timeout, id, revision) =>
                {
                    replayed++;
                    return null;
                },
                id => harness.Snapshot,
                id => harness.Snapshot,
                () => { },
                () => false
            );
            runner.Tick(1002, true);
            Assert.That(replayed, Is.Zero);
            Assert.That(runner.State.Report.Scenarios[0].JobId, Is.EqualTo(harness.Runner.State.Report.Scenarios[0].JobId));
        }

        [Test]
        public void RestoredQueueRejectsAChangedDefinitionAgainstItsAdmissionHash()
        {
            var harness = new Harness(Suite("continue"));
            harness.Runner.Tick(1001, true);
            PlayScenarioSuiteState restored = JsonConvert.DeserializeObject<PlayScenarioSuiteState>(JsonConvert.SerializeObject(harness.Runner.State));
            restored.Definitions[1].Steps[0].Scene = "Assets/ChangedAfterCheckpoint.unity";
            Assert.Throws<InvalidDataException>(() =>
                new PlayScenarioSuiteRunner(
                    restored,
                    (definition, repeat, timeout, id, revision) => null,
                    id => harness.Snapshot,
                    id => harness.Snapshot,
                    () => { },
                    () => false
                )
            );
        }

        [Test]
        public void ChildPersistenceFailureAndOversizedAggregateNeverPublishSuccess()
        {
            var harness = new Harness(Suite("continue"));
            harness.Runner.Tick(1001, true);
            harness.Complete("succeeded", null);
            harness.Snapshot["report_path"] = null;
            harness.Snapshot["report_error"] = "disk is full";
            harness.Runner.Tick(1002, true);
            Assert.That(harness.Runner.State.Report.Status, Is.EqualTo("failed"));
            Assert.That(harness.Runner.State.Report.ReportError, Does.Contain("disk is full"));
            Assert.That(harness.Starts, Is.EqualTo(1));

            harness = new Harness(Suite("continue"));
            harness.Runner.Tick(1001, true);
            harness.Complete("succeeded", null);
            harness.Snapshot["oversized_test_value"] = new string('x', PlayScenarioDefinition.MaximumReportBytes);
            harness.Runner.Tick(1002, true);
            Assert.That(harness.Runner.State.Report.Status, Is.EqualTo("failed"));
            Assert.That(harness.Runner.State.Report.ReportError, Does.Contain("aggregate limit"));
            Assert.That(harness.Runner.State.Report.Scenarios[0].Report, Is.Null);
            Assert.That(harness.Runner.State.Report.Scenarios[0].JobId, Is.Not.Empty);
        }

        [Test]
        public void LargePassingChildrenRemainReadableUnderTheirSuiteAfterRunHistoryRotates()
        {
            const int repeats = 32;
            var suite = new PlayScenarioSuiteDefinition
            {
                Name = "large-suite",
                Scenarios = new List<string> { "first", "second", "third" },
                FailurePolicy = "continue",
            };
            var selected = suite
                .Scenarios.Select(name =>
                {
                    var scenario = Definition(name);
                    var step = scenario.Steps.Single();
                    scenario.Steps = Enumerable.Repeat(step, name == "third" ? 1 : 128).ToList();
                    scenario.CompletionStableMs = 0;
                    return scenario;
                })
                .ToList();
            var state = PlayScenarioSuiteRunner.Create(suite, selected, repeats, 600, null, 1000);
            var host = new DefaultCaseHost { Detail = new string('x', 2048) };
            var runner = new PlayScenarioSuiteRunner(
                state,
                (scenario, count, timeout, id, revision) =>
                {
                    var run = MCPForUnity.Runtime.PlayScenarios.PlayScenarioReportBudget.CreateRun(scenario, id, count, timeout, 1001, player: false);
                    var engine = new PlayScenarioEngine(run, host);
                    engine.EnteredPlayMode();
                    for (long now = 1001; now < 101001 && engine.Running; now++)
                        engine.Tick(now, true);
                    engine.Release();
                    Assert.That(run.Status, Is.EqualTo("succeeded"));
                    string path = Path.Combine(root, scenarios.SaveReport(run));
                    if (scenario.Name != "third")
                        Assert.That(new FileInfo(path).Length, Is.GreaterThan(8.5 * 1024 * 1024));
                    return JObject.FromObject(run);
                },
                id => JObject.FromObject(scenarios.GetReport(id)),
                null,
                () => { },
                () => false,
                suites.RetainChild
            );
            for (int tick = 0; tick < 6; tick++)
                runner.Tick(1001 + tick, true);
            Assert.That(state.Report.Status, Is.EqualTo("succeeded"));
            Assert.That(state.Report.Scenarios.Select(c => c.Status), Is.All.EqualTo("succeeded"));
            var linked = state.Report.Scenarios[1];
            Assert.That(linked.Report, Is.Null);
            Assert.That(linked.ReportRef, Is.Not.Null);
            string parentPath = Path.Combine(root, suites.SaveReport(state.Report));
            Assert.That(new FileInfo(parentPath).Length, Is.LessThan(PlayScenarioDefinition.MaximumReportBytes));
            var reader = new PlayScenarioSuiteStore(root);
            var restored = reader.GetReport(state.Report.SuiteId);
            Assert.That(restored.Scenarios[1].ReportSummary["iteration_results"].Count(), Is.EqualTo(repeats));
            // Rotate the ordinary history. Only the suite owns the overflow detail afterwards.
            var small = Definition("rotate");
            for (int i = 0; i < 20; i++)
                scenarios.SaveReport(PlayScenarioEngine.Create(small, Guid.NewGuid().ToString("N"), 1, 10, 1000));
            Assert.Throws<FileNotFoundException>(() => scenarios.GetReport(linked.JobId));
            JObject detail = reader.ReadChild(restored, linked.JobId);
            Assert.That(detail["steps"].Count(), Is.EqualTo(128 * repeats));
            Assert.That((string)detail["steps"][4095]["detail"], Is.EqualTo(host.Detail));
            Assert.Throws<ArgumentException>(() => reader.ReadChild(restored, Guid.NewGuid().ToString("N")));
            string childPath = Path.Combine(root, linked.ReportRef);
            byte[] originalChild = File.ReadAllBytes(childPath);
            // A different, independently valid child in this location cannot satisfy the read.
            File.WriteAllText(childPath, restored.Scenarios[2].Report.ToString(Formatting.None));
            Assert.Throws<ArgumentException>(() => reader.ReadChild(restored, linked.JobId));
            // A same-length replacement can preserve every visible summary field.
            detail["steps"][4095]["detail"] = new string('z', host.Detail.Length);
            File.WriteAllText(childPath, detail.ToString(Formatting.None));
            Assert.AreEqual(originalChild.Length, new FileInfo(childPath).Length);
            Assert.Throws<ArgumentException>(() => reader.ReadChild(restored, linked.JobId));
            File.SetLastWriteTimeUtc(parentPath, DateTime.UtcNow.AddDays(-1));
            for (int i = 0; i < 19; i++)
                suites.SaveReport(new Harness(Suite("stop")).Runner.State.Report);
            var final = new Harness(Suite("stop")).Runner.State.Report;
            Assert.Throws<ArgumentException>(() => suites.SaveReport(final));
            Assert.IsTrue(File.Exists(parentPath) && File.Exists(childPath));
            File.WriteAllBytes(childPath, originalChild);
            suites.SaveReport(final);
            Assert.That(File.Exists(childPath), Is.False);
            Assert.That(File.Exists(parentPath), Is.False);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void InterruptedChildStorageReclaimsOnlyTheUnpublishedSuiteReferences(bool replace)
        {
            (PlayScenarioSuiteReport report, PlayScenarioSuiteChild child) Retain()
            {
                var harness = new Harness(Suite("stop"));
                harness.Runner.Tick(1001, true);
                harness.Complete("succeeded", null);
                var child = harness.Runner.Current;
                child.Status = "succeeded";
                scenarios.SaveReport(harness.Snapshot.ToObject<PlayScenarioRun>());
                suites.RetainChild(harness.Runner.State.Report.SuiteId, child, harness.Snapshot);
                return (harness.Runner.State.Report, child);
            }
            var abandoned = Retain();
            string oldFile = Path.Combine(root, abandoned.child.ReportRef);
            string unrelated = Path.Combine(Path.GetDirectoryName(oldFile), "other.txt");
            File.WriteAllText(unrelated, "external");
            var replacement = Enumerable.Repeat((byte)42, File.ReadAllBytes(oldFile).Length).ToArray();
            if (replace)
                File.WriteAllBytes(oldFile, replacement);
            var published = Retain();
            Assert.AreEqual(replace, File.Exists(oldFile));
            if (replace)
                CollectionAssert.AreEqual(replacement, File.ReadAllBytes(oldFile));
            Assert.That(File.ReadAllText(unrelated), Is.EqualTo("external"));
            suites.SaveReport(published.report);
            var active = Retain();
            Assert.That(File.Exists(Path.Combine(root, published.child.ReportRef)), Is.True);
            Assert.That(File.Exists(Path.Combine(root, active.child.ReportRef)), Is.True);
            // Legacy manifests remain listable but cannot authorize child deletion.
            var oldParent = Path.Combine(root, published.report.ReportPath);
            var legacy = JObject.Parse(File.ReadAllText(oldParent));
            foreach (JObject row in legacy["scenarios"])
            {
                row.Remove("report_bytes");
                row.Remove("report_sha256");
            }
            File.WriteAllText(oldParent, legacy.ToString(Formatting.None));
            File.SetLastWriteTimeUtc(oldParent, DateTime.UtcNow.AddDays(-1));
            for (int i = 0; i < 20; i++)
                suites.SaveReport(new Harness(Suite("stop")).Runner.State.Report);
            Assert.IsFalse(File.Exists(oldParent));
            Assert.IsTrue(File.Exists(Path.Combine(root, published.child.ReportRef)));
            File.Delete(Path.Combine(root, active.child.ReportRef));
            Assert.Throws<FileNotFoundException>(() => suites.SaveReport(active.report));
        }

        [Test]
        public void ReportRetentionKeepsTwentyAndRejectsCrossChildIdentity()
        {
            string firstFile = null;
            byte[] firstBytes = null;
            string firstId = null;
            for (int i = 0; i < 21; i++)
            {
                var harness = new Harness(
                    new PlayScenarioSuiteDefinition
                    {
                        Name = "suite",
                        Scenarios = new List<string> { "first" },
                    }
                );
                harness.Runner.Tick(1001, true);
                harness.Complete("succeeded", null);
                harness.Runner.Tick(1002 + i, true);
                string relative = suites.SaveReport(harness.Runner.State.Report);
                if (i == 0)
                {
                    firstId = harness.Runner.State.Report.SuiteId;
                    firstFile = Path.Combine(root, relative);
                    firstBytes = File.ReadAllBytes(firstFile);
                    File.SetLastWriteTimeUtc(Path.Combine(root, relative), DateTime.UtcNow.AddDays(-1));
                }
            }
            var reopened = new PlayScenarioSuiteStore(root);
            Assert.Throws<FileNotFoundException>(() => reopened.GetReport(firstId));
            Assert.That(
                Assert.Throws<InvalidOperationException>(() => reopened.FindReportForStart(firstId)).Message,
                Does.Contain("suite_id was already used")
            );
            Assert.IsNull(reopened.FindReportForStart(Guid.NewGuid().ToString("N")));
            Assert.That(suites.ListReports().Count, Is.EqualTo(20));
            // Simulate interruption after durable retirement and before unpublishing.
            File.WriteAllBytes(firstFile, firstBytes);
            Assert.AreEqual(20, reopened.ListReports().Count);
            Assert.AreEqual(20, reopened.ListReportSummaries("suite").Count);
            File.Delete(firstFile);
            PlayScenarioSuiteReport report = suites.ListReports()[0];
            var args = new JObject { ["page_size"] = 1 };
            var page = PlayScenarioReportSummary.Page(args, () => reopened.ListReportSummaries("suite"), "suite_id");
            Assert.AreEqual(report.SuiteId, (string)page["reports"][0]["suite_id"]);
            Assert.AreEqual(20, (int)page["total"]);
            Assert.AreEqual(1, (int)page["next_offset"]);
            Assert.IsNull(page["reports"][0]["scenarios"]);
            report.Scenarios[0].Report["job_id"] = Guid.NewGuid().ToString("N");
            Assert.Throws<ArgumentException>(() => suites.SaveReport(report));
        }

        [TestCase("parent")]
        [TestCase("child")]
        [TestCase("quit")]
        [TestCase("clean")]
        public void PublishedSuiteRetriesWhenTerminalReportIsLocked(string lockKind)
        {
            var suite = new PlayScenarioSuiteDefinition
            {
                Name = "suite",
                Scenarios = new List<string> { "first" },
            };
            var harness = new Harness(suite, suiteId: Guid.NewGuid().ToString("N"));
            harness.Runner.Tick(1001, true);
            harness.Complete("succeeded", null);
            harness.Runner.Tick(1002, true);
            var original = harness.Runner.State.Report;
            var child = original.Scenarios.Single();
            if (lockKind is "child" or "quit")
            {
                var run = child.Report.ToObject<PlayScenarioRun>();
                scenarios.SaveReport(run);
                suites.RetainChild(original.SuiteId, child, JObject.FromObject(scenarios.GetReport(child.JobId)));
                child.Report = null;
            }
            const string session = "MCPForUnity.PlayScenarioSuite.V1";
            string[] keys = { session, session + ".definition.0", session + ".definition.1" };
            var saved = keys.Select(key => SessionState.GetString(key, "")).ToArray();
            Type service = typeof(PlayScenarioSuiteService);
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            var storeRoot = service.GetField("_storeRoot", flags);
            object previousRoot = storeRoot.GetValue(null);
            WithCurrentSuite(harness.Runner, false, () =>
            {
                storeRoot.SetValue(null, root);
                try
                {
                    service.GetMethod("Persist", flags).Invoke(null, null);
                    if (lockKind != "quit")
                        suites.SaveReport(original, deferCleanupError: true);
                    var locked = lockKind == "parent" ? original.ReportPath : child.ReportRef;
                    using (var held = lockKind == "clean" ? null : File.Open(Path.Combine(root, locked), FileMode.Open, FileAccess.Read, FileShare.None))
                    {
                        service.GetMethod("Restore", flags).Invoke(null, null);
                        if (lockKind == "quit")
                        {
                            service.GetMethod("Quit", flags).Invoke(null, null);
                            foreach (var key in keys)
                                SessionState.EraseString(key);
                            Assert.Throws<InvalidOperationException>(() => new PlayScenarioSuiteStore(root).FindReportForStart(original.SuiteId));
                            Assert.AreEqual(1, harness.Starts);
                            return;
                        }
                        service.GetField("_nextPoll", flags).SetValue(null, 0L);
                        service.GetMethod("Tick", flags).Invoke(null, null);
                    }
                    service.GetField("_nextPoll", flags).SetValue(null, 0L);
                    service.GetMethod("Tick", flags).Invoke(null, null);
                    service.GetMethod("Restore", flags).Invoke(null, null);
                    var fresh = new PlayScenarioSuiteStore(root).GetReport(original.SuiteId);
                    var status = JObject.FromObject(
                        ManagePlayScenario.HandleCommand(new JObject { ["action"] = "suite_status", ["suite_id"] = original.SuiteId })
                    );
                    Assert.AreEqual("succeeded", fresh.Status);
                    Assert.AreEqual(fresh.Status, (string)status["data"]["status"]);
                    Assert.AreEqual(fresh.ReportPath, (string)status["data"]["report_path"]);
                }
                finally
                {
                    storeRoot.SetValue(null, previousRoot);
                    for (int i = 0; i < keys.Length; i++)
                        SessionState.SetString(keys[i], saved[i]);
                }
            });
        }

        [TestCase(
            "{'action':'suite_run','suite_id':'0123456789abcdef0123456789abcdef','source_revision':'fixture-build','name':'operations-suite','repeat_count':2,'timeout_seconds':120}"
        )]
        [TestCase("{'action':'suite_run','suite_id':'438e091113cd44149c3978892be813e6','name':'operations-suite','repeat_count':1,'timeout_seconds':300}")]
        public void CapturedRealCliParametersAreAcceptedByNativeDispatch(string captured)
        {
            JObject request = JObject.Parse(captured);
            PlayScenarioSuiteDefinition suite = Suite("stop");
            suite.Name = (string)request["name"];
            var harness = new Harness(
                suite,
                (int)request["repeat_count"],
                (int)request["timeout_seconds"],
                (string)request["source_revision"],
                (string)request["suite_id"]
            );
            WithCurrentSuite(harness.Runner, false, () =>
            {
                var response = ManagePlayScenario.HandleCommand(request) as SuccessResponse;
                Assert.That(response, Is.Not.Null);
                Assert.That((string)((JObject)response.Data)["suite_id"], Is.EqualTo((string)request["suite_id"]));
                Assert.That(harness.Starts, Is.Zero);
            });
        }

        [Test]
        public void CallerSuiteIdAndOriginalRequestMetadataArePersisted()
        {
            string id = Guid.NewGuid().ToString("N");
            PlayScenarioSuiteState state = PlayScenarioSuiteRunner.Create(
                Suite("stop"),
                new[] { Definition("first"), Definition("second") },
                2,
                45,
                "caller-label",
                1000,
                id
            );
            Assert.That(state.Report.SuiteId, Is.EqualTo(id));
            Assert.That(state.Report.RepeatCount, Is.EqualTo(2));
            Assert.That(state.Report.TimeoutSeconds, Is.EqualTo(45));
            PlayScenarioSuiteState restored = JsonConvert.DeserializeObject<PlayScenarioSuiteState>(JsonConvert.SerializeObject(state));
            Assert.That(restored.Report.SuiteId, Is.EqualTo(id));
            Assert.That(restored.Report.RepeatCount, Is.EqualTo(2));
            Assert.That(restored.Report.TimeoutSeconds, Is.EqualTo(45));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ExactPythonSuiteRunWireReusesRunningOrCompletedOutcomeWithoutLaunchingAgain(bool completed)
        {
            var harness = new Harness(Suite("continue"));
            if (completed)
            {
                harness.Runner.Tick(1001, true);
                harness.Complete("succeeded", null);
                harness.Runner.Tick(1002, true);
                harness.Runner.Tick(1003, true);
                harness.Complete("succeeded", null);
                harness.Runner.Tick(1004, true);
            }
            // The admission queue/request survives a reload independently of the authored suite store.
            PlayScenarioSuiteState restored = JsonConvert.DeserializeObject<PlayScenarioSuiteState>(JsonConvert.SerializeObject(harness.Runner.State));
            var runner = new PlayScenarioSuiteRunner(
                restored,
                (definition, repeat, timeout, id, revision) =>
                {
                    Assert.Fail("A compatible retry must never admit a child.");
                    return null;
                },
                id => harness.Snapshot,
                id => harness.Snapshot,
                () => { },
                () => false
            );
            WithCurrentSuite(runner, completed, () =>
            {
                JObject request = PythonRunWire(restored.Report);
                var response = ManagePlayScenario.HandleCommand(request) as SuccessResponse;
                Assert.That(response, Is.Not.Null);
                JObject report = (JObject)response.Data;
                Assert.That((string)report["suite_id"], Is.EqualTo(restored.Report.SuiteId));
                Assert.That((string)report["status"], Is.EqualTo(completed ? "succeeded" : "running"));
                Assert.That(report["scenarios"].Select(child => (string)child["job_id"]), Is.EqualTo(restored.Report.Scenarios.Select(child => child.JobId)));
                Assert.That(harness.Starts, Is.EqualTo(completed ? 2 : 0));
            });
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void ShutdownReportSurvivesEditorSessionLossWithoutDispatchingAgain(bool started, bool finishedBeforePoll)
        {
            const string session = "MCPForUnity.PlayScenarioSuite.V1";
            string[] keys = { session, session + ".definition.0", session + ".definition.1" };
            var saved = keys.Select(key => SessionState.GetString(key, "")).ToArray();
            string project = Path.GetDirectoryName(UnityEngine.Application.dataPath);
            if (new PlayScenarioSuiteStore(project).ListReports().Count >= 20)
                Assert.Ignore("Preserve the existing report history.");
            var suite = Suite("continue");
            suite.Scenarios.Add("last");
            var harness = new Harness(suite, revision: "quit-test");
            var runner = harness.Runner;
            if (started)
            {
                runner.Tick(1001, true);
                harness.Complete("succeeded", null);
                runner.Tick(1002, true);
                runner.Tick(1003, true);
                if (finishedBeforePoll)
                    harness.Complete("succeeded", null, 1004);
            }
            var request = PythonRunWire(runner.State.Report);
            string path = Path.Combine(project, PlayScenarioSuiteStore.Reports, runner.State.Report.SuiteId + ".json");
            Type service = typeof(PlayScenarioSuiteService);
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            try
            {
                WithCurrentSuite(runner, false, () =>
                {
                    service.GetMethod("Quit", flags).Invoke(null, null);
                    Assert.IsTrue(File.Exists(path));
                    foreach (var key in keys)
                        SessionState.EraseString(key);
                    service.GetField("_runner", flags).SetValue(null, null);
                    service.GetMethod("Restore", flags).Invoke(null, null);
                    var response = (SuccessResponse)ManagePlayScenario.HandleCommand(request);
                    var report = (JObject)response.Data;
                    Assert.AreEqual("cancelled", (string)report["status"]);
                    Assert.That(
                        report["scenarios"].Select(child => (string)child["job_id"]),
                        Is.EqualTo(runner.State.Report.Scenarios.Select(child => child.JobId))
                    );
                    if (started)
                    {
                        Assert.AreEqual("succeeded", (string)report["scenarios"][0]["status"]);
                        Assert.AreEqual("succeeded", (string)report["scenarios"][0]["report"]["status"]);
                        Assert.AreEqual(finishedBeforePoll ? "succeeded" : "unknown", (string)report["scenarios"][1]["status"]);
                        if (!finishedBeforePoll)
                            Assert.AreEqual(JTokenType.Null, report["scenarios"][1]["report"].Type);
                    }
                    Assert.IsTrue(report["scenarios"].Skip(started ? 2 : 0).All(child => (string)child["status"] == "skipped"));
                    Assert.IsNull(service.GetField("_runner", flags).GetValue(null));
                    Assert.AreEqual(started ? 2 : 0, harness.Starts);
                    Assert.AreEqual(0, harness.Cancels);
                    request["repeat_count"] = 2;
                    Assert.That(((ErrorResponse)ManagePlayScenario.HandleCommand(request)).Error, Does.Contain("different run request"));
                });
            }
            finally
            {
                if (File.Exists(path))
                    File.Delete(path);
                for (int i = 0; i < keys.Length; i++)
                    SessionState.SetString(keys[i], saved[i]);
            }
        }

        [Test]
        public void SuiteStatusPreservesCommittedPathWhenReplacementFailsValidation()
        {
            var harness = new Harness(Suite("continue"));
            var runner = harness.Runner;
            runner.InterruptForShutdown(1001);
            var report = runner.State.Report;
            string project = Path.GetDirectoryName(UnityEngine.Application.dataPath);
            var store = new PlayScenarioSuiteStore(project);
            const string session = "MCPForUnity.PlayScenarioSuite.V1";
            string[] keys = { session, session + ".definition.0", session + ".definition.1" };
            var saved = keys.Select(key => SessionState.GetString(key, "")).ToArray();
            WithCurrentSuite(runner, false, () =>
            {
                if (store.ListReports().Count >= 20)
                    Assert.Ignore("Preserve the existing report history.");
                string path = store.SaveReport(report);
                try
                {
                    report.SourceRevision = new string('x', 129);
                    typeof(PlayScenarioSuiteService).GetMethod("FinalizeReport", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
                    var request = new JObject { ["action"] = "suite_status", ["suite_id"] = report.SuiteId };
                    var observed = (JObject)((SuccessResponse)ManagePlayScenario.HandleCommand(request)).Data;
                    Assert.AreEqual(path, (string)observed["report_path"]);
                    Assert.IsNotEmpty((string)observed["report_error"]);
                    Assert.AreEqual(path, store.GetReport(report.SuiteId).ReportPath);
                    Assert.IsNull(store.GetReport(report.SuiteId).SourceRevision);
                }
                finally
                {
                    File.Delete(Path.Combine(project, path));
                    for (int i = 0; i < keys.Length; i++)
                        SessionState.SetString(keys[i], saved[i]);
                }
            });
        }

        [Test]
        public void FirstSuiteReportPathRemainsNullUntilPublicationSucceeds()
        {
            var harness = new Harness(Suite("continue"));
            harness.Runner.InterruptForShutdown(1001);
            var report = harness.Runner.State.Report;
            string target = Path.Combine(root, PlayScenarioSuiteStore.Reports, report.SuiteId + ".json");
            Directory.CreateDirectory(target);
            Assert.Catch(() => suites.SaveReport(report));
            Assert.IsNull(report.ReportPath);
            Assert.IsFalse(File.Exists(target));
            Directory.Delete(target);
            string path = suites.SaveReport(report);
            Assert.AreEqual(path, report.ReportPath);
            Assert.AreEqual(path, suites.GetReport(report.SuiteId).ReportPath);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CheckpointBeforePublicationPreservesMatchingTerminalReportOnRestore(bool lockLedger)
        {
            var suite = new PlayScenarioSuiteDefinition
            {
                Name = "suite",
                Scenarios = new List<string> { "first" },
            };
            var harness = new Harness(suite, suiteId: Guid.NewGuid().ToString("N"));
            harness.Runner.Tick(1001, true);
            harness.Complete("succeeded", null);
            harness.Runner.Tick(1002, true);
            var original = harness.Runner.State.Report;
            string prior = Path.Combine(root, suites.SaveReport(new Harness(Suite("stop")).Runner.State.Report));
            File.SetLastWriteTimeUtc(prior, DateTime.UtcNow.AddDays(-1));
            for (int i = 0; i < 19; i++)
                suites.SaveReport(new Harness(Suite("stop")).Runner.State.Report);
            const string session = "MCPForUnity.PlayScenarioSuite.V1";
            string[] keys = { session, session + ".definition.0", session + ".definition.1" };
            var saved = keys.Select(key => SessionState.GetString(key, "")).ToArray();
            Type service = typeof(PlayScenarioSuiteService);
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            var storeRoot = service.GetField("_storeRoot", flags);
            object previousRoot = storeRoot.GetValue(null);
            using (File.Open(prior, FileMode.Open, FileAccess.Read, FileShare.Read))
                WithCurrentSuite(harness.Runner, false, () =>
                {
                    storeRoot.SetValue(null, root);
                    try
                    {
                        service.GetMethod("Persist", flags).Invoke(null, null);
                        suites.SaveReport(original, deferCleanupError: true);
                        using var held = lockLedger
                            ? File.Open(
                                Directory.GetFiles(root, "retired.ids", SearchOption.AllDirectories).Single(),
                                FileMode.Open,
                                FileAccess.Read,
                                FileShare.None
                            )
                            : null;
                        service.GetMethod("Restore", flags).Invoke(null, null);
                        service.GetField("_nextPoll", flags).SetValue(null, 0L);
                        service.GetMethod("Tick", flags).Invoke(null, null);
                        var fresh = new PlayScenarioSuiteStore(root).GetReport(original.SuiteId);
                        var status = JObject.FromObject(
                            ManagePlayScenario.HandleCommand(new JObject { ["action"] = "suite_status", ["suite_id"] = original.SuiteId })
                        );
                        Assert.AreEqual("succeeded", fresh.Status);
                        Assert.AreEqual(fresh.Status, (string)status["data"]["status"]);
                        Assert.AreEqual(fresh.ReportPath, (string)status["data"]["report_path"]);
                    }
                    finally
                    {
                        storeRoot.SetValue(null, previousRoot);
                        for (int i = 0; i < keys.Length; i++)
                            SessionState.SetString(keys[i], saved[i]);
                    }
                });
        }

        [Test]
        public void FinalizedSuiteStatusSurvivesLockedHistoryCleanup()
        {
            var suite = new PlayScenarioSuiteDefinition
            {
                Name = "suite",
                Scenarios = new List<string> { "first" },
            };
            var harness = new Harness(suite, suiteId: Guid.NewGuid().ToString("N"));
            harness.Runner.Tick(1001, true);
            harness.Complete("succeeded", null);
            harness.Runner.Tick(1002, true);
            var original = harness.Runner.State.Report;
            string prior = Path.Combine(root, suites.SaveReport(new Harness(Suite("stop")).Runner.State.Report));
            File.SetLastWriteTimeUtc(prior, DateTime.UtcNow.AddDays(-1));
            for (int i = 0; i < 19; i++)
                suites.SaveReport(new Harness(Suite("stop")).Runner.State.Report);
            const string session = "MCPForUnity.PlayScenarioSuite.V1";
            string[] keys = { session, session + ".definition.0", session + ".definition.1" };
            var saved = keys.Select(key => SessionState.GetString(key, "")).ToArray();
            Type service = typeof(PlayScenarioSuiteService);
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            var storeRoot = service.GetField("_storeRoot", flags);
            object previousRoot = storeRoot.GetValue(null);
            using (File.Open(prior, FileMode.Open, FileAccess.Read, FileShare.Read))
                WithCurrentSuite(harness.Runner, false, () =>
                {
                    storeRoot.SetValue(null, root);
                    try
                    {
                        service.GetMethod("FinalizeReport", flags).Invoke(null, null);
                        var response = (SuccessResponse)
                            ManagePlayScenario.HandleCommand(new JObject { ["action"] = "suite_status", ["suite_id"] = original.SuiteId });
                        Assert.AreEqual("succeeded", (string)JObject.FromObject(response.Data)["status"]);
                        Assert.AreEqual("succeeded", original.Status);
                        Assert.IsNull(original.ReportError);
                        Assert.AreEqual(original.Status, new PlayScenarioSuiteStore(root).GetReport(original.SuiteId).Status);
                    }
                    finally
                    {
                        storeRoot.SetValue(null, previousRoot);
                        for (int i = 0; i < keys.Length; i++)
                            SessionState.SetString(keys[i], saved[i]);
                    }
                });
            suites.SaveReport(new Harness(Suite("stop")).Runner.State.Report);
            Assert.IsFalse(File.Exists(prior));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void UnpublishedSuiteIdCannotReplayAfterAnotherSuiteReplacesItsCheckpoint(bool receiptAlsoFails)
        {
            var suite = new PlayScenarioSuiteDefinition
            {
                Name = "suite",
                Scenarios = new List<string> { "first" },
            };
            suites.Save(suite);
            scenarios.Save(Definition("first"));
            var harness = new Harness(suite, suiteId: Guid.NewGuid().ToString("N"));
            harness.Runner.Tick(1001, true);
            harness.Complete("succeeded", null);
            harness.Runner.Tick(1002, true);
            var original = harness.Runner.State.Report;
            Assert.AreEqual("succeeded", original.Status);
            string folder = Path.Combine(root, PlayScenarioSuiteStore.Reports);
            string blocked = Path.Combine(folder, original.SuiteId + ".json");
            string receipt = Path.Combine(folder, "retired.ids");
            Directory.CreateDirectory(blocked);
            if (!receiptAlsoFails)
                for (int i = 0; i < 20; i++)
                {
                    var completed = new Harness(Suite("stop")).Runner;
                    completed.InterruptForShutdown(1001);
                    suites.SaveReport(completed.State.Report);
                }
            if (receiptAlsoFails)
                Directory.CreateDirectory(receipt);

            const string session = "MCPForUnity.PlayScenarioSuite.V1";
            string[] keys = { session, session + ".definition.0", session + ".definition.1" };
            var saved = keys.Select(key => SessionState.GetString(key, "")).ToArray();
            Type service = typeof(PlayScenarioSuiteService);
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            var storeRoot = service.GetField("_storeRoot", flags);
            object previousRoot = storeRoot.GetValue(null);
            WithCurrentSuite(harness.Runner, false, () =>
            {
                storeRoot.SetValue(null, root);
                try
                {
                    service.GetMethod("FinalizeReport", flags).Invoke(null, null);
                    Assert.That(original.ReportError, Does.Contain("Suite report persistence failed"));
                    Assert.IsNull(original.ReportPath);
                    var originalRequest = PythonRunWire(original);
                    Assert.IsInstanceOf<SuccessResponse>(ManagePlayScenario.HandleCommand(originalRequest));
                    Directory.Delete(blocked);
                    if (!receiptAlsoFails)
                    {
                        service.GetMethod("Restore", flags).Invoke(null, null);
                        service.GetMethod("Tick", flags).Invoke(null, null);
                        Assert.IsFalse(File.Exists(blocked));
                        Assert.AreEqual(20, suites.ListReports().Count);
                        Assert.IsFalse(PlayScenarioSuiteService.IsBusy);
                    }

                    if (receiptAlsoFails)
                    {
                        var before = SessionState.GetString(session, "");
                        var refused = (ErrorResponse)ManagePlayScenario.HandleCommand(new JObject { ["action"] = "suite_run", ["name"] = suite.Name });
                        var disposition = JObject.FromObject(refused.Data);
                        Assert.AreEqual(false, (bool?)disposition["suite_created"]);
                        Assert.AreEqual(original.SuiteId, (string)disposition["completed_suite_id"]);
                        Assert.AreEqual(before, SessionState.GetString(session, ""));
                        Assert.AreSame(harness.Runner, service.GetField("_runner", flags).GetValue(null));
                        Directory.Delete(receipt);
                    }
                    else
                        Assert.Throws<InvalidOperationException>(() => new PlayScenarioSuiteStore(root).FindReportForStart(original.SuiteId));

                    var next = (JObject)originalRequest.DeepClone();
                    string nextId = Guid.NewGuid().ToString("N");
                    next["suite_id"] = nextId;
                    var admitted = ManagePlayScenario.HandleCommand(next);
                    Assert.IsInstanceOf<SuccessResponse>(admitted, JObject.FromObject(admitted).ToString());
                    service.GetMethod("Quit", flags).Invoke(null, null);
                    Assert.AreEqual("cancelled", suites.GetReport(nextId).Status);
                    if (!receiptAlsoFails)
                    {
                        Assert.IsFalse(File.Exists(blocked));
                        Assert.AreEqual(20, suites.ListReports().Count);
                    }
                    service.GetMethod("Restore", flags).Invoke(null, null);
                    var runnerField = service.GetField("_runner", flags);
                    var restored = (PlayScenarioSuiteRunner)runnerField.GetValue(null);
                    Assert.IsNotNull(restored, "The terminal shutdown checkpoint must restore without a child cleanup deadline.");
                    Assert.AreEqual(nextId, restored.State.Report.SuiteId);
                    var replay = (ErrorResponse)ManagePlayScenario.HandleCommand(originalRequest);
                    StringAssert.Contains("suite_id was already used", replay.Error);
                    Assert.AreSame(restored, runnerField.GetValue(null));
                    Assert.AreEqual(1, harness.Starts);
                }
                finally
                {
                    service.GetMethod("Detach", flags).Invoke(null, null);
                    storeRoot.SetValue(null, previousRoot);
                    for (int i = 0; i < keys.Length; i++)
                        SessionState.SetString(keys[i], saved[i]);
                }
            });
        }

        [TestCase("release\\candidate")]
        [TestCase("release/candidate")]
        [TestCase("boundary")]
        public void SuiteRevisionUsesTheSameLabelBoundaryAsStandaloneRuns(string label)
        {
            if (label == "boundary")
                label = new string('x', 128);
            PlayScenarioService.ValidateSourceRevision(label);
            var harness = new Harness(Suite("continue"), revision: label);
            WithCurrentSuite(harness.Runner, false, () =>
            {
                var response = ManagePlayScenario.HandleCommand(PythonRunWire(harness.Runner.State.Report)) as SuccessResponse;
                Assert.That(response, Is.Not.Null);
                Assert.That((string)((JObject)response.Data)["source_revision"], Is.EqualTo(label));
                Assert.That(harness.Starts, Is.Zero);
            });
        }

        [TestCase("wrong_type")]
        [TestCase("null")]
        [TestCase("control")]
        [TestCase("blank")]
        [TestCase("overbound")]
        public void SuiteRevisionRejectsInvalidLabelTypesAndValues(string kind)
        {
            var harness = new Harness(Suite("continue"));
            WithCurrentSuite(harness.Runner, false, () =>
            {
                JObject request = PythonRunWire(harness.Runner.State.Report);
                switch (kind)
                {
                    case "wrong_type":
                        request["source_revision"] = 42;
                        break;
                    case "null":
                        request["source_revision"] = JValue.CreateNull();
                        break;
                    case "control":
                        request["source_revision"] = "release\u0001candidate";
                        break;
                    case "blank":
                        request["source_revision"] = "   ";
                        break;
                    case "overbound":
                        request["source_revision"] = new string('x', 129);
                        break;
                }
                var response = ManagePlayScenario.HandleCommand(request) as ErrorResponse;
                Assert.That(response, Is.Not.Null);
                Assert.That(response.Error, Does.Contain("source_revision"));
                Assert.That(harness.Starts, Is.Zero);
            });
        }

        [TestCase("name", "other-suite")]
        [TestCase("repeat_count", "2")]
        [TestCase("timeout_seconds", "31")]
        [TestCase("source_revision", "different-label")]
        public void ReusingSuiteIdWithADifferentOriginalRequestIsRejected(string field, string replacement)
        {
            var harness = new Harness(Suite("continue"));
            WithCurrentSuite(harness.Runner, false, () =>
            {
                JObject request = PythonRunWire(harness.Runner.State.Report);
                request[field] = field == "repeat_count" || field == "timeout_seconds" ? new JValue(int.Parse(replacement)) : new JValue(replacement);
                var response = ManagePlayScenario.HandleCommand(request) as ErrorResponse;
                Assert.That(response, Is.Not.Null);
                Assert.That(response.Error, Does.Contain("different run request"));
                Assert.That(harness.Starts, Is.Zero);
            });
        }

        private static JObject PythonRunWire(PlayScenarioSuiteReport report)
        {
            var request = new JObject
            {
                ["action"] = "suite_run",
                ["name"] = report.Suite.Name,
                ["suite_id"] = report.SuiteId,
                ["repeat_count"] = report.RepeatCount,
                ["timeout_seconds"] = report.TimeoutSeconds,
            };
            if (report.SourceRevision != null)
                request["source_revision"] = report.SourceRevision;
            return request;
        }

        private static void WithCurrentSuite(PlayScenarioSuiteRunner runner, bool finalized, Action test)
        {
            if (PlayScenarioSuiteService.IsBusy)
                Assert.Ignore("An active suite owns the editor.");
            Type service = typeof(PlayScenarioSuiteService);
            FieldInfo runnerField = service.GetField("_runner", BindingFlags.Static | BindingFlags.NonPublic);
            FieldInfo finalizedField = service.GetField("_finalized", BindingFlags.Static | BindingFlags.NonPublic);
            object previousRunner = runnerField.GetValue(null);
            object previousFinalized = finalizedField.GetValue(null);
            try
            {
                runnerField.SetValue(null, runner);
                finalizedField.SetValue(null, finalized);
                test();
            }
            finally
            {
                runnerField.SetValue(null, previousRunner);
                finalizedField.SetValue(null, previousFinalized);
            }
        }

        [TestCase("{'action':'suite_run','name':'suite','suite_id':'AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA'}")]
        [TestCase("{'action':'suite_status','suite_id':'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\\n'}")]
        [TestCase("{'action':'suite_cancel','suite_id':null}")]
        [TestCase("{'action':'suite_reports','name':null}")]
        [TestCase("{'action':'suite_list','repeat_count':2}")]
        public void NativeSuiteActionsRejectWrongParameters(string input)
        {
            var response = (IMcpResponse)ManagePlayScenario.HandleCommand(JObject.Parse(input));
            Assert.That(response.Success, Is.False);
        }

        private static PlayScenarioDefinition Definition(string name) =>
            PlayScenarioDefinition.Parse(
                new JObject
                {
                    ["name"] = name,
                    ["steps"] = new JArray(
                        new JObject
                        {
                            ["name"] = "Menu",
                            ["action"] = "load_scene",
                            ["scene"] = "Assets/Menu.unity",
                        }
                    ),
                }
            );

        private static PlayScenarioSuiteDefinition Suite(string policy) =>
            new PlayScenarioSuiteDefinition
            {
                Name = "suite",
                Scenarios = new List<string> { "first", "second" },
                FailurePolicy = policy,
            };

        private sealed class Harness
        {
            internal PlayScenarioSuiteRunner Runner;
            internal JObject Snapshot = new JObject { ["status"] = "running" };
            internal int Starts;
            internal int StartTimeout;
            internal int Cancels;
            internal bool Busy;
            internal Func<JObject> CancelAction;
            internal long? SynchronousCancelFinishedUnixMs;
            internal int Checkpoints;

            internal Harness(PlayScenarioSuiteDefinition suite, int repeats = 1, int timeout = 30, string revision = null, string suiteId = null)
            {
                PlayScenarioSuiteState state = PlayScenarioSuiteRunner.Create(
                    suite,
                    suite.Scenarios.Select(Definition).ToList(),
                    repeats,
                    timeout,
                    revision,
                    1000,
                    suiteId
                );
                Runner = new PlayScenarioSuiteRunner(
                    state,
                    (definition, repeats, timeout, id, revision) =>
                    {
                        Assert.That(state.Report.Scenarios[state.Cursor].Status, Is.EqualTo("running"));
                        Assert.That(Checkpoints, Is.GreaterThan(0), "Reservation must be persisted before Play entry.");
                        Starts++;
                        StartTimeout = timeout;
                        Snapshot = new JObject { ["status"] = "running" };
                        return Snapshot;
                    },
                    id => Snapshot,
                    id =>
                    {
                        Cancels++;
                        if (CancelAction != null)
                            return CancelAction();
                        if (SynchronousCancelFinishedUnixMs.HasValue)
                        {
                            Complete("cancelled", "child cancelled", SynchronousCancelFinishedUnixMs.Value);
                        }
                        return Snapshot;
                    },
                    () => Checkpoints++,
                    () => Busy
                );
            }

            internal void Complete(string status, string error, long finishedUnixMs = 1002)
            {
                PlayScenarioSuiteChild child = Runner.Current;
                PlayScenarioRun run = PlayScenarioEngine.Create(Runner.State.Definitions[Runner.State.Cursor], child.JobId, 1, 30, 1000);
                run.Status = status;
                run.Phase = "finished";
                run.FinishedUnixMs = finishedUnixMs;
                PlayScenarioIterationResult iteration = run.IterationResults.Single();
                iteration.Status = status == "succeeded" ? "passed" : status;
                iteration.StartedUnixMs = run.StartedUnixMs;
                iteration.FinishedUnixMs = finishedUnixMs;
                run.Error = error;
                run.ReportPath = "Library/MCPForUnity/PlayScenarioRuns/" + child.JobId + ".json";
                run.RunnerResourcesReleased = true;
                Snapshot = JObject.FromObject(run);
            }
        }
    }
}

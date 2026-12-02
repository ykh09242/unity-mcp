using System;
using System.IO;
using System.Text;
using MCPForUnity.Editor.Services.PlayScenarios;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;

namespace MCPForUnityTests.EditMode.Tools.PlayScenarios
{
    public class PlayScenarioCheckpointTests
    {
        private string key;
        private PlayScenarioSessionCheckpoint writer;

        private PlayScenarioSessionCheckpoint Open() => new PlayScenarioSessionCheckpoint(key, typeof(PlayScenarioRun), "scenario");

        [SetUp]
        public void SetUp()
        {
            key = "MCPForUnity.Tests.ScenarioBlocks." + Guid.NewGuid().ToString("N");
            writer = Open();
        }

        [TearDown]
        public void TearDown()
        {
            SessionState.EraseString(key);
            for (int slot = 0; slot < 2; slot++)
            {
                SessionState.EraseString(key + ".definition." + slot);
                for (int block = 0; block < 8; block++)
                    SessionState.EraseString(key + ".steps." + slot + "." + block);
            }
        }

        private sealed class Host : IPlayScenarioHost
        {
            public bool Ready = true;

            public PlayScenarioObservation Evaluate(PlayScenarioStep step, bool firstPoll) => new PlayScenarioObservation(Ready, "observed " + step.Name);

            public void Release() { }
        }

        private static PlayScenarioEngine Engine(int count, Host host, int repeats = 1, bool cleanup = false)
        {
            var scenario = new PlayScenarioDefinition { Name = "checkpoint-test", CompletionStableMs = 0 };
            for (int index = 0; index < count; index++)
                scenario.Steps.Add(
                    new PlayScenarioStep
                    {
                        Action = "wait_object",
                        Name = "row-" + index,
                        TimeoutSeconds = 15,
                    }
                );
            if (cleanup)
                scenario.CleanupSteps.Add(
                    new PlayScenarioStep
                    {
                        Action = "wait_object",
                        Name = "cleanup",
                        TimeoutSeconds = 15,
                    }
                );
            return new PlayScenarioEngine(PlayScenarioEngine.Create(scenario, Guid.NewGuid().ToString("N"), repeats, 1800, 1000), host);
        }

        private string Publish(PlayScenarioRun run)
        {
            writer.Write(run, run.Scenario);
            return SessionState.GetString(key, "");
        }

        private void AssertRestored(string saved, PlayScenarioRun run)
        {
            var restored = Open().Read(saved);
            Assert.That(
                JToken.DeepEquals(JObject.FromObject(run, JsonSerializer.Create()), restored),
                Is.True,
                "Restored checkpoint differs at cursor " + run.Cursor
            );
        }

        private long MeasureRun(int count)
        {
            var engine = Engine(count, new Host());
            var run = engine.State;
            engine.EnteredPlayMode();
            long bytes = 0;
            writer = new PlayScenarioSessionCheckpoint(key, typeof(PlayScenarioRun), "scenario", setString: (path, json) =>
            {
                SessionState.SetString(path, json);
                bytes += Encoding.UTF8.GetByteCount(json);
            });
            for (int tick = 0; tick <= count + 1; tick++)
            {
                if (tick != 0)
                    engine.Tick(1000 + tick, true);
                string saved = Publish(run);
                JObject header = JObject.Parse(saved);
                Assert.IsNull(header["steps"]);
                Assert.LessOrEqual(((JArray)header["_step_tail"]).Count, 16);
                if (tick == 0 || tick == 16 || tick == count + 1)
                    AssertRestored(saved, run);
            }
            Assert.AreEqual("succeeded", run.Status);
            return bytes;
        }

        [Test]
        public void QuadruplingStepsKeepsTotalCheckpointBytesWithinFiveTimesTheSmallRun()
        {
            long small = MeasureRun(32);
            long large = MeasureRun(128);
            Assert.LessOrEqual(large, small * 5, $"Session checkpoint UTF-8 bytes for 32/128 steps: {small}/{large}");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void PollAndSkippedCleanupRangesSurviveCancelOrInterruption(bool interrupt)
        {
            var host = new Host();
            var engine = Engine(40, host, 2, true);
            engine.EnteredPlayMode();
            for (int tick = 0; tick < 18; tick++)
            {
                engine.Tick(1000 + tick, true);
                Publish(engine.State);
            }
            host.Ready = false;
            engine.Tick(1200, true);
            AssertRestored(Publish(engine.State), engine.State);
            engine.Cancel(1201);
            Assert.AreEqual("cleaning", engine.State.Phase);
            AssertRestored(Publish(engine.State), engine.State);
            if (interrupt)
                engine.Interrupt("reload", 1202);
            else
            {
                host.Ready = true;
                engine.Tick(1202, true);
            }
            Assert.AreEqual("cancelled", engine.State.Status);
            AssertRestored(Publish(engine.State), engine.State);
        }

        [Test]
        public void FailedBlockCommitLeavesPriorLedgerReadableAndRetryable()
        {
            var engine = Engine(32, new Host());
            engine.EnteredPlayMode();
            for (int tick = 0; tick < 15; tick++)
                engine.Tick(1000 + tick, true);
            string committed = Publish(engine.State);
            var before = Open().Read(committed);
            engine.Tick(1016, true);
            writer.BeforePointerWrite = () => throw new IOException("injected pointer failure");
            Assert.Throws<IOException>(() => Publish(engine.State));
            Assert.AreEqual(committed, SessionState.GetString(key, ""));
            Assert.IsTrue(JToken.DeepEquals(before, Open().Read(committed)));
            writer.BeforePointerWrite = null;
            string saved = Publish(engine.State);
            AssertRestored(saved, engine.State);
            var header = JObject.Parse(saved);
            string blockKey = key + ".steps." + ((string)header["_frozen_definition"])[0] + ".0";
            JObject wrongOwner = JObject.Parse(SessionState.GetString(blockKey, ""));
            wrongOwner["id"] = "unrelated";
            SessionState.SetString(blockKey, wrongOwner.ToString());
            Assert.Throws<InvalidDataException>(() => Open().Read(saved));
        }

        [Test]
        public void ReentrantAndReplacedWritersCannotPublishOverAnotherRun()
        {
            var first = Engine(32, new Host()).State;
            string original = Publish(first);
            var replacement = Open();
            var second = PlayScenarioEngine.Create(first.Scenario, Guid.NewGuid().ToString("N"), 1, 30, 2000);
            writer.BeforePointerWrite = () => replacement.Write(second, second.Scenario);
            Assert.Throws<InvalidOperationException>(() => Publish(first));
            Assert.AreEqual(original, SessionState.GetString(key, ""));
            writer.BeforePointerWrite = null;
            replacement.Write(second, second.Scenario);
            Assert.Throws<InvalidOperationException>(() => Publish(first));
            AssertRestored(SessionState.GetString(key, ""), second);
        }

        [Test]
        public void LegacyFullAndFrozenScenarioSnapshotsMigrateWithTheirStepEvidence()
        {
            var engine = Engine(32, new Host());
            engine.EnteredPlayMode();
            engine.Tick(1000, true);
            JObject full = JObject.FromObject(engine.State, JsonSerializer.Create());
            Assert.IsTrue(JToken.DeepEquals(full, Open().Read(full.ToString())));
            string identity = "0:" + Guid.NewGuid().ToString("N");
            SessionState.SetString(key + ".definition.0", new JObject { ["id"] = identity, ["value"] = full["scenario"] }.ToString());
            JObject split = (JObject)full.DeepClone();
            split.Remove("scenario");
            split["_frozen_definition"] = identity;
            string saved = split.ToString();
            SessionState.SetString(key, saved);
            var restored = writer.Read(saved).ToObject<PlayScenarioRun>(JsonSerializer.Create());
            AssertRestored(Publish(restored), engine.State);
        }
    }
}

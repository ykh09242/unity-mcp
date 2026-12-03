using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using MCPForUnity.Editor.Tools.Build;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;

namespace MCPForUnityTests.EditMode.Tools
{
    public class BuildQueueCheckpointTests
    {
        private string stored;
        private bool writing;

        private BuildQueueJournal Journal(Action<string> write = null) =>
            new BuildQueueJournal(() => stored, write ?? (value => stored = value), () => writing, value => writing = value, "owned-test-project");

        [SetUp]
        public void SetUp()
        {
            stored = "";
            writing = false;
        }

        [Test]
        public void FrozenOptionsAndOriginalJobIdRoundTripAcrossNewJournal()
        {
            var options = new BuildPlayerOptions
            {
                scenes = new[] { "Assets/Original.unity" },
                target = BuildTarget.StandaloneWindows64,
                locationPathName = "Builds/Original.exe",
                extraScriptingDefines = new[] { "ORIGINAL" },
                options = BuildOptions.Development,
            };
            BuildQueueEntry entry = BuildQueueEntry.Single(new BuildJob("original-job", options.target, options.locationPathName), options);
            Journal().Save(new[] { entry });
            options.scenes[0] = "Assets/Changed.unity";
            BuildQueueEntry restored = Journal().Load()[0];
            Assert.AreEqual("original-job", restored.Id);
            Assert.AreEqual("queued", restored.Children[0].Phase);
            Assert.AreEqual("Assets/Original.unity", restored.Children[0].Options.scenes[0]);
            Assert.AreEqual("ORIGINAL", restored.Children[0].Options.extraScriptingDefines[0]);
            Assert.AreEqual("Builds/Original.exe", restored.Children[0].Options.locationPathName);
        }

        [Test]
        public void InvokedAndCancelledPhasesAreNeverMadeQueuedByReload()
        {
            var entry = BuildQueueEntry.Single(new BuildJob("same-job", BuildTarget.StandaloneWindows64, "Builds/test.exe"), new BuildPlayerOptions());
            entry.Children[0].Phase = "native_started";
            Journal().Save(new[] { entry });
            Assert.AreEqual("native_started", Journal().Load()[0].Children[0].Phase);
            entry.Children[0].Phase = "terminal";
            entry.Children[0].State = BuildJobState.Cancelled;
            Journal().Save(new[] { entry });
            Assert.AreEqual(BuildJobState.Cancelled, Journal().Load()[0].Children[0].State);
        }

        [Test]
        public void FailedWritePoisonsRecoveryEvenWhenPreviousQueuedBytesRemain()
        {
            var entry = BuildQueueEntry.Single(new BuildJob("same-job", BuildTarget.StandaloneWindows64, "Builds/test.exe"), new BuildPlayerOptions());
            Journal().Save(new[] { entry });
            string queued = stored;
            entry.Children[0].Phase = "native_started";
            Assert.Throws<IOException>(() => Journal(value => throw new IOException("controlled persistence failure")).Save(new[] { entry }));
            Assert.AreEqual(queued, stored);
            Assert.IsTrue(writing);
            Assert.Throws<InvalidDataException>(() => Journal().Load());
        }

        [Test]
        public void CorruptionOrWrongProjectNeverBecomesAnEmptyQueue()
        {
            stored = "{corrupt";
            Assert.Throws<InvalidDataException>(() => Journal().Load());
            stored = new JObject
            {
                ["version"] = 1,
                ["project"] = "another-project",
                ["entries"] = new JArray(),
            }.ToString();
            Assert.Throws<InvalidDataException>(() => Journal().Load());
        }

        [Test]
        public void ValidJsonWithDamagedPhaseDoesNotResumeAsQueued()
        {
            var entry = BuildQueueEntry.Single(new BuildJob("same-job", BuildTarget.StandaloneWindows64, "Builds/test.exe"), new BuildPlayerOptions());
            entry.Children[0].Phase = "native_started";
            Journal().Save(new[] { entry });
            stored = stored.Replace("native_started", "queued");
            Assert.Throws<InvalidDataException>(() => Journal().Load());
        }

        [Test]
        public void BatchRoundTripPreservesCompletedChildAndCurrentCursor()
        {
            var entry = BuildQueueEntry.Single(new BuildJob("first", BuildTarget.StandaloneWindows64, "Builds/one.exe"), new BuildPlayerOptions());
            entry.Id = "original-batch";
            entry.Batch = true;
            entry.CurrentIndex = 1;
            entry.Children[0].State = BuildJobState.Succeeded;
            entry.Children[0].Phase = "terminal";
            entry.Children.Add(
                BuildQueueEntry.Single(new BuildJob("second", BuildTarget.StandaloneWindows64, "Builds/two.exe"), new BuildPlayerOptions()).Children[0]
            );
            Journal().Save(new[] { entry });
            BuildQueueEntry restored = Journal().Load()[0];
            Assert.AreEqual("original-batch", restored.Id);
            Assert.AreEqual(1, restored.CurrentIndex);
            Assert.AreEqual(BuildJobState.Succeeded, restored.Children[0].State);
            Assert.AreEqual("second", restored.Children[1].JobId);
        }

        [Test]
        public void TerminalHistoryDoesNotConsumeActiveCapacity()
        {
            var entries = Enumerable.Range(0, 40).Select(index => Entry("terminal-" + index)).ToList();
            foreach (BuildQueueEntry entry in entries)
            {
                entry.Children[0].Phase = "terminal";
                entry.Children[0].State = BuildJobState.Cancelled;
            }
            entries.Add(Entry("new-active"));
            Journal().Save(entries);
            Assert.AreEqual(41, Journal().Load().Count);
        }

        [TestCase("queued")]
        [TestCase("native_started")]
        public void ActiveOrUncertainCapacityStillFailsClosed(string phase)
        {
            var entries = Enumerable.Range(0, 32).Select(index => Entry("active-" + index)).ToList();
            foreach (BuildQueueEntry entry in entries)
                entry.Children[0].Phase = phase;
            Journal().Save(entries);
            string accepted = stored;
            entries.Add(Entry("overflow"));
            Assert.Throws<InvalidDataException>(() => Journal().Save(entries));
            Assert.AreEqual(accepted, stored);
        }

        [Test]
        public void TimedStartBindingSurvivesCompactionUntilItsIssuanceWindowEnds()
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long issued = now - BuildQueueJournal.StartWindowMs + 120000;
            string id = "build-" + issued.ToString("x12") + "70008000000000000000";
            var entry = Settled(id);
            entry.RequestHash = new string('a', 64);
            entry.DeadlineUnixMs = now - 1;
            var entries = new[] { entry }.Concat(Enumerable.Range(0, BuildQueueJournal.MaxRecentTerminalEntries).Select(i => Settled("legacy-" + i)));
            var journal = Journal();
            journal.Save(entries);
            journal = Journal();
            Assert.AreEqual(BuildQueueJournal.MaxRecentTerminalEntries, journal.Load().Count);
            var retained = journal.RetainedEntry(id);
            Assert.AreEqual(entry.RequestHash, retained.RequestHash);
            Assert.AreEqual(issued + BuildQueueJournal.StartWindowMs, retained.DeadlineUnixMs);
        }

        [Test]
        public void CompactedTerminalParentAndChildIdsRemainExactAfterReload()
        {
            var entries = Enumerable.Range(0, 80).Select(index => Settled("terminal-" + index)).ToList();
            entries[0].Batch = true;
            entries[0].Id = "original-batch";
            var journal = Journal();
            var retained = journal.Save(entries);
            Assert.AreEqual(BuildQueueJournal.MaxRecentTerminalEntries, retained.Count);
            journal = Journal();
            retained = journal.Load();
            Assert.IsTrue(journal.ContainsRetainedId("original-batch"));
            Assert.IsTrue(journal.ContainsRetainedId("terminal-0"));
            Assert.IsFalse(journal.ContainsRetainedId("new-job"));
            Assert.Throws<InvalidDataException>(() => journal.Save(retained.Concat(new[] { Entry("original-batch") })));
            Assert.Throws<InvalidDataException>(() => journal.Save(retained.Concat(new[] { Entry("terminal-0") })));
        }

        [Test]
        public void AdmissionReservesHistoryCapacityForCompletion()
        {
            var journal = Journal();
            var entries = Enumerable.Range(0, BuildQueueJournal.MaxHistoryEntries - 1).Select(index => Settled("terminal-" + index)).ToList();
            entries.Add(Entry("last-admitted"));
            entries = journal.Save(entries);
            BuildQueueEntry active = entries.Single(entry => entry.Id == "last-admitted");
            active.Children[0].Phase = "terminal";
            active.Children[0].State = BuildJobState.Failed;
            active.CurrentIndex = 1;
            Assert.DoesNotThrow(() => entries = journal.Save(entries));
            string accepted = stored;
            StringAssert.Contains(
                "history capacity",
                Assert.Throws<InvalidDataException>(() => journal.Save(entries.Concat(new[] { Entry("overflow") }))).Message
            );
            Assert.AreEqual(accepted, stored);
        }

        [Test]
        public void ByteCapacityRejectsAdmissionWithoutReplacingAcceptedCheckpoint()
        {
            var journal = Journal();
            var entries = journal.Save(new[] { Entry("accepted") });
            string accepted = stored;
            BuildQueueEntry oversized = Entry("oversized");
            oversized.Children[0].OutputPath = new string('x', 1048576);
            Assert.Throws<InvalidDataException>(() => journal.Save(entries.Concat(new[] { oversized })));
            Assert.AreEqual(accepted, stored);
            Assert.IsFalse(writing);
        }

        [Test]
        public void AdmissionLeavesRoomForTerminalMetadataOrPreservesPreviousBytes()
        {
            var journal = Journal();
            var accepted = journal.Save(new[] { Entry("accepted") }, admitting: true);
            string previous = stored;
            var candidate = Entry("candidate");
            candidate.Children[0].Options.scenes = new[] { "" };
            var next = accepted.Concat(new[] { candidate }).ToArray();
            journal.Save(next);
            candidate.Children[0].Options.scenes[0] = new string('s', 1048576 - Encoding.UTF8.GetByteCount(stored));
            journal.Save(next); // A dense checkpoint that an older release could accept.
            stored = previous;
            Assert.Throws<InvalidDataException>(() => Journal().Save(next, admitting: true));
            Assert.AreEqual(previous, stored);
            Assert.IsFalse(writing);
        }

        [Test]
        public void BytePressureRetiresSettledDetailsButKeepsBothIdsAndTheNewReservation()
        {
            var journal = Journal();
            BuildQueueEntry old = Settled("old-child");
            old.Batch = true;
            old.Id = "old-parent";
            journal.Save(new[] { old });
            old.Children[0].OutputPath = new string('x', 1048576 - Encoding.UTF8.GetByteCount(stored));
            var recent = journal.Save(new[] { old });
            journal.Save(recent.Concat(new[] { Entry("next") }), admitting: true);

            var reloaded = Journal();
            Assert.AreEqual("next", reloaded.Load().Single().Id);
            Assert.IsTrue(reloaded.ContainsRetainedId("old-parent"));
            Assert.IsTrue(reloaded.ContainsRetainedId("old-child"));
            Assert.IsFalse(writing);
        }

        [Test]
        public void LegacyFullBatchCanRecordFailureWhilePreservingRemainingFrozenOptions()
        {
            var batch = Entry("first");
            batch.Id = "batch-full";
            batch.Batch = true;
            for (int i = 1; i < 64; i++)
                batch.Children.Add(Entry("child-" + i).Children[0]);
            foreach (BuildQueueChild child in batch.Children)
                child.Options.scenes = Enumerable.Repeat("Assets/" + new string('s', 140) + ".unity", 100).ToArray();
            batch.Children[0].Phase = "native_started";
            var journal = Journal();
            journal.Save(new[] { batch });
            batch.Children[0].Options.scenes[0] += new string('s', 1048576 - Encoding.UTF8.GetByteCount(stored));
            journal.Save(new[] { batch });
            Assert.AreEqual(1048576, Encoding.UTF8.GetByteCount(stored));

            batch = Journal().Load().Single();
            BuildQueueChild first = batch.Children[0];
            first.State = BuildJobState.Failed;
            first.Phase = "terminal";
            first.Error = new string('\u0001', 8192);
            first.ReportId = "br-" + new string('f', 32);
            first.CompletedAt = DateTime.UtcNow;
            batch.CurrentIndex = 1;
            journal.Save(new[] { batch });
            BuildQueueEntry recovered = Journal().Load().Single();
            Assert.AreEqual(1, recovered.CurrentIndex);
            Assert.AreEqual("terminal", recovered.Children[0].Phase);
            Assert.AreEqual(first.ReportId, recovered.Children[0].ReportId);
            Assert.AreEqual(BuildJobState.Failed, recovered.Children[0].State);
            Assert.IsNotEmpty(recovered.Children[0].Error);
            Assert.AreEqual("queued", recovered.Children[1].Phase);
            CollectionAssert.AreEqual(batch.Children[1].Options.scenes, recovered.Children[1].Options.scenes);
            Assert.LessOrEqual(Encoding.UTF8.GetByteCount(stored), 1048576);
            Assert.IsFalse(writing);
        }

        [Test]
        public void VersionOneCheckpointMigratesWithoutChangingDeadlineOrNativePhase()
        {
            BuildQueueEntry entry = Entry("legacy");
            entry.Children[0].Phase = "native_started";
            Journal().Save(new[] { entry });
            JObject old = JObject.Parse(stored);
            old["version"] = 1;
            old.Remove("history");
            using (SHA256 hash = SHA256.Create())
                old["sha256"] = BitConverter
                    .ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(old["entries"].ToString(Formatting.None))))
                    .Replace("-", "")
                    .ToLowerInvariant();
            stored = old.ToString(Formatting.None);
            var journal = Journal();
            var restored = journal.Load();
            Assert.AreEqual(entry.DeadlineUnixMs, restored[0].DeadlineUnixMs);
            Assert.AreEqual("native_started", restored[0].Children[0].Phase);
            journal.Save(restored);
            Assert.AreEqual(2, (int)JObject.Parse(stored)["version"]);
        }

        [Test]
        public void BatchReportMetadataAndProfileManifestRoundTrip()
        {
            BuildQueueEntry entry = Settled("batch-report");
            entry.Batch = true;
            entry.ReportId = "br-original";
            entry.ReportPersistenceError = "build_report_persistence_unavailable";
            entry.Children[0].Options.assetBundleManifestPath = "Builds/bundles.manifest";
            Journal().Save(new[] { entry });
            BuildQueueEntry restored = Journal().Load()[0];
            Assert.AreEqual(entry.ReportId, restored.ReportId);
            Assert.AreEqual(entry.ReportPersistenceError, restored.ReportPersistenceError);
            Assert.AreEqual("Builds/bundles.manifest", restored.Children[0].Options.assetBundleManifestPath);
        }

        private static BuildQueueEntry Settled(string id)
        {
            BuildQueueEntry entry = Entry(id);
            entry.CurrentIndex = 1;
            entry.Children[0].Phase = "terminal";
            entry.Children[0].State = BuildJobState.Succeeded;
            return entry;
        }

        private static BuildQueueEntry Entry(string id) =>
            BuildQueueEntry.Single(
                new BuildJob(id, BuildTarget.StandaloneWindows64, "Builds/test.exe"),
                new BuildPlayerOptions { scenes = Array.Empty<string>() }
            );
    }
}

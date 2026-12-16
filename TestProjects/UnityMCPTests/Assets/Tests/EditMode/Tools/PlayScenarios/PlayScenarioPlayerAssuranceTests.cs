using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using MCPForUnity.Editor.Services.PlayScenarios;
using MCPForUnity.Runtime.PlayScenarios;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace MCPForUnityTests
{
    public sealed class PlayScenarioPlayerAssuranceTests
    {
        private string directory;

        [SetUp]
        public void SetUp()
        {
            directory = Path.Combine(Path.GetTempPath(), "MCPPlayerAssurance_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }

        private static PlayScenarioDefinition Definition() =>
            PlayScenarioDefinition.Parse(
                new JObject
                {
                    ["name"] = "player-assurance",
                    ["setup_steps"] = new JArray(
                        new JObject
                        {
                            ["name"] = "load",
                            ["action"] = "load_scene",
                            ["scene"] = "Assets/Unit.unity",
                        }
                    ),
                    ["steps"] = new JArray(
                        new JObject
                        {
                            ["name"] = "ready",
                            ["action"] = "wait_state",
                            ["state_id"] = "unit-ready",
                            ["state_equals"] = true,
                        }
                    ),
                }
            );

        private static JObject Manifest() => PlayScenarioPlayerBundle.Create(Definition(), "6000.0.69f1", "1.0.0", new string('a', 32), "build-label");

        private static JObject Request(JObject manifest) =>
            new JObject
            {
                ["schema_version"] = manifest["schema_version"],
                ["job_id"] = new string('b', 32),
                ["scenario_name"] = manifest["scenario_name"],
                ["definition_hash"] = manifest["definition_hash"],
                ["repeat_count"] = 2,
                ["timeout_seconds"] = 60,
                ["source_revision"] = "run-label",
                ["build_id"] = manifest["build_id"],
                ["build_source_revision"] = manifest["build_source_revision"],
                ["payload_hash"] = new string('c', 64),
            };

        [Test]
        public void VersionTwoOutputMustBeOutsideBuildBeforeFailureEvidenceCanBeWritten()
        {
            string build = Path.Combine(directory, "build");
            string child = Path.Combine(build, "run");
            string external = Path.Combine(directory, "build-other");
            Directory.CreateDirectory(child);
            Directory.CreateDirectory(external);

            Assert.IsFalse(PlayScenarioPlayerFiles.CanWriteRunDirectory(build, build, 2));
            Assert.IsFalse(PlayScenarioPlayerFiles.CanWriteRunDirectory(build, child, 2));
            Assert.IsTrue(PlayScenarioPlayerFiles.CanWriteRunDirectory(build, external, 2));
            Assert.IsTrue(PlayScenarioPlayerFiles.CanWriteRunDirectory(build, child, 1));
        }

        [Test]
        public void VersionTwoBindsBuildIdentitySeparatelyFromRunLabel()
        {
            JObject manifest = Manifest();
            PlayScenarioPlayerBundle bundle = PlayScenarioPlayerBundle.Parse(manifest.ToString());
            JObject request = Request(manifest);
            PlayScenarioPlayerRequest.Parse(request.ToString()).ValidateBundle(bundle);
            foreach (string field in new[] { "build_id", "build_source_revision" })
            {
                JObject wrong = (JObject)request.DeepClone();
                wrong[field] = field == "build_id" ? new string('d', 32) : "other-build";
                Assert.Throws<ArgumentException>(() => PlayScenarioPlayerRequest.Parse(wrong.ToString()).ValidateBundle(bundle));
            }
            request.Remove("build_source_revision");
            Assert.Throws<ArgumentException>(() => PlayScenarioPlayerRequest.Parse(request.ToString()));
            manifest["build_source_revision"] = null;
            bundle = PlayScenarioPlayerBundle.Parse(manifest.ToString());
            request = Request(manifest);
            PlayScenarioPlayerRequest parsed = PlayScenarioPlayerRequest.Parse(request.ToString());
            parsed.ValidateBundle(bundle);
            var report = new JObject { ["reproduction"] = new JObject() };
            parsed.AddReproduction(report, bundle);
            Assert.That(report["reproduction"]["build_source_revision"].Type, Is.EqualTo(JTokenType.Null));
            Assert.That(JObject.Parse(report.ToString())["reproduction"]["build_source_revision"].Type, Is.EqualTo(JTokenType.Null));
            Assert.That((string)report["reproduction"]["payload_verification"], Is.EqualTo("launcher_admission"));
            Assert.That((bool?)report["reproduction"]["batch_mode"], Is.EqualTo(UnityEngine.Application.isBatchMode));
        }

        [Test]
        public void PlayerRequestRetainsTheFullLongRunPolicy()
        {
            var manifest = Manifest();
            var request = Request(manifest);
            request["timeout_seconds"] = 86400;
            var parsed = PlayScenarioPlayerRequest.Parse(request.ToString());
            parsed.ValidateBundle(PlayScenarioPlayerBundle.Parse(manifest.ToString()));
            Assert.AreEqual(86400, parsed.TimeoutSeconds);
        }

        [Test]
        public void LegacyVersionCannotPromoteItselfToVerifiedPayload()
        {
            JObject manifest = Manifest();
            manifest["schema_version"] = 1;
            manifest.Remove("build_id");
            manifest.Remove("build_source_revision");
            PlayScenarioPlayerBundle bundle = PlayScenarioPlayerBundle.Parse(manifest.ToString());
            JObject request = Request(manifest);
            request.Remove("build_id");
            request.Remove("build_source_revision");
            request.Remove("payload_hash");
            PlayScenarioPlayerRequest parsed = PlayScenarioPlayerRequest.Parse(request.ToString());
            parsed.ValidateBundle(bundle);
            var report = new JObject { ["reproduction"] = new JObject() };
            parsed.AddReproduction(report, bundle);
            Assert.That((string)report["reproduction"]["payload_verification"], Is.EqualTo("unverified_legacy"));
            Assert.That((bool?)report["reproduction"]["batch_mode"], Is.EqualTo(UnityEngine.Application.isBatchMode));
            foreach (string field in new[] { "build_id", "build_source_revision", "payload_hash" })
            {
                Assert.That(report["reproduction"][field].Type, Is.EqualTo(JTokenType.Null));
                Assert.That(JObject.Parse(report.ToString())["reproduction"][field].Type, Is.EqualTo(JTokenType.Null));
            }
            request["payload_hash"] = new string('c', 64);
            Assert.Throws<ArgumentException>(() => PlayScenarioPlayerRequest.Parse(request.ToString()));
            manifest["build_id"] = new string('a', 32);
            Assert.Throws<ArgumentException>(() => PlayScenarioPlayerBundle.Parse(manifest.ToString()));
        }

        [Test]
        public void InventoryIncludesAllOutputAndRejectsTamperExtraAndMissingFiles()
        {
            File.WriteAllText(Path.Combine(directory, "player.exe"), "exe");
            Directory.CreateDirectory(Path.Combine(directory, "Data"));
            string data = Path.Combine(directory, "Data", "debug.pdb");
            File.WriteAllText(data, "debug");
            JObject manifest = Manifest();
            PlayScenarioPlayerPayload.Attach(manifest, directory);
            Assert.That(((JArray)manifest["payload_inventory"]).Count, Is.EqualTo(2));
            PlayScenarioPlayerPayload.Verify(directory, manifest);
            File.WriteAllText(Path.Combine(directory, PlayScenarioPlayerBundle.ManifestName), manifest.ToString());
            PlayScenarioPlayerPayload.Verify(directory, manifest);
            File.WriteAllText(data, "changed");
            Assert.Throws<IOException>(() => PlayScenarioPlayerPayload.Verify(directory, manifest));
            File.WriteAllText(data, "debug");
            string extra = Path.Combine(directory, "extra.txt");
            File.WriteAllText(extra, "extra");
            Assert.Throws<IOException>(() => PlayScenarioPlayerPayload.Verify(directory, manifest));
            File.Delete(extra);
            File.Delete(data);
            Assert.Throws<IOException>(() => PlayScenarioPlayerPayload.Verify(directory, manifest));
        }

        [Test]
        public void LargePayloadIncludesEveryFileAndRoundTripsItsManifest()
        {
            for (int index = 0; index < 1025; index++)
                File.WriteAllText(Path.Combine(directory, "data-" + index.ToString("D5") + ".bin"), "x");
            var manifest = Manifest();
            PlayScenarioPlayerPayload.Attach(manifest, directory);
            Assert.AreEqual(1025, ((JArray)manifest["payload_inventory"]).Count);
            PlayScenarioPlayerPayload.Verify(directory, manifest);
            Assert.DoesNotThrow(() => PlayScenarioPlayerBundle.Parse(manifest.ToString()));
            File.WriteAllText(Path.Combine(directory, "data-01024.bin"), "y");
            Assert.Throws<IOException>(() => PlayScenarioPlayerPayload.Verify(directory, manifest));
        }

        [Test]
        public void LargeInventoryAndBuildBytesRoundTripWithoutReadingPayloadBodies()
        {
            var manifest = Manifest();
            var inventory = new JArray();
            for (int index = 0; index < 5000; index++)
                inventory.Add(
                    new JObject
                    {
                        ["path"] = "Data/" + new string('a', 200) + index.ToString("D5"),
                        ["size_bytes"] = index == 0 ? 20L * 1024 * 1024 * 1024 : 0,
                        ["sha256"] = new string('a', 64),
                    }
                );
            string json = PlayScenarioPlayerBundle.CanonicalJson(inventory);
            Assert.Greater(Encoding.UTF8.GetByteCount(json), 1024 * 1024);
            manifest["payload_inventory"] = inventory;
            manifest["payload_inventory_json"] = json;
            manifest["payload_hash"] = PlayScenarioPlayerPayload.HashText(json);
            Assert.DoesNotThrow(() => PlayScenarioPlayerBundle.Parse(manifest.ToString()));
        }

        [TestCase("../outside")]
        [TestCase("Data/../outside")]
        [TestCase("scenario-bundle.json")]
        [TestCase("CON.txt")]
        [TestCase("Data/alias.")]
        [TestCase("Data/alias ")]
        [TestCase(".env.local")]
        [TestCase("Data/invalid\u007f")]
        public void ManifestRejectsInvalidOrSelfReferencingInventory(string path)
        {
            var manifest = Manifest();
            var inventory = new JArray(
                new JObject
                {
                    ["path"] = path,
                    ["size_bytes"] = 1,
                    ["sha256"] = new string('a', 64),
                }
            );
            string json = PlayScenarioPlayerBundle.CanonicalJson(inventory);
            manifest["payload_inventory"] = inventory;
            manifest["payload_inventory_json"] = json;
            manifest["payload_hash"] = PlayScenarioPlayerPayload.HashText(json);
            Assert.Throws<ArgumentException>(() => PlayScenarioPlayerPayload.ValidateManifest(manifest));
        }

        [Test]
        public void ManifestAcceptsOrdinaryFolderNamesWithoutReadingFiles()
        {
            var manifest = Manifest();
            var inventory = new JArray(
                new JObject
                {
                    ["path"] = "Assets/Resources/GameData/never-read.json",
                    ["size_bytes"] = 1,
                    ["sha256"] = new string('a', 64),
                }
            );
            string json = PlayScenarioPlayerBundle.CanonicalJson(inventory);
            manifest["payload_inventory"] = inventory;
            manifest["payload_inventory_json"] = json;
            manifest["payload_hash"] = PlayScenarioPlayerPayload.HashText(json);
            Assert.DoesNotThrow(() => PlayScenarioPlayerPayload.ValidateManifest(manifest));
        }

        [Test]
        public void InventoryRejectsHashMismatchAndBoundsDiscoveredDirectories()
        {
            File.WriteAllText(Path.Combine(directory, "player.exe"), "exe");
            JObject manifest = Manifest();
            PlayScenarioPlayerPayload.Attach(manifest, directory);
            manifest["payload_hash"] = new string('0', 64);
            Assert.Throws<ArgumentException>(() => PlayScenarioPlayerPayload.ValidateManifest(manifest));
            for (int index = 0; index < 100; index++)
                Directory.CreateDirectory(Path.Combine(directory, index.ToString()));
            Assert.Throws<IOException>(() => PlayScenarioPlayerPayload.Inventory(directory, 100));
        }

        [Test]
        public void ProgressStartsWithoutLivenessThenThrottlesCompletedLoopSnapshots()
        {
            JObject manifest = Manifest();
            PlayScenarioPlayerBundle bundle = PlayScenarioPlayerBundle.Parse(manifest.ToString());
            PlayScenarioPlayerRequest request = PlayScenarioPlayerRequest.Parse(Request(manifest).ToString());
            PlayScenarioRun run = PlayScenarioEngine.Create(bundle.Definition, request.JobId, 2, 60, 1000);
            run.Steps[0].Detail = new string('x', 1000);
            var progress = new PlayScenarioPlayerProgress(directory, request, bundle, 42);
            progress.PublishInitial(run);
            string path = Path.Combine(directory, "progress.json");
            JObject initial = JObject.Parse(File.ReadAllText(path));
            Assert.That((long)initial["sequence"], Is.Zero);
            Assert.That((long)initial["main_loop_sequence"], Is.Zero);
            Assert.That((long)initial["heartbeat_unix_ms"], Is.Zero);
            Assert.That(progress.PublishMainLoop(run, 1, 1001, 1), Is.True);
            string first = File.ReadAllText(path);
            Assert.That(progress.PublishMainLoop(run, 2, 1002, 2), Is.False);
            Assert.That(File.ReadAllText(path), Is.EqualTo(first));
            Assert.That(progress.PublishMainLoop(run, 3, 2001, 1001), Is.True);
            JObject latest = JObject.Parse(File.ReadAllText(path));
            Assert.That((long)latest["sequence"], Is.EqualTo(2));
            Assert.That((long)latest["main_loop_sequence"], Is.EqualTo(3));
            Assert.That((int)latest["process_id"], Is.EqualTo(42));
            Assert.That((string)latest["build_id"], Is.EqualTo(bundle.BuildId));
            Assert.That(((string)latest["last_observation"]).Length, Is.EqualTo(512));
            Assert.That(new FileInfo(path).Length, Is.LessThanOrEqualTo(PlayScenarioPlayerProgress.Limit));
            Assert.Throws<InvalidOperationException>(() => progress.PublishMainLoop(run, 3, 2002, 1002));
            Assert.Throws<InvalidOperationException>(() => progress.PublishMainLoop(run, 4, 2002, 1000));
            Assert.That(run.QueryCounts.TargetSearches, Is.Zero);
        }

        [TestCase(true)]
        [TestCase(false)]
        [Platform("Win")]
        public void SharingConflictsAreBoundedAndPreserveTheLastSnapshot(bool transient)
        {
            string path = Path.Combine(directory, "progress.json");
            File.WriteAllText(path, "old");
            using (var reader = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (transient)
                {
                    var release = new Thread(() =>
                    {
                        Thread.Sleep(12);
                        reader.Close();
                    });
                    release.Start();
                    try
                    {
                        PlayScenarioPlayerFiles.ReplaceExisting(path, "new", 128);
                    }
                    finally
                    {
                        Assert.IsTrue(release.Join(3000));
                    }
                }
                else
                    Assert.Throws<IOException>(() => PlayScenarioPlayerFiles.ReplaceExisting(path, "new", 128));
            }
            Assert.AreEqual(transient ? "new" : "old", File.ReadAllText(path));
            Assert.IsFalse(File.Exists(path + ".tmp"));
        }

        private sealed class ProgressHost : IPlayScenarioHost
        {
            public PlayScenarioObservation Evaluate(PlayScenarioStep step, bool firstPoll) => new PlayScenarioObservation(true, "Observed " + step.Name);

            public void Release() { }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ProgressTracksSettlingStepUntilCleanupOrNextIteration(bool withCleanup)
        {
            var definition = new JObject
            {
                ["name"] = "progress",
                ["completion_stable_ms"] = 2000,
                ["steps"] = new JArray(
                    new JObject
                    {
                        ["name"] = "load",
                        ["action"] = "load_scene",
                        ["scene"] = "Assets/Unit.unity",
                    },
                    new JObject
                    {
                        ["name"] = "main ready",
                        ["action"] = "wait_scene",
                        ["scene"] = "Assets/Unit.unity",
                    }
                ),
            };
            if (withCleanup)
                definition["cleanup_steps"] = new JArray(
                    new JObject
                    {
                        ["name"] = "cleanup ready",
                        ["action"] = "wait_scene",
                        ["scene"] = "Assets/Unit.unity",
                    }
                );
            var manifest = PlayScenarioPlayerBundle.Create(
                PlayScenarioDefinition.Parse(definition),
                "6000.0.69f1",
                "1.0.0",
                new string('a', 32),
                "build-label"
            );
            var bundle = PlayScenarioPlayerBundle.Parse(manifest.ToString());
            var request = PlayScenarioPlayerRequest.Parse(Request(manifest).ToString());
            var run = PlayScenarioEngine.Create(bundle.Definition, request.JobId, 2, 60, 1000);
            var engine = new PlayScenarioEngine(run, new ProgressHost());
            var progress = new PlayScenarioPlayerProgress(directory, request, bundle, 42);
            progress.PublishInitial(run);
            engine.EnteredPlayMode();
            int loop = 0;

            void Tick(string phase, int iteration, string stage, int index, string detail)
            {
                loop++;
                long elapsed = loop * 1000L;
                engine.Tick(1000 + elapsed, true);
                Assert.IsTrue(progress.PublishMainLoop(run, loop, 1000 + elapsed, elapsed));
                var snapshot = JObject.Parse(File.ReadAllText(Path.Combine(directory, "progress.json")));
                Assert.AreEqual(phase, (string)snapshot["phase"]);
                Assert.AreEqual(iteration, (int)snapshot["iteration"]);
                Assert.AreEqual(stage, (string)snapshot["stage"]);
                Assert.AreEqual(index, (int)snapshot["step_index"]);
                Assert.AreEqual(detail, (string)snapshot["last_observation"]);
            }

            for (int iteration = 1; iteration <= 2; iteration++)
            {
                Tick("executing", iteration, "main", 1, "");
                Tick("settling", iteration, "main", 1, "Observed main ready");
                Tick("settling", iteration, "main", 1, "Observed main ready");
                if (withCleanup)
                    Tick("cleaning", iteration, "cleanup", 0, "");
                if (iteration == 1)
                    Tick("executing", 2, "main", 0, "");
                else
                    Tick("finished", 2, withCleanup ? "cleanup" : "main", withCleanup ? 0 : 1, withCleanup ? "Observed cleanup ready" : "Observed main ready");
            }
            Assert.AreEqual("succeeded", run.Status);
        }

        // Windows replacement can briefly deny a new reader handle. Retry only opening,
        // at most three attempts within 50 ms; reading and JSON validation are never retried.
        private static FileStream OpenProgressSnapshot(string path)
        {
            var deadline = Stopwatch.StartNew();
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                }
                catch (IOException error)
                {
                    int code = error.HResult & 0xffff;
                    if (
                        Environment.OSVersion.Platform != PlatformID.Win32NT
                        || attempt >= 2
                        || deadline.ElapsedMilliseconds >= 40
                        || (code != 2 && code != 32 && code != 33)
                    )
                        throw;
                    Thread.Sleep(10);
                    if (deadline.ElapsedMilliseconds >= 50)
                        throw;
                }
            }
        }

        [Test]
        public void DiagnosticReaderDoesNotRetryMalformedJson()
        {
            string path = Path.Combine(directory, "progress.json");
            File.WriteAllText(path, "{invalid");
            using (var stream = OpenProgressSnapshot(path))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
                Assert.Throws<Newtonsoft.Json.JsonReaderException>(() => JObject.Parse(reader.ReadToEnd()));
        }

        [Test]
        public void AtomicReplacementWorksWithConcurrentShareDeleteReaderAndPreservesEvidenceOnFailure()
        {
            string path = Path.Combine(directory, "progress.json");
            PlayScenarioPlayerFiles.WriteNew(path, "{\"sequence\":0}", 1024);
            Exception readerError = null;
            int reads = 0;
            using (var stop = new CancellationTokenSource())
            using (var snapshotOpened = new AutoResetEvent(false))
            using (var replacementPublished = new AutoResetEvent(false))
            using (var snapshotRead = new AutoResetEvent(false))
            {
                var readerThread = new Thread(() =>
                {
                    try
                    {
                        for (int index = 1; index <= 64 && !stop.IsCancellationRequested; index++)
                        {
                            using (var stream = OpenProgressSnapshot(path))
                            using (var reader = new StreamReader(stream, Encoding.UTF8))
                            {
                                // The writer replaces the path while this old snapshot handle remains open.
                                snapshotOpened.Set();
                                if (!replacementPublished.WaitOne(3000))
                                    throw new TimeoutException("The writer did not publish its bounded replacement.");
                                if (stop.IsCancellationRequested)
                                    return;
                                JObject snapshot = JObject.Parse(reader.ReadToEnd());
                                Assert.That((int)snapshot["sequence"], Is.EqualTo(index - 1));
                                Interlocked.Increment(ref reads);
                            }
                            snapshotRead.Set();
                        }
                    }
                    catch (Exception error)
                    {
                        readerError = error;
                        snapshotOpened.Set();
                        snapshotRead.Set();
                    }
                })
                {
                    IsBackground = true,
                };
                bool readerJoined = false;
                readerThread.Start();
                try
                {
                    for (int index = 1; index <= 64; index++)
                    {
                        Assert.That(snapshotOpened.WaitOne(3000), Is.True, "The reader must own the prior snapshot before replacement.");
                        Assert.That(readerError, Is.Null);
                        PlayScenarioPlayerFiles.ReplaceExisting(path, "{\"sequence\":" + index + "}", 1024);
                        replacementPublished.Set();
                        Assert.That(snapshotRead.WaitOne(3000), Is.True, "The reader must validate the unchanged old handle after replacement.");
                        Assert.That(readerError, Is.Null);
                    }
                }
                finally
                {
                    stop.Cancel();
                    replacementPublished.Set();
                    snapshotOpened.Set();
                    snapshotRead.Set();
                    readerJoined = readerThread.Join(3000);
                }
                Assert.That(readerJoined, Is.True);
            }
            Assert.That(readerError, Is.Null);
            Assert.That(reads, Is.EqualTo(64));
            UnityEngine.Debug.Log(
                "PLAYER_PROGRESS_ATOMIC_READER_VALID_READS:" + reads + ";final_sequence:" + (int)JObject.Parse(File.ReadAllText(path))["sequence"]
            );
            Assert.That((int)JObject.Parse(File.ReadAllText(path))["sequence"], Is.EqualTo(64));
            File.WriteAllText(path + ".tmp", "other-owned-evidence");
            Assert.Throws<IOException>(() => PlayScenarioPlayerFiles.ReplaceExisting(path, "{}", 1024));
            Assert.That(File.ReadAllText(path + ".tmp"), Is.EqualTo("other-owned-evidence"));
            Assert.That((int)JObject.Parse(File.ReadAllText(path))["sequence"], Is.EqualTo(64));
        }
    }
}

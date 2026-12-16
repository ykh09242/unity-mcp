using System;
using System.IO;
using System.Reflection;
using MCPForUnity.Editor.Services.PlayScenarios;
using MCPForUnity.Editor.Tools.Build;
using MCPForUnity.Runtime.PlayScenarios;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MCPForUnityTests
{
    public sealed class PlayScenarioPlayerTests
    {
        [TestCase(true)]
        [TestCase(false)]
        public void RetainedNativeOwnerBlocksSavedAndFrozenBuildsBeforeMutation(bool buildOwner)
        {
            const string buildKey = "MCPForUnity.Build.NativeOwnerV1";
            const string testKey = "MCPForUnity.TestRunner.RetiredRunJobId";
            bool previousBuild = SessionState.GetBool(buildKey, false);
            string previousTest = SessionState.GetString(testKey, "");
            string output = Path.Combine(Path.GetTempPath(), "mcp-fenced-player-" + Guid.NewGuid().ToString("N"));
            if (BuildRunner.HasNativeOwner || previousBuild || !string.IsNullOrEmpty(previousTest))
                Assert.Ignore("This test requires an unowned build and recovery state.");
            try
            {
                if (buildOwner)
                    SessionState.SetBool(buildKey, true);
                else
                    SessionState.SetString(testKey, Guid.NewGuid().ToString("N"));
                var saved = Assert.Throws<InvalidOperationException>(() => PlayScenarioPlayerBuild.Build("does-not-exist", output));
                var frozen = Assert.Throws<InvalidOperationException>(() => PlayScenarioPlayerBuild.BuildFrozen(null, Array.Empty<string>(), output));
                StringAssert.Contains("recovery_required", saved.Message);
                StringAssert.Contains("recovery_required", frozen.Message);
                Assert.IsFalse(Directory.Exists(output));
                Assert.IsFalse(BuildRunner.HasNativeOwner);
                Assert.AreEqual(buildOwner, BuildRunner.NativeRecoveryRequired);
                Assert.AreEqual(!buildOwner, !string.IsNullOrEmpty(SessionState.GetString(testKey, "")));
            }
            finally
            {
                SessionState.SetBool(buildKey, previousBuild);
                SessionState.SetString(testKey, previousTest);
            }
        }

        [Test]
        public void PlayerBuildRejectsUnsavedChangesInItsOwnSceneOnly()
        {
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            string path = "Assets/ScenarioBuild_" + Guid.NewGuid().ToString("N") + ".unity";
            try
            {
                Assert.IsTrue(EditorSceneManager.SaveScene(scene, path));
                var check = typeof(PlayScenarioPlayerBuild).GetMethod("EnsureEditorReady", BindingFlags.NonPublic | BindingFlags.Static);
                check.Invoke(null, new object[] { new[] { path } });
                EditorSceneManager.MarkSceneDirty(scene);
                check.Invoke(null, new object[] { new[] { "Assets/Unrelated.unity" } });
                var error = Assert.Throws<TargetInvocationException>(() => check.Invoke(null, new object[] { new[] { path } }));
                StringAssert.Contains(path, error.InnerException.Message);
                Assert.IsTrue(scene.isDirty);
            }
            finally
            {
                EditorSceneManager.CloseScene(scene, true);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [Test]
        public void LargeLoadedSceneKeepsLateTargetsAndCompleteMetrics()
        {
            Scene previous = SceneManager.GetActiveScene();
            Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            SceneManager.SetActiveScene(scene);
            var host = new PlayScenarioPlayerHost(Array.Empty<string>());
            try
            {
                for (int index = 0; index < 100001; index++)
                    new GameObject(index == 100000 ? "late-large-target" : "filler");
                var matches = PlayScenarioObjectCondition.Resolve(scene, new[] { "late-large-target" });
                Assert.That(matches.Count, Is.EqualTo(1));
                var result = host.Evaluate(new PlayScenarioStep { Action = "wait_object", Target = "late-large-target" }, true);
                Assert.That(result.Ready, Is.True, result.Detail);
                Assert.That(host.CaptureQueryCounts().HierarchyVisits, Is.EqualTo(100001));
                var metrics = host.CaptureMetrics(1, 0);
                Assert.That(metrics.ObjectCount, Is.GreaterThanOrEqualTo(100001));
                var editorMetrics = UnityPlayScenarioDiagnostics.CaptureMetrics(1, 0, 0);
                Assert.That(editorMetrics.ObjectCount, Is.GreaterThanOrEqualTo(100001), editorMetrics.Error);
            }
            finally
            {
                host.Release();
                SceneManager.SetActiveScene(previous);
                EditorSceneManager.CloseScene(scene, true);
            }
        }

        [Test]
        public void LargePlayerSceneInventoryKeepsEveryRequiredScene()
        {
            var steps = new JArray();
            for (int index = 0; index < 128; index++)
                steps.Add(
                    new JObject
                    {
                        ["name"] = "scene-" + index,
                        ["action"] = "load_scene",
                        ["scene"] = "Assets/scene-" + index + ".unity",
                    }
                );
            var definition = PlayScenarioDefinition.Parse(new JObject { ["name"] = "large-player", ["steps"] = steps });
            var manifest = PlayScenarioPlayerBundle.Create(definition, "fixture", "fixture");
            var parsed = PlayScenarioPlayerBundle.Parse(manifest.ToString());
            Assert.That(parsed.ScenePaths.Length, Is.EqualTo(128));
            Assert.That(parsed.ScenePaths, Does.Contain("Assets/scene-127.unity"));
        }

        private static PlayScenarioDefinition Definition() =>
            PlayScenarioDefinition.Parse(
                new JObject
                {
                    ["name"] = "player-unit",
                    ["steps"] = new JArray(
                        new JObject
                        {
                            ["name"] = "load",
                            ["action"] = "load_scene",
                            ["scene"] = "Assets/PlayerUnit.unity",
                        }
                    ),
                }
            );

        private static JObject Request() =>
            new JObject
            {
                ["schema_version"] = 1,
                ["job_id"] = new string('a', 32),
                ["scenario_name"] = "player-unit",
                ["definition_hash"] = new string('b', 64),
                ["repeat_count"] = 2,
                ["timeout_seconds"] = 60,
            };

        [Test]
        public void ControlledReplayRequiresOneVerifiedSeededRunWithBoundedFrameDelay()
        {
            JObject request = Request();
            request["repeat_count"] = 1;
            request["replay_seed"] = int.MinValue;
            request["start_delay_frames"] = 120;
            Assert.Throws<ArgumentException>(() => PlayScenarioPlayerRequest.Parse(request.ToString()));
            request["schema_version"] = 2;
            request["build_id"] = new string('c', 32);
            request["build_source_revision"] = "trial-source";
            request["payload_hash"] = new string('d', 64);
            var parsed = PlayScenarioPlayerRequest.Parse(request.ToString());
            Assert.AreEqual(int.MinValue, parsed.ReplaySeed);
            Assert.AreEqual(120, parsed.StartDelayFrames);
            var early = new JObject();
            parsed.AddReproduction(early, null, false, 7);
            Assert.AreEqual(int.MinValue, (int)early["reproduction"]["requested_replay_seed"]);
            Assert.AreEqual(120, (int)early["reproduction"]["requested_start_delay_frames"]);
            Assert.IsFalse((bool)early["reproduction"]["replay_seed_applied"]);
            Assert.AreEqual(7, (int)early["reproduction"]["start_delay_frames"]);
            Assert.IsNull(early["reproduction"]["replay_seed"]);
            var started = new JObject();
            parsed.AddReproduction(started, null, true, 120);
            Assert.IsTrue((bool)started["reproduction"]["replay_seed_applied"]);
            Assert.AreEqual(int.MinValue, (int)started["reproduction"]["replay_seed"]);
            Assert.AreEqual(120, (int)started["reproduction"]["start_delay_frames"]);
            request["repeat_count"] = 2;
            Assert.Throws<ArgumentException>(() => PlayScenarioPlayerRequest.Parse(request.ToString()));
            request["repeat_count"] = 1;
            request["start_delay_frames"] = 121;
            Assert.Throws<ArgumentException>(() => PlayScenarioPlayerRequest.Parse(request.ToString()));
            request.Remove("start_delay_frames");
            Assert.Throws<ArgumentException>(() => PlayScenarioPlayerRequest.Parse(request.ToString()));
        }

        [Test]
        public void EarlyCancellationIsOwnedAndFinishesWithoutScenarioEffects()
        {
            string directory = Path.Combine(Path.GetTempPath(), "mcp-early-cancel-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            string marker = Path.Combine(directory, "cancel");
            string job = new string('a', 32);
            try
            {
                File.WriteAllText(marker, new string('b', 32) + "\n");
                Assert.Throws<IOException>(() => new PlayScenarioPlayerCancellation(directory, job).Poll(0));
                File.WriteAllText(marker, "cancel\n");
                Assert.Throws<IOException>(() => new PlayScenarioPlayerCancellation(directory, job).Poll(0));
                File.Delete(marker);
                string foreign = Path.Combine(directory, "cancel." + new string('b', 32));
                File.WriteAllText(foreign, "");
                Assert.Throws<IOException>(() => new PlayScenarioPlayerCancellation(directory, job).RejectForeignMarkers());
                File.Delete(foreign);
                string fallback = Path.Combine(directory, "cancel." + job);
                File.WriteAllText(fallback, "");
                var fallbackProbe = new PlayScenarioPlayerCancellation(directory, job);
                fallbackProbe.RejectForeignMarkers();
                Assert.IsTrue(fallbackProbe.Poll(0));
                File.Delete(fallback);
                string temporary = Path.Combine(directory, "cancel.tmp");
                File.WriteAllText(temporary, job + "\n");
                string[] enumerated = Directory.GetFiles(directory, "cancel.*");
                File.Delete(temporary);
                Assert.That(enumerated, Does.Contain(temporary));
                Assert.DoesNotThrow(() => fallbackProbe.RejectForeignMarkerName(Path.GetFileName(enumerated[0])));
                File.WriteAllText(marker, job + "\n");
                var primaryProbe = new PlayScenarioPlayerCancellation(directory, job);
                primaryProbe.RejectForeignMarkers();
                Assert.IsTrue(primaryProbe.Poll(0));
                var run = PlayScenarioEngine.Create(Definition(), job, 2, 60, 10);
                PlayScenarioPlayerCancellation.FinishBeforeStart(run, 20);
                Assert.AreEqual("cancelled", run.Status);
                Assert.AreEqual("finished", run.Phase);
                Assert.IsTrue(run.RunnerResourcesReleased.Value);
                foreach (PlayScenarioStepResult step in run.Steps)
                {
                    Assert.AreEqual("skipped", step.Status);
                    Assert.IsNull(step.StartedUnixMs);
                }
                foreach (PlayScenarioIterationResult iteration in run.IterationResults)
                {
                    Assert.AreEqual("skipped", iteration.Status);
                    Assert.IsNull(iteration.StartedUnixMs);
                }
            }
            finally
            {
                File.Delete(marker);
                Directory.Delete(directory);
            }
        }

        [Test]
        public void FrozenBundleRejectsChangedDefinitionHashAndSceneInventory()
        {
            JObject value = PlayScenarioPlayerBundle.Create(Definition(), "6000.0.69f1", "1.0.0");
            Assert.That(PlayScenarioPlayerBundle.Parse(value.ToString()).DefinitionHash, Is.EqualTo(PlayScenarioReproduction.Hash(Definition())));
            value["definition_hash"] = new string('0', 64);
            Assert.Throws<ArgumentException>(() => PlayScenarioPlayerBundle.Parse(value.ToString()));
            value = PlayScenarioPlayerBundle.Create(Definition(), "6000.0.69f1", "1.0.0");
            value["scene_paths"] = new JArray("Assets/Other.unity");
            Assert.Throws<ArgumentException>(() => PlayScenarioPlayerBundle.Parse(value.ToString()));
        }

        [TestCase("repeat_count", 0)]
        [TestCase("repeat_count", 101)]
        [TestCase("timeout_seconds", 0)]
        [TestCase("timeout_seconds", 86401)]
        public void RequestRejectsOutOfRangeOverrides(string field, int value)
        {
            JObject request = Request();
            request[field] = value;
            Assert.Throws<ArgumentException>(() => PlayScenarioPlayerRequest.Parse(request.ToString()));
        }

        [Test]
        public void RequestRejectsUnknownFieldsDuplicateFieldsAndNonStringRevision()
        {
            JObject request = Request();
            request["report_path"] = "elsewhere.json";
            Assert.Throws<ArgumentException>(() => PlayScenarioPlayerRequest.Parse(request.ToString()));
            request = Request();
            request["source_revision"] = 123;
            Assert.Throws<ArgumentException>(() => PlayScenarioPlayerRequest.Parse(request.ToString()));
            Assert.Throws<Newtonsoft.Json.JsonReaderException>(() => PlayScenarioPlayerRequest.Parse("{\"schema_version\":1,\"schema_version\":1}"));
        }

        [TestCase("screenshot")]
        [TestCase("property")]
        [TestCase("ugui")]
        public void UnsupportedCapabilitiesFailBeforeHostExecution(string capability)
        {
            PlayScenarioDefinition definition = Definition();
            if (capability == "screenshot")
                definition.Diagnostics.ScreenshotOnFailure = true;
            if (capability == "property")
                definition.Steps[0].Property = new PlayScenarioPropertyCondition { Path = "m_Name", Equals = "test" };
            if (capability == "ugui")
                definition.Steps.Add(
                    new PlayScenarioStep
                    {
                        Name = "click",
                        Action = "click_ui",
                        TargetId = "button",
                    }
                );
            PlayScenarioException error = Assert.Throws<PlayScenarioException>(() => PlayScenarioPlayerCapabilities.Validate(definition, false));
            Assert.That(error.Failure.Code, Is.EqualTo("unsupported_capability"));
        }

        [TestCase("resources")]
        [TestCase("metrics")]
        public void OptionalPlayerDiagnosticsAreAdmittedWithoutChangingFrozenOptions(string capability)
        {
            PlayScenarioDefinition definition = Definition();
            definition.Resources.Enabled = capability == "resources";
            definition.Metrics.Enabled = capability == "metrics";
            Assert.DoesNotThrow(() => PlayScenarioPlayerCapabilities.Validate(definition, false));
            Assert.That(definition.Resources.Enabled, Is.EqualTo(capability == "resources"));
            Assert.That(definition.Metrics.Enabled, Is.EqualTo(capability == "metrics"));
        }

        [Test]
        public void FinalReportCannotOverwriteExistingEvidence()
        {
            string directory = Path.Combine(Path.GetTempPath(), "mcp-player-unit-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                string report = Path.Combine(directory, "run.json");
                PlayScenarioPlayerFiles.WriteNew(report, "{\"status\":\"passed\"}", 100);
                Assert.Throws<IOException>(() => PlayScenarioPlayerFiles.WriteNew(report, "{}", 100));
                Assert.That(File.ReadAllText(report), Does.Contain("passed"));
                Assert.Throws<IOException>(() => PlayScenarioPlayerFiles.WriteNew(Path.Combine(directory, "oversized.json"), new string('x', 101), 100));
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        [Test]
        public void PlayerIdLookupCountsActualVisitsAndRejectsInactiveDuplicate()
        {
            Scene previous = SceneManager.GetActiveScene();
            Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            SceneManager.SetActiveScene(scene);
            var first = new GameObject("renamed");
            var duplicate = new GameObject("inactive");
            try
            {
                first.AddComponent<PlayScenarioTarget>().TargetId = "stable-id";
                duplicate.AddComponent<PlayScenarioTarget>().TargetId = "stable-id";
                duplicate.SetActive(false);
                var host = new PlayScenarioPlayerHost(Array.Empty<string>());
                Assert.Throws<PlayScenarioException>(() => host.Evaluate(new PlayScenarioStep { Action = "wait_object", TargetId = "stable-id" }, true));
                Assert.That(host.CaptureQueryCounts().TargetSearches, Is.EqualTo(1));
                Assert.That(host.CaptureQueryCounts().HierarchyVisits, Is.EqualTo(2));
                for (int index = 0; index < 10; index++)
                    host.CaptureQueryCounts();
                Assert.That(host.CaptureQueryCounts().TargetSearches, Is.EqualTo(1));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(first);
                UnityEngine.Object.DestroyImmediate(duplicate);
                SceneManager.SetActiveScene(previous);
                EditorSceneManager.CloseScene(scene, true);
            }
        }

        [Test]
        public void RepeatedPreparationIsReusedWhileDestroyedAndReplacedTargetsAreObservedFreshly()
        {
            Scene previous = SceneManager.GetActiveScene();
            Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            SceneManager.SetActiveScene(scene);
            GameObject target = new GameObject("CachedPlayerTarget", typeof(BoxCollider));
            var host = new PlayScenarioPlayerHost(Array.Empty<string>());
            var step = new PlayScenarioStep
            {
                Action = "wait_object",
                Target = "CachedPlayerTarget",
                Component = "UnityEngine.BoxCollider",
            };
            FieldInfo segmentsField = typeof(PlayScenarioPlayerHost).GetField("targetSegments", BindingFlags.Instance | BindingFlags.NonPublic);
            FieldInfo typeField = typeof(PlayScenarioPlayerHost).GetField("componentType", BindingFlags.Instance | BindingFlags.NonPublic);
            try
            {
                Assert.That(host.Evaluate(step, true).Ready, Is.True);
                object segments = segmentsField.GetValue(host);
                Assert.That(typeField.GetValue(host), Is.SameAs(typeof(BoxCollider)));
                UnityEngine.Object.DestroyImmediate(target);
                target = null;
                Assert.That(host.Evaluate(step, false).Ready, Is.False, "Destroyed targets must not remain cached.");
                target = new GameObject("CachedPlayerTarget");
                Assert.That(host.Evaluate(step, false).Ready, Is.False, "A replacement must satisfy its own component condition.");
                target.AddComponent<BoxCollider>();
                Assert.That(host.Evaluate(step, false).Ready, Is.True);
                Assert.That(segmentsField.GetValue(host), Is.SameAs(segments), "Repeated selector preparation must not allocate new segments.");
                Assert.That(typeField.GetValue(host), Is.SameAs(typeof(BoxCollider)));
                Assert.That(host.CaptureQueryCounts().TargetSearches, Is.EqualTo(4), "Every observation must still resolve the current native target.");
                step.Component = "UnityEngine.Transform";
                Assert.That(host.Evaluate(step, false).Ready, Is.True);
                Assert.That(typeField.GetValue(host), Is.SameAs(typeof(Transform)), "A changed condition must invalidate cached preparation.");
                host.Release();
                Assert.That(segmentsField.GetValue(host), Is.Null);
                Assert.That(typeField.GetValue(host), Is.Null);
            }
            finally
            {
                if (target != null)
                    UnityEngine.Object.DestroyImmediate(target);
                SceneManager.SetActiveScene(previous);
                EditorSceneManager.CloseScene(scene, true);
            }
        }

        [Test]
        public void ProductBuildRejectsUntitledScenesBeforeCreatingOutput()
        {
            Scene previous = SceneManager.GetActiveScene();
            Scene untitled = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            string output = Path.Combine(Path.GetTempPath(), "mcp-player-preflight-" + Guid.NewGuid().ToString("N"));
            try
            {
                InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => PlayScenarioPlayerBuild.Build("does-not-exist", output));
                Assert.That(error.Message, Does.Contain("untitled"));
                Assert.That(Directory.Exists(output), Is.False);
                Assert.That(untitled.path, Is.Empty, "A product build must not implicitly save the user's untitled scene.");
            }
            finally
            {
                SceneManager.SetActiveScene(previous);
                EditorSceneManager.CloseScene(untitled, true);
            }
        }

        private sealed class ReadyHost : IPlayScenarioHost
        {
            public PlayScenarioObservation Evaluate(PlayScenarioStep step, bool firstPoll) => new PlayScenarioObservation(true, "ready");

            public void Release() { }
        }

        [Test]
        public void ClosedIterationCallbackCannotWriteIntoNextIteration()
        {
            var previousLogs = new PlayScenarioLogBuffer();
            Application.LogCallback previousCallback = PlayScenarioPlayerLogDrain.Capture(previousLogs);
            Application.LogCallback subscribers = previousCallback;
            Application.LogCallback inFlight = subscribers;
            previousCallback("previous message", "", LogType.Log);
            subscribers -= previousCallback;
            previousLogs.Close();

            var nextLogs = new PlayScenarioLogBuffer();
            Application.LogCallback nextCallback = PlayScenarioPlayerLogDrain.Capture(nextLogs);
            subscribers += nextCallback;
            inFlight("delayed previous error", "", LogType.Error);
            subscribers("next message", "", LogType.Log);

            var previous = new PlayScenarioRun();
            var next = new PlayScenarioRun();
            previousLogs.DrainTo(previous);
            nextLogs.DrainTo(next);
            Assert.That(previous.UnexpectedLogCount, Is.Zero);
            Assert.That(previous.Logs.Count, Is.EqualTo(1));
            Assert.That(previous.Logs[0].Message, Is.EqualTo("previous message"));
            Assert.That(next.UnexpectedLogCount, Is.Zero);
            Assert.That(next.Logs.Count, Is.EqualTo(1));
            Assert.That(next.Logs[0].Message, Is.EqualTo("next message"));

            subscribers("next error", "", LogType.Error);
            nextLogs.DrainTo(next);
            Assert.That(next.UnexpectedLogCount, Is.EqualTo(1));
            StringAssert.Contains("next error", next.LastUnexpectedLogError);
            subscribers -= nextCallback;
            Assert.IsNull(subscribers);
        }

        [Test]
        public void StartupLogsAreAppliedBeforeFirstTickAndBeforeEngineCancellation()
        {
            PlayScenarioDefinition definition = Definition();
            var logs = new PlayScenarioLogBuffer(definition.LogPolicy);
            Application.LogCallback callback = PlayScenarioPlayerLogDrain.Capture(logs);
            callback("startup failure", "", LogType.Error);
            var run = PlayScenarioEngine.Create(definition, new string('a', 32), 1, 30, 1000);
            var engine = new PlayScenarioEngine(run, new ReadyHost());
            engine.EnteredPlayMode();
            int processed = 0;
            PlayScenarioPlayerLogDrain.Apply(logs, run, engine, ref processed, 1000);
            Assert.That(run.UnexpectedLogCount, Is.EqualTo(1));
            Assert.That(run.Failure.Code, Is.EqualTo("unexpected_log"));
            PlayScenarioPlayerLogDrain.Apply(logs, run, engine, ref processed, 1001);
            Assert.That(run.UnexpectedLogCount, Is.EqualTo(1));

            var cancelledLogs = new PlayScenarioLogBuffer(definition.LogPolicy);
            PlayScenarioPlayerLogDrain.Capture(cancelledLogs)("before cancel", "", LogType.Error);
            var cancelled = PlayScenarioEngine.Create(definition, new string('b', 32), 1, 30, 1000);
            PlayScenarioPlayerCancellation.FinishBeforeStart(cancelled, 1001);
            cancelledLogs.Close();
            processed = 0;
            PlayScenarioPlayerLogDrain.Apply(cancelledLogs, cancelled, null, ref processed, 1002);
            Assert.That(cancelled.Status, Is.EqualTo("cancelled"));
            Assert.That(cancelled.UnexpectedLogCount, Is.EqualTo(1));
        }

        [Test]
        public void LateUnexpectedLogChangesNativeSuccessAndExitCodeBeforePublication()
        {
            PlayScenarioDefinition definition = Definition();
            definition.CompletionStableMs = 0;
            PlayScenarioRun run = PlayScenarioEngine.Create(definition, new string('a', 32), 1, 30, 1000);
            var engine = new PlayScenarioEngine(run, new ReadyHost());
            engine.EnteredPlayMode();
            for (long now = 1000; engine.Running && now < 4000; now += 100)
                engine.Tick(now, true);
            Assert.That(run.Status, Is.EqualTo("succeeded"));
            Assert.That(PlayScenarioPlayerLogDrain.ExitCode(run), Is.Zero);
            var logs = new PlayScenarioLogBuffer(definition.LogPolicy);
            logs.Add(3000, "Error", "native listener error", "");
            int processed = 0;
            PlayScenarioPlayerLogDrain.Apply(logs, engine, ref processed, 3000);
            Assert.That(run.Status, Is.EqualTo("failed"));
            Assert.That(run.Failure.Code, Is.EqualTo("unexpected_log"));
            Assert.That(PlayScenarioPlayerLogDrain.ExitCode(run), Is.EqualTo(1));
            PlayScenarioPlayerLogDrain.Apply(logs, engine, ref processed, 3100);
            Assert.That(run.UnexpectedLogCount, Is.EqualTo(1));
        }

        [TestCase("log_only", false)]
        [TestCase("strict", true)]
        public void AllowedAndLogOnlyErrorsKeepNativeSuccess(string mode, bool allowed)
        {
            PlayScenarioDefinition definition = Definition();
            definition.CompletionStableMs = 0;
            definition.LogPolicy.Mode = mode;
            if (allowed)
                definition.LogPolicy.AllowedMessages.Add("allowed native message");
            var run = PlayScenarioEngine.Create(definition, new string('a', 32), 1, 30, 1000);
            var engine = new PlayScenarioEngine(run, new ReadyHost());
            engine.EnteredPlayMode();
            for (long now = 1000; engine.Running && now < 4000; now += 100)
                engine.Tick(now, true);
            var logs = new PlayScenarioLogBuffer(definition.LogPolicy);
            logs.Add(3000, "Error", "allowed native message", "");
            int processed = 0;
            PlayScenarioPlayerLogDrain.Apply(logs, engine, ref processed, 3000);
            Assert.That(run.Status, Is.EqualTo("succeeded"));
            Assert.That(PlayScenarioPlayerLogDrain.ExitCode(run), Is.Zero);
        }

        [Test]
        public void OrdinaryEditorAssemblyDoesNotContainPlayerBootstrap()
        {
            Assert.That(typeof(PlayScenarioPlayerHost).Assembly.GetType("MCPForUnity.Runtime.PlayScenarios.PlayScenarioPlayerRunner"), Is.Null);
        }
    }
}

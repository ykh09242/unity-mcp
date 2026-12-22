using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Resources.Editor;
using MCPForUnity.Editor.Services;
using MCPForUnityTests.Editor.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Unity.Profiling;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditor.SceneManagement;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;
using UnityEngine.TestTools;
using TestMode = UnityEditor.TestTools.TestRunner.Api.TestMode;

namespace MCPForUnityTests.Editor.Services
{
    // The nested JSON helper has no Unity dependency or outer-cache initialization.
    public class EditorStateObservationTests
    {
        [Test]
        public void ReopenedSceneKeepsAssetIdentityAndInvalidatesLoadedSceneLifetime()
        {
            const string prefix = "EditorStateObservationTest";
            var path = AssetDatabase.GenerateUniqueAssetPath("Assets/" + prefix + ".unity");
            var fixture = new PrefabTestSceneFixture();
            fixture.PrepareRunnerBootstrap();
            try
            {
                var owned = fixture.Create(prefix, "");
                Assert.IsTrue(EditorSceneManager.SaveScene(owned, path));
                var first = EditorStateCache.GetSnapshot()["editor"]["active_scene"];
                Assert.AreEqual(JTokenType.Integer, first["handle"].Type);
                Assert.IsTrue(JToken.DeepEquals(SceneValidation.SceneHandle(owned), first["handle"]));
                owned = fixture.ReopenSavedScene();
                var second = EditorStateCache.GetSnapshot()["editor"]["active_scene"];
                Assert.AreEqual(path, (string)second["path"]);
                Assert.AreEqual(AssetDatabase.AssetPathToGUID(path), (string)second["guid"]);
                Assert.AreEqual((string)first["guid"], (string)second["guid"]);
                Assert.IsTrue(JToken.DeepEquals(SceneValidation.SceneHandle(owned), second["handle"]));
                Assert.IsNotEmpty((string)first["lifetime_epoch"]);
                Assert.IsNotEmpty((string)second["lifetime_epoch"]);
                Assert.AreNotEqual((string)first["lifetime_epoch"], (string)second["lifetime_epoch"]);
            }
            finally
            {
                fixture.Close();
                AssetDatabase.DeleteAsset(path);
                fixture.RestoreRunnerBootstrap();
            }
        }

        [Test]
        public void ClockSampleIsBoundToTheRequestedReadAndOmittedFromCachedState()
        {
            var requestId = Guid.NewGuid().ToString("D");
            long before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var response = (SuccessResponse)EditorState.HandleCommand(new JObject { ["_editor_clock_request"] = requestId });
            var snapshot = (JObject)response.Data;
            Assert.AreEqual(requestId, (string)snapshot["_editor_clock"]["request_id"]);
            Assert.That((long)snapshot["_editor_clock"]["unix_ms"], Is.InRange(before, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            Assert.IsNotNull(snapshot["observed_at_unix_ms"]);
            Assert.IsNull(EditorStateCache.GetSnapshot()["_editor_clock"]);
            var ordinary = (SuccessResponse)EditorState.HandleCommand(new JObject());
            Assert.IsNull(((JObject)ordinary.Data)["_editor_clock"]);
        }

        [Test]
        public void LifecycleHealthIsPresentInActualCachedPublisherFrames()
        {
            EditorStateCache.ForceUpdate("lifecycle_diagnostics_test");
            EditorStateFrame observed = null;
            using (EditorStateCache.Subscribe(frame => observed = frame))
            {
                Assert.IsNotNull(observed);
                var state = JObject.Parse(observed.ToJson())["state"];
                Assert.IsNotNull(state["command_ownership"]["owners"]);
                Assert.IsNotNull(state["command_resume"]["capacity"]);
                Assert.AreEqual(128, (int)state["command_resume"]["capacity"]["limit"]);
            }
        }

        [Test]
        public void LifecycleDiagnosticsReplacePublishedContentOnlyWhenBoundedFieldsChange()
        {
            var helper = typeof(EditorStateCache).GetNestedType("SnapshotObservation", BindingFlags.NonPublic);
            var refresh = helper.GetMethod("WithLifecycle", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(refresh, "Unchanged Editor activity must not hide retained owners or journal failure from pushed state.");
            var original = new JObject
            {
                ["sequence"] = 7,
                ["editor"] = new JObject { ["retained"] = true },
                ["command_ownership"] = new JObject { ["active_writers"] = 0 },
                ["command_resume"] = new JObject { ["state"] = "available" },
            };
            var owners = new JObject { ["active_writers"] = 1, ["owners"] = new JArray(new JObject { ["tool"] = "batch_execute", ["age_ms"] = 50 }) };
            var health = new JObject { ["state"] = "unavailable", ["reason"] = "persistence_write_failed" };
            var changed = (JObject)refresh.Invoke(null, new object[] { original, owners, health, 8L });
            Assert.AreNotSame(original, changed, "The publisher must observe new immutable content, not a mutated source reference.");
            Assert.AreEqual(7, (long)original["sequence"]);
            Assert.AreEqual(0, (int)original["command_ownership"]["active_writers"]);
            Assert.AreEqual(8, (long)changed["sequence"]);
            Assert.IsTrue((bool)changed["editor"]["retained"]);
            Assert.AreEqual("persistence_write_failed", (string)changed["command_resume"]["reason"]);
            var unchanged = refresh.Invoke(null, new object[] { changed, owners.DeepClone(), health.DeepClone(), 9L });
            Assert.AreSame(changed, unchanged, "Stable idle lifecycle data cannot force another content publication.");
        }

        [Test]
        public void FailedInitialObservationDoesNotRetainAnUnownedSubscription()
        {
            EditorStateCache.GetSnapshot();
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
            var cache = typeof(EditorStateCache);
            var cached = cache.GetField("_cached", flags);
            var snapshot = cache.GetField("_observerSnapshot", flags);
            var observers = (List<Action<EditorStateFrame>>)cache.GetField("Observers", flags).GetValue(null);
            object previous = cached.GetValue(null);
            object previousObservers = snapshot.GetValue(null);
            int count = observers.Count;
            int calls = 0;
            Action<EditorStateFrame> observer = _ => calls++;
            try
            {
                cached.SetValue(null, null);
                Assert.Catch(() => EditorStateCache.Subscribe(observer));
                Assert.IsFalse(
                    observers.Contains(observer),
                    "An initial observation failure must not retain a callback whose owner never received a subscription."
                );
                Assert.AreEqual(count, observers.Count);
                Assert.AreEqual(0, calls);
                cached.SetValue(null, previous);
                using (EditorStateCache.Subscribe(observer))
                    Assert.AreEqual(1, calls, "Observation can recover after a valid snapshot becomes available.");
                Assert.AreEqual(count, observers.Count);
            }
            finally
            {
                cached.SetValue(null, previous);
                observers.Remove(observer);
                snapshot.SetValue(null, previousObservers);
            }
        }

        [Test]
        public void FailedInitialSnapshotRetainsExactlyOneOfEveryLifecycleCallback()
        {
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
            var cache = typeof(EditorStateCache);
            var initialize = cache.GetMethod("Initialize", flags);
            Assert.IsNotNull(initialize, "Snapshot failure must not bypass lifecycle registration.");
            var cached = cache.GetField("_cached", flags);
            var updatedAt = cache.GetField("_lastUpdateTimeSinceStartup", flags);
            object previous = cached.GetValue(null);
            object previousUpdate = updatedAt.GetValue(null);
            try
            {
                cached.SetValue(null, null);
                LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("Failed to initialise: injected snapshot failure"));
                Func<JObject> failOnce = () => throw new InvalidOperationException("injected snapshot failure");
                initialize.Invoke(null, new object[] { failOnce });
                Assert.IsNull(cached.GetValue(null));

                initialize.Invoke(
                    null,
                    new object[] { (Func<JObject>)(() => (JObject)cache.GetMethod("BuildSnapshot", flags).Invoke(null, new object[] { "recovered" })) }
                );
                Assert.IsNotNull(cached.GetValue(null));
                initialize.Invoke(null, new object[] { (Func<JObject>)(() => (JObject)cached.GetValue(null)) });

                var update = EditorApplication.update.GetInvocationList().Where(callback => callback.Method.DeclaringType == cache).ToArray();
                Assert.AreEqual(1, update.Length);
                foreach (var owner in new[] { typeof(EditorApplication), typeof(CompilationPipeline), typeof(AssemblyReloadEvents) })
                {
                    string[] names =
                        owner == typeof(EditorApplication) ? new[] { "playModeStateChanged" }
                        : owner == typeof(CompilationPipeline) ? new[] { "compilationStarted", "compilationFinished", "assemblyCompilationFinished" }
                        : new[] { "beforeAssemblyReload", "afterAssemblyReload" };
                    foreach (string name in names)
                    {
                        Assert.AreEqual(1, RegisteredCallbacks(owner, name).Count(callback => callback.Method.DeclaringType == cache), name);
                    }
                }
                cached.SetValue(null, null);
                updatedAt.SetValue(null, 0.0); // Match the first-load state rather than a recently refreshed cache.
                update[0].DynamicInvoke();
                Assert.IsNotNull(cached.GetValue(null), "A later update must recover even when initial observation failed.");
            }
            finally
            {
                cached.SetValue(null, previous);
                updatedAt.SetValue(null, previousUpdate);
            }
        }

        private static Delegate[] RegisteredCallbacks(Type owner, string name)
        {
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;
            var field = owner.GetField(name, flags);
            if (field != null)
                return ((Delegate)field.GetValue(null))?.GetInvocationList() ?? Array.Empty<Delegate>();
            // Unity 6 stores selected lifecycle events in a performance-tracked
            // enumerable rather than a normal event backing delegate.
            field = owner.GetField("m_" + char.ToUpperInvariant(name[0]) + name.Substring(1) + "Event", flags);
            Assert.IsNotNull(field, "Unknown Unity event storage for " + name);
            object callbacks = field.GetValue(null);
            var iterator = (IEnumerator)callbacks.GetType().GetMethod("GetEnumerator").Invoke(callbacks, null);
            var result = new List<Delegate>();
            try
            {
                while (iterator.MoveNext())
                    result.Add((Delegate)iterator.Current);
            }
            finally
            {
                (iterator as IDisposable)?.Dispose();
            }
            return result.ToArray();
        }

        [Test]
        public void MissingCacheRebuildsBeforeObservingUnchangedState()
        {
            EditorStateCache.GetSnapshot();
            var cached = typeof(EditorStateCache).GetField("_cached", BindingFlags.NonPublic | BindingFlags.Static);
            var previous = cached.GetValue(null);
            try
            {
                cached.SetValue(null, null);
                Assert.AreEqual("unity-mcp/editor_state@2", (string)EditorStateCache.GetSnapshot()["schema_version"]);
            }
            finally
            {
                cached.SetValue(null, previous);
            }
        }

        [TestCase(false, "native_job_active")]
        [TestCase(true, "native_job_active")]
        public void CachedReadObservesNativeReservationWithoutWaitingForAnEditorTick(bool expired, string reason)
        {
            var owner = CompilationJobTracker.Reservation;
            Assert.IsNull(owner.State, "This isolated test requires no existing compile owner.");
            EditorStateCache.GetSnapshot();
            var generation = owner.Reserve("state-observation-test", expired ? 0 : EditorApplication.timeSinceStartup + 600);
            owner.BeginNative(generation);
            owner.NativeReturned(generation);
            var pending = EditorStateCache.GetSnapshot();
            var context = new object();
            owner.Started(context);
            try
            {
                var snapshot = EditorStateCache.GetSnapshot();
                Assert.AreEqual(reason, (string)snapshot["native_coordination"]?["reason"]);
                Assert.IsTrue((bool)snapshot["native_coordination"]["blocked"]);
                Assert.IsTrue((bool)snapshot["native_coordination"]["retryable"]);
                Assert.AreEqual("recoverable", (string)snapshot["native_coordination"]["recovery"]["mode"]);
                Assert.AreEqual("state-observation-test", (string)snapshot["native_coordination"]["recovery"]["job_id"]);
                Assert.AreEqual("pending", (string)pending["native_coordination"]["recovery"]["phase"]);
                Assert.AreEqual("started", (string)snapshot["native_coordination"]["recovery"]["phase"]);
                Assert.Greater(
                    (long)snapshot["sequence"],
                    (long)pending["sequence"],
                    "Changed owner diagnostics must invalidate unchanged blocking reason caches."
                );
                Assert.IsNotNull(owner.State, "Observing readiness must not release native ownership.");
            }
            finally
            {
                owner.Finished(context);
                owner.ObserveQuiescence(true);
                owner.ObserveQuiescence(true);
            }
            Assert.IsFalse((bool)EditorStateCache.GetSnapshot()["native_coordination"]["blocked"]);
        }

        [TestCase(66, 0, "Passed", "passed")]
        [TestCase(65, 1, "Failed", "failed")]
        public void CompletedRunSummaryReachesStateAndSurvivesCleanup(int passed, int failed, string nativeResult, string result)
        {
            var fields = typeof(TestRunStatus).GetFields(BindingFlags.NonPublic | BindingFlags.Static).Where(field => !field.IsInitOnly).ToArray();
            var previous = fields.Select(field => field.GetValue(null)).ToArray();
            var complete = typeof(TestRunnerService).GetMethod("CompleteRun", BindingFlags.NonPublic | BindingFlags.Instance);
            try
            {
                using (var runner = new TestRunnerService())
                {
                    TestRunStatus.MarkStarted(TestMode.EditMode);
                    var payload = new TestRunResult(new TestRunSummary(66, passed, failed, 0, 1.5, nativeResult), Array.Empty<TestRunTestResult>());
                    complete.Invoke(runner, new object[] { payload, null, null });
                    long? finished = TestRunStatus.FinishedUnixMs;
                    TestRunStatus.MarkFinished();
                    Assert.AreEqual(finished, TestRunStatus.FinishedUnixMs, "Duplicate cleanup must preserve the actual completion time.");
                    var lastRun = EditorStateCache.GetSnapshot()["tests"]["last_run"];
                    Assert.AreEqual(result, (string)lastRun?["result"]);
                    Assert.AreEqual(66, (int)lastRun["counts"]["total"]);
                    Assert.AreEqual(passed, (int)lastRun["counts"]["passed"]);
                    Assert.AreEqual(failed, (int)lastRun["counts"]["failed"]);
                    Assert.AreEqual(0, (int)lastRun["counts"]["skipped"]);

                    TestRunStatus.MarkStarted(TestMode.EditMode);
                    Assert.AreEqual("mcp", (string)EditorStateCache.GetSnapshot()["tests"]["started_by"]);
                    TestRunStatus.MarkFinished();
                    Assert.IsNull((string)EditorStateCache.GetSnapshot()["tests"]["started_by"]);
                    lastRun = EditorStateCache.GetSnapshot()["tests"]["last_run"];
                    Assert.AreEqual("unknown", (string)lastRun["result"]);
                    Assert.AreEqual(JTokenType.Null, lastRun["counts"].Type, "Unobserved results must not borrow a previous run's counts.");
                }
            }
            finally
            {
                for (int i = 0; i < fields.Length; i++)
                    fields[i].SetValue(null, previous[i]);
            }
        }

        [Test]
        public void ObservationRefreshPreservesSequenceActivityAndEveryOtherField()
        {
            var snapshot = JObject.Parse(
                @"{""schema_version"":""unity-mcp/editor_state@2"",""observed_at_unix_ms"":100,""sequence"":7,""activity"":{""phase"":""idle"",""since_unix_ms"":90,""reasons"":[""tick""]},""tests"":{""mode"":null},""settings"":{""batch_execute_max_commands"":25}}"
            );
            var before = (JObject)snapshot.DeepClone();
            Observe(snapshot, 5000);
            Assert.AreEqual(5000, snapshot.Value<long>("observed_at_unix_ms"));
            before.Remove("observed_at_unix_ms");
            var after = (JObject)snapshot.DeepClone();
            after.Remove("observed_at_unix_ms");
            Assert.IsTrue(JToken.DeepEquals(before, after));
        }

        [Test]
        public void ObservationRefreshRetainsCachedContentObjects()
        {
            var snapshot = new JObject
            {
                ["observed_at_unix_ms"] = 1,
                ["editor"] = new JObject { ["is_focused"] = true },
            };
            var editor = snapshot["editor"];
            Observe(snapshot, 2);
            Assert.AreSame(editor, snapshot["editor"], "An unchanged observation must not rebuild content.");
        }

        [Test]
        public void ObservationRefreshDoesNotMutatePreviouslyReturnedClone()
        {
            var snapshot = new JObject { ["observed_at_unix_ms"] = 10, ["sequence"] = 3 };
            var returned = (JObject)snapshot.DeepClone();
            Observe(snapshot, 20);
            Assert.AreEqual(10, returned.Value<long>("observed_at_unix_ms"));
            Assert.AreEqual(3, snapshot.Value<long>("sequence"));
        }

        [TestCase(PlayModeStateChange.ExitingEditMode, true)]
        [TestCase(PlayModeStateChange.EnteredPlayMode, false)]
        [TestCase(PlayModeStateChange.ExitingPlayMode, true)]
        [TestCase(PlayModeStateChange.EnteredEditMode, false)]
        public void PlayTransitionEdgesSurviveUntilTheMatchingEnteredEvent(PlayModeStateChange state, bool changing)
        {
            const string key = "MCPForUnity.EditorState.PlayTransition";
            bool prior = SessionState.GetBool(key, false);
            var handler = typeof(EditorStateCache).GetMethod("OnPlayModeStateChanged", BindingFlags.NonPublic | BindingFlags.Static);
            try
            {
                handler.Invoke(null, new object[] { state });
                Assert.That(EditorStateCache.GetSnapshot()["editor"]["play_mode"]["is_changing"].Value<bool>(), Is.EqualTo(changing));
            }
            finally
            {
                SessionState.SetBool(key, prior);
                typeof(EditorStateCache)
                    .GetMethod("ForceUpdate", BindingFlags.NonPublic | BindingFlags.Static)
                    .Invoke(null, new object[] { "restore-transition-test", null });
            }
        }

        [Test]
        public void WarmHeartbeatDoesNotCloneUnchangedContent()
        {
            var notify = (Action)
                Delegate.CreateDelegate(typeof(Action), typeof(EditorStateCache).GetMethod("NotifyObservers", BindingFlags.NonPublic | BindingFlags.Static));
            using (EditorStateCache.Subscribe(_ => { }))
            {
                notify();
                using (
                    var recorder = ProfilerRecorder.StartNew(
                        ProfilerCategory.Memory,
                        "GC.Alloc",
                        32768,
                        ProfilerRecorderOptions.StartImmediately | ProfilerRecorderOptions.CollectOnlyOnCurrentThread
                    )
                )
                {
                    for (int i = 0; i < 100; i++)
                        notify();
                    recorder.Stop();
                    TestContext.WriteLine("Heartbeat allocation events for 100 unchanged observations: " + recorder.Count);
                    Assert.LessOrEqual(recorder.Count, 400, "Unchanged heartbeat delivery must not clone the state tree.");
                }
            }
        }

        [Test]
        public void ImmutableWireFramesPreserveAllFieldsAndIndependentObservationTimes()
        {
            var snapshot = new JObject
            {
                ["schema_version"] = "unity-mcp/editor_state@2",
                ["sequence"] = 9223372036854775806L,
                ["observed_at_unix_ms"] = 1,
                ["editor"] = new JObject { ["scene"] = "quoted \"name\"" },
                ["activity"] = new JObject { ["since_unix_ms"] = 5 },
                ["compilation"] = JValue.CreateNull(),
            };
            string epoch = "epoch\"quoted";
            var content = new EditorStateFrame.Content(epoch, snapshot);
            var first = content.Observe(100);
            var second = content.Observe(200);
            snapshot["editor"]["scene"] = "mutated";
            foreach (var frame in new[] { first, second })
            {
                var wire = JObject.Parse(frame.ToJson());
                Assert.AreEqual("editor_state", (string)wire["type"]);
                Assert.AreEqual(epoch, (string)wire["epoch"]);
                Assert.AreEqual(9223372036854775806L, (long)wire["sequence"]);
                Assert.AreEqual(frame.ObservedAtUnixMs, (long)wire["observed_at_unix_ms"]);
                Assert.AreEqual(frame.ObservedAtUnixMs, (long)wire["state"]["observed_at_unix_ms"]);
                Assert.AreEqual("quoted \"name\"", (string)wire["state"]["editor"]["scene"]);
                Assert.AreEqual(5, (int)wire["state"]["activity"]["since_unix_ms"]);
                Assert.AreEqual(JTokenType.Null, wire["state"]["compilation"].Type);
            }
            Assert.AreEqual(100, first.ObservedAtUnixMs);
        }

        private static void Observe(JObject snapshot, long time)
        {
            var helper = typeof(EditorStateCache).GetNestedType("SnapshotObservation", BindingFlags.NonPublic);
            Assert.IsNotNull(helper);
            helper.GetMethod("UpdateTimestamp", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { snapshot, time });
        }

        [Test]
        public void ContentRebuildRetainsStartOfUnchangedActivity()
        {
            var cache = typeof(EditorStateCache);
            var build = cache.GetMethod("BuildSnapshot", BindingFlags.NonPublic | BindingFlags.Static);
            var since = cache.GetField("_activitySinceUnixMs", BindingFlags.NonPublic | BindingFlags.Static);
            build.Invoke(null, new object[] { "activity-test-start" });
            long prior = (long)since.GetValue(null);
            long started = prior - 60000;
            try
            {
                since.SetValue(null, started);
                var rebuilt = (JObject)build.Invoke(null, new object[] { "different-content-reason" });
                Assert.AreEqual(
                    started,
                    rebuilt["activity"]["since_unix_ms"].Value<long>(),
                    "Unrelated snapshot updates must not conceal prolonged editor activity."
                );
            }
            finally
            {
                since.SetValue(null, prior);
            }
        }

        [Test]
        public void ChangedActivityStartsANewDuration()
        {
            var cache = typeof(EditorStateCache);
            var build = cache.GetMethod("BuildSnapshot", BindingFlags.NonPublic | BindingFlags.Static);
            var phase = cache.GetField("_lastTrackedActivityPhase", BindingFlags.NonPublic | BindingFlags.Static);
            var since = cache.GetField("_activitySinceUnixMs", BindingFlags.NonPublic | BindingFlags.Static);
            var initial = (JObject)build.Invoke(null, new object[] { "activity-test-start" });
            string priorPhase = (string)phase.GetValue(null);
            long priorSince = (long)since.GetValue(null);
            try
            {
                phase.SetValue(null, "previous-activity");
                since.SetValue(null, 1L);
                var rebuilt = (JObject)build.Invoke(null, new object[] { "changed-phase" });
                Assert.AreEqual(rebuilt["observed_at_unix_ms"].Value<long>(), rebuilt["activity"]["since_unix_ms"].Value<long>());
            }
            finally
            {
                phase.SetValue(null, priorPhase);
                since.SetValue(null, priorSince);
            }
        }
    }
}

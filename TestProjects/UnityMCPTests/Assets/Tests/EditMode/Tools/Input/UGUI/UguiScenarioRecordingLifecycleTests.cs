using System;
using System.Collections;
using System.IO;
using System.Linq;
using MCPForUnity.Editor.Services.PlayScenarios;
using MCPForUnity.Editor.Tools.Input;
using MCPForUnity.Runtime.PlayScenarios;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UI;

namespace MCPForUnityTests.EditMode.Tools.Input
{
    public sealed class UguiScenarioRecordingLifecycleTests
    {
        private const string SceneKey = "MCPForUnityTests.RecorderLifecycle.Scene";
        private const string VersionKey = NameKey + ".version";
        private const string OwnerKey = NameKey + ".owner";
        private const string SceneGuidKey = SceneKey + ".guid";
        private const string NameKey = "MCPForUnityTests.RecorderLifecycle.Name";
        private const string BootstrapKey = "MCPForUnityTests.RecorderLifecycle.Bootstrap";
        private const string ExitIdKey = "MCPForUnityTests.RecorderLifecycle.ExitId";

        [UnityTest]
        public IEnumerator LiveRecordingSaveCancelTimeoutAndPlayExitReleaseObservers()
        {
            string suffix = Guid.NewGuid().ToString("N");
            string scenePath = "Assets/McpRecorderLifecycle-" + suffix + ".unity";
            SessionState.EraseString(VersionKey);
            SessionState.EraseString(SceneGuidKey);
            SessionState.SetString(SceneKey, scenePath);
            SessionState.SetString(NameKey, "recorder-native-" + suffix);
            Scene scene = CreateOwnedScene(suffix);
            SceneManager.SetActiveScene(scene);
            Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
            SessionState.SetString(SceneGuidKey, AssetDatabase.AssetPathToGUID(scenePath));
            yield return new EnterPlayMode();

            // Keep captured locals inside the Play Mode phase. Unity cannot restore compiler
            // display-class instances allocated before the EnterPlayMode domain reload.
            {
                string name = SessionState.GetString(NameKey, "");
                var store = new PlayScenarioStore(Path.GetDirectoryName(Application.dataPath));
                var target = new GameObject("RecordedStart", typeof(RectTransform), typeof(Button));
                var eventObject = new GameObject("RecordedEventSystem", typeof(EventSystem));
                EventSystem events = eventObject.GetComponent<EventSystem>();
                int callbacks = 0;
                target.GetComponent<Button>().onClick.AddListener(() => callbacks++);
                var pointer = new PointerEventData(events) { button = PointerEventData.InputButton.Left, pointerId = -1 };

                // A real EventSystem click is observed once, then an explicit stop saves only a draft.
                JObject started = StartWithReentrantLog(name);
                string id = (string)started["recording_id"];
                Assert.That(ActiveObservers(), Is.GreaterThanOrEqualTo(1));
                ExecuteEvents.Execute(target, pointer, ExecuteEvents.pointerDownHandler);
                ExecuteEvents.Execute(target, pointer, ExecuteEvents.pointerClickHandler);
                Assert.That(callbacks, Is.EqualTo(1));
                Assert.That((int)PlayScenarioRecordingService.Status(id)["event_count"], Is.EqualTo(1));
                JObject stopped = StopWithReentrantObserver(id, name);
                yield return null; // Destroy is deferred until the real Player loop releases components.
                Assert.That((bool)stopped["saved"], Is.True);
                Assert.That((bool)stopped["requires_review"], Is.True);
                Assert.That(store.Get(name).Draft, Is.True);
                Assert.That(store.Get(name).Steps[0].Action, Is.EqualTo("load_scene"));
                Assert.That(store.Get(name).Steps[1].Action, Is.EqualTo("click_ui"));
                Assert.That(ActiveObservers(), Is.Zero);
                Assert.That((bool)PlayScenarioRecordingService.Stop(id)["saved"], Is.True);

                // Cancel disposes its observer and never creates a scenario definition.
                started = StartOwned(name + "-cancel", 10, 30);
                id = (string)started["recording_id"];
                PlayScenarioRecordingService.Cancel(id);
                yield return null;
                Assert.That(ActiveObservers(), Is.Zero);
                Assert.That(store.List(), Does.Not.Contain(name + "-cancel"));

                // Hierarchy invalidation and slow reconciliation include runtime-created,
                // additive and persistent roots without scanning all loaded assets.
                started = StartOwned(name + "-dynamic", 20, 30);
                id = (string)started["recording_id"];
                var persistent = new GameObject("Persistent_" + Guid.NewGuid().ToString("N"), typeof(RectTransform), typeof(Button));
                UnityEngine.Object.DontDestroyOnLoad(persistent);
                Scene additive = SceneManager.CreateScene("RecorderAdditive_" + Guid.NewGuid().ToString("N"));
                var dynamicButton = new GameObject("Dynamic_" + Guid.NewGuid().ToString("N"), typeof(RectTransform), typeof(Button));
                SceneManager.MoveGameObjectToScene(dynamicButton, additive);
                double discoveryDeadline = EditorApplication.timeSinceStartup + 5;
                while (
                    (persistent.GetComponent<UguiScenarioRecordingObserver>() == null || dynamicButton.GetComponent<UguiScenarioRecordingObserver>() == null)
                    && EditorApplication.timeSinceStartup < discoveryDeadline
                )
                    yield return null;
                Assert.IsNotNull(persistent.GetComponent<UguiScenarioRecordingObserver>());
                Assert.IsNotNull(dynamicButton.GetComponent<UguiScenarioRecordingObserver>());
                Assert.AreSame(persistent, InputTargetResolver.Resolve(new JValue(persistent.name)));
                Assert.AreSame(dynamicButton, InputTargetResolver.Resolve(new JValue(dynamicButton.name)));
                persistent.SetActive(false);
                Assert.Throws<ArgumentException>(() => InputTargetResolver.Resolve(new JValue(persistent.name)));
                persistent.SetActive(true);
                var duplicate = new GameObject(persistent.name);
                Assert.Throws<ArgumentException>(() => InputTargetResolver.Resolve(new JValue(persistent.name)));
                UnityEngine.Object.Destroy(duplicate);
                UnityEngine.Object.Destroy(persistent.GetComponent<Button>());
                discoveryDeadline = EditorApplication.timeSinceStartup + 5;
                while (persistent.GetComponent<UguiScenarioRecordingObserver>() != null && EditorApplication.timeSinceStartup < discoveryDeadline)
                    yield return null;
                Assert.IsNull(persistent.GetComponent<UguiScenarioRecordingObserver>());
                yield return SceneManager.UnloadSceneAsync(additive);
                Assert.IsTrue(dynamicButton == null);
                PlayScenarioRecordingService.Cancel(id);
                UnityEngine.Object.Destroy(persistent);
                yield return null;
                Assert.That(ActiveObservers(), Is.Zero);

                RefreshMustNotInterruptReplacement(name);

                // The real Editor timer stops capture at the duration bound without silently saving.
                started = StartOwned(name + "-timeout", 10, 1);
                id = (string)started["recording_id"];
                double deadline = EditorApplication.timeSinceStartup + 5;
                while ((string)PlayScenarioRecordingService.Status(id)["status"] == "recording" && EditorApplication.timeSinceStartup < deadline)
                    yield return null;
                JObject expired = PlayScenarioRecordingService.Status(id);
                Assert.That((string)expired["status"], Is.EqualTo("interrupted"));
                Assert.That((string)expired["reason"], Is.EqualTo("duration_limit"));
                Assert.That((bool)expired["saved"], Is.False);
                yield return null;
                Assert.That(ActiveObservers(), Is.Zero);
                Assert.Throws<InvalidOperationException>(() => PlayScenarioRecordingService.Start(name + "-replacement", 10, 30));
                PlayScenarioRecordingService.Cancel(id);

                // Exiting Play Mode exercises actual lifecycle callbacks and domain-reloaded status storage.
                started = StartOwned(name + "-exit", 10, 30);
                SessionState.SetString(ExitIdKey, (string)started["recording_id"]);
                Assert.That(ActiveObservers(), Is.GreaterThanOrEqualTo(1));
            }
            yield return new ExitPlayMode();
            string exitId = SessionState.GetString(ExitIdKey, "");
            JObject interrupted = PlayScenarioRecordingService.Status(exitId);
            Assert.That((string)interrupted["status"], Is.EqualTo("interrupted"));
            Assert.That((string)interrupted["reason"], Is.EqualTo("play_mode_changed"));
            Assert.That((bool)interrupted["saved"], Is.False);
            Assert.That(ActiveObservers(), Is.Zero);
        }

        private static Scene CreateOwnedScene(string suffix)
        {
            // Reuse the scene ownership guard; never replace an arbitrary unsaved scene.
            Type type = Type.GetType("MCPForUnityTests.Editor.Helpers.PrefabTestSceneFixture, MCPForUnityTests.EditMode", true);
            object fixture = Activator.CreateInstance(type, true);
            Scene before = SceneManager.GetActiveScene();
            type.GetMethod("PrepareRunnerBootstrap").Invoke(fixture, null);
            bool restoredBootstrap = SceneManager.GetActiveScene() != before;
            Scene owned = (Scene)type.GetMethod("Create").Invoke(fixture, new object[] { "McpRecorderLifecycle_", suffix });
            SessionState.SetBool(BootstrapKey, restoredBootstrap);
            return owned;
        }

        private static int ActiveObservers() =>
            UnityEngine.Resources.FindObjectsOfTypeAll<UguiScenarioRecordingObserver>().Count(observer => observer != null && observer.enabled);

        private static JObject StartOwned(string name, int maxEvents, int seconds)
        {
            JObject result = PlayScenarioRecordingService.Start(name, maxEvents, seconds);
            SessionState.SetString(OwnerKey, (string)result["recording_id"]);
            return result;
        }

        private static JObject StartWithReentrantLog(string name)
        {
            string directory = Path.Combine(Path.GetDirectoryName(Application.dataPath), "ProjectSettings/MCPForUnity/PlayScenarios");
            Directory.CreateDirectory(directory);
            string copy = Path.Combine(directory, name + " - Copy.json");
            using (var writer = new StreamWriter(new FileStream(copy, FileMode.CreateNew)))
                writer.Write(name);
            Exception rejected = null;
            bool fired = false;
            void Reenter(string message, string trace, LogType type)
            {
                if (fired || !message.Contains(Path.GetFileName(copy)))
                    return;
                fired = true;
                try
                {
                    StartOwned(name + "-nested", 10, 30);
                }
                catch (Exception error)
                {
                    rejected = error;
                }
            }
            Application.logMessageReceived += Reenter;
            try
            {
                var result = StartOwned(name, 10, 30);
                Assert.IsTrue(fired);
                Assert.IsInstanceOf<InvalidOperationException>(rejected);
                return result;
            }
            finally
            {
                Application.logMessageReceived -= Reenter;
                if (File.Exists(copy) && File.ReadAllText(copy) == name)
                    File.Delete(copy);
            }
        }

        private sealed class RefreshBackend : IPlayScenarioRecordingBackend, IPlayScenarioRecordingSession
        {
            public Action Callback;

            public IPlayScenarioRecordingSession Begin(Action<PlayScenarioRecordedTarget> click, Action<string> diagnose) => this;

            public void Refresh() => Callback();

            public void Dispose() { }
        }

        private static void RefreshMustNotInterruptReplacement(string name)
        {
            var previous = PlayScenarioRecordingService.Backend;
            var backend = new RefreshBackend();
            try
            {
                PlayScenarioRecordingService.Backend = backend;
                string first = (string)StartOwned(name + "-refresh", 10, 30)["recording_id"];
                string next = null;
                backend.Callback = () =>
                {
                    PlayScenarioRecordingService.Cancel(first);
                    PlayScenarioRecordingService.Backend = previous;
                    next = (string)StartOwned(name + "-next", 10, 30)["recording_id"];
                    throw new InvalidOperationException("Old refresh failed");
                };
                typeof(PlayScenarioRecordingService)
                    .GetMethod("Refresh", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
                    .Invoke(null, null);
                Assert.IsNotNull(next);
                Assert.AreEqual("recording", (string)PlayScenarioRecordingService.Status(next)["status"]);
                PlayScenarioRecordingService.Cancel(next);
            }
            finally
            {
                PlayScenarioRecordingService.Backend = previous;
            }
        }

        private static JObject StopWithReentrantObserver(string id, string name)
        {
            string directory = Path.Combine(Path.GetDirectoryName(Application.dataPath), "ProjectSettings/MCPForUnity/PlayScenarios");
            Directory.CreateDirectory(directory);
            string copy = Path.Combine(directory, name + " - Copy.json");
            string content = "recording test marker " + id;
            string path = Path.Combine(directory, name + ".json");
            using (var writer = new StreamWriter(new FileStream(copy, FileMode.CreateNew)))
                writer.Write(content);
            bool fired = false;
            int warnings = 0;
            bool created = false;
            Exception rejected = null;
            void Reenter(string message, string trace, LogType type)
            {
                if (!message.Contains(Path.GetFileName(copy)))
                    return;
                if (++warnings == 2)
                {
                    using var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew));
                    writer.Write(content);
                    created = true;
                    return;
                }
                if (fired)
                    return;
                fired = true;
                try
                {
                    PlayScenarioRecordingService.Cancel(id);
                    PlayScenarioRecordingService.Start(name + "-replacement", 10, 30);
                }
                catch (Exception error)
                {
                    rejected = error;
                }
            }
            Application.logMessageReceived += Reenter;
            try
            {
                Assert.Throws<IOException>(() => PlayScenarioRecordingService.Stop(id));
                Assert.IsTrue(fired && created);
                Assert.AreEqual(content, File.ReadAllText(path));
                Assert.IsFalse((bool)PlayScenarioRecordingService.Status(id)["saved"]);
                File.Delete(path);
                created = false;
                JObject saved = PlayScenarioRecordingService.Stop(id);
                if ((bool)saved["saved"] && (string)saved["recording_id"] == id)
                    SessionState.SetString(VersionKey, DraftVersion(name));
                Assert.IsInstanceOf<InvalidOperationException>(rejected);
                Assert.AreEqual(id, (string)saved["recording_id"]);
                return saved;
            }
            finally
            {
                Application.logMessageReceived -= Reenter;
                if (created && File.Exists(path) && File.ReadAllText(path) == content)
                    File.Delete(path);
                if (File.Exists(copy) && File.ReadAllText(copy) == content)
                    File.Delete(copy);
            }
        }

        private static string DraftVersion(string name)
        {
            // The optional uGUI assembly does not have editor internals access.
            var store = new PlayScenarioStore(Path.GetDirectoryName(Application.dataPath));
            return (string)
                typeof(PlayScenarioStore)
                    .GetMethod("Version", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                    .Invoke(store, new object[] { name });
        }

        [UnityTearDown]
        public IEnumerator RestoreSceneAndRemoveOwnedTestArtifacts()
        {
            EditorApplication.isPaused = false;
            try
            {
                JObject current = PlayScenarioRecordingService.Status();
                if (
                    SessionState.GetString(OwnerKey, "") == (string)current["recording_id"]
                    && !(bool)current["saved"]
                    && (string)current["status"] != "cancelled"
                )
                    PlayScenarioRecordingService.Cancel((string)current["recording_id"]);
            }
            catch (InvalidOperationException) { /* No in-memory recording survives a domain reload. */ }
            if (EditorApplication.isPlaying)
                yield return new ExitPlayMode();
            string name = SessionState.GetString(NameKey, "");
            string version = SessionState.GetString(VersionKey, "");
            if (!string.IsNullOrEmpty(name) && version.Length > 0 && DraftVersion(name) == version)
            {
                var store = new PlayScenarioStore(Path.GetDirectoryName(Application.dataPath));
                typeof(PlayScenarioStore)
                    .GetMethod("DeleteDraft", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                    .Invoke(store, new object[] { name, version });
            }
            string scenePath = SessionState.GetString(SceneKey, "");
            string guid = SessionState.GetString(SceneGuidKey, "");
            if (!string.IsNullOrEmpty(scenePath) && guid.Length > 0 && AssetDatabase.AssetPathToGUID(scenePath) == guid)
            {
                Scene owned = SceneManager.GetSceneByPath(scenePath);
                if (owned.IsValid() && owned.isLoaded)
                {
                    if (SceneManager.sceneCount == 1)
                        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                    for (int index = 0; index < SceneManager.sceneCount; index++)
                    {
                        Scene other = SceneManager.GetSceneAt(index);
                        if (other != owned)
                        {
                            SceneManager.SetActiveScene(other);
                            break;
                        }
                    }
                    EditorSceneManager.CloseScene(owned, true);
                }
                if (AssetDatabase.AssetPathToGUID(scenePath) == guid)
                    AssetDatabase.DeleteAsset(scenePath);
            }
            if (SessionState.GetBool(BootstrapKey, false))
            {
                Scene current = SceneManager.GetActiveScene();
                Assert.IsTrue(SceneManager.sceneCount == 1 && current.rootCount == 0 && !current.isDirty && string.IsNullOrEmpty(current.path));
                EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
            }
            SessionState.EraseBool(BootstrapKey);
            SessionState.EraseString(SceneKey);
            SessionState.EraseString(VersionKey);
            SessionState.EraseString(SceneGuidKey);
            SessionState.EraseString(NameKey);
            SessionState.EraseString(ExitIdKey);
            SessionState.EraseString(OwnerKey);
        }
    }
}

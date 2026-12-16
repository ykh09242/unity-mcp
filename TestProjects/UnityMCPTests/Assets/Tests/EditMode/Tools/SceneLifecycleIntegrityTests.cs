using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Runtime.Helpers;
using MCPForUnityTests.Editor.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace MCPForUnityTests.Editor.Tools
{
    public class SceneLifecycleIntegrityTests
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.I1)]
        private static extern bool CreateSymbolicLinkW(string link, string target, int flags);

        [DllImport("libc", SetLastError = true)]
        private static extern int symlink(string target, string link);

        private Scene originalActive;
        private Scene first;
        private Scene second;
        private List<Scene> ownedScenes;
        private UnityEngine.Object[] originalSelection;
        private UnityEngine.Object originalActiveObject;
        private string assetRoot;
        private string sceneName;
        private string firstPath;
        private string secondPath;
        private bool ownsAssetRoot;
        private bool capturedState;
        private readonly PrefabTestSceneFixture testScene = new PrefabTestSceneFixture();

        [OneTimeSetUp]
        public void PrepareRunnerBootstrap() => testScene.PrepareRunnerBootstrap();

        [OneTimeTearDown]
        public void RestoreRunnerBootstrap() => testScene.RestoreRunnerBootstrap();

        [SetUp]
        public void SetUp()
        {
            capturedState = false;
            ownsAssetRoot = false;
            ownedScenes = new List<Scene>();
            if (PrefabStageUtility.GetCurrentPrefabStage() != null)
                Assert.Ignore("This fixture does not change an existing Prefab Stage or its lookup context.");
            originalActive = SceneManager.GetActiveScene();
            originalSelection = Selection.objects;
            originalActiveObject = Selection.activeObject;
            capturedState = true;
            assetRoot = "Assets/__McpSceneLifecycleIntegrity_" + Guid.NewGuid().ToString("N");
            sceneName = "SceneIntegrity_" + Guid.NewGuid().ToString("N");
            Assert.IsFalse(AssetDatabase.IsValidFolder(assetRoot));
            Assert.IsFalse(Directory.Exists(SystemPath(assetRoot)));
            string guid = AssetDatabase.CreateFolder("Assets", assetRoot.Substring("Assets/".Length));
            ownsAssetRoot = !string.IsNullOrEmpty(guid);
            Assert.IsTrue(ownsAssetRoot);
            Assert.AreEqual(assetRoot, AssetDatabase.GUIDToAssetPath(guid));
            Assert.IsTrue(AssetDatabase.IsValidFolder(assetRoot));
            Assert.IsNotEmpty(AssetDatabase.CreateFolder(assetRoot, "First"));
            Assert.IsNotEmpty(AssetDatabase.CreateFolder(assetRoot, "Second"));
            firstPath = assetRoot + "/First/" + sceneName + ".unity";
            secondPath = assetRoot + "/Second/" + sceneName + ".unity";
            first = testScene.Create("SceneIntegrity_", Guid.NewGuid().ToString("N"));
            Assert.IsTrue(EditorSceneManager.SaveScene(first, firstPath));
            second = NewOwnedScene();
            Assert.IsTrue(EditorSceneManager.SaveScene(second, secondPath));
            Assert.AreEqual(first.name, second.name);
            Assert.AreNotEqual(first.path, second.path);
            Assert.Less(SceneIndex(first), SceneIndex(second));
            Assert.IsTrue(SceneManager.SetActiveScene(first));
        }

        [TearDown]
        public void TearDown()
        {
            if (!capturedState)
                return;
            try
            {
                if (originalActive.IsValid() && originalActive.isLoaded)
                    SceneManager.SetActiveScene(originalActive);
                foreach (Scene scene in ownedScenes.AsEnumerable().Reverse())
                {
                    if (!scene.IsValid())
                        continue;
                    foreach (GameObject root in scene.isLoaded ? scene.GetRootGameObjects() : Array.Empty<GameObject>())
                    {
                        Undo.ClearUndo(root);
                        Undo.ClearUndo(root.transform);
                        UnityEngine.Object.DestroyImmediate(root);
                    }
                    Assert.IsTrue(EditorSceneManager.CloseScene(scene, true), "Only a captured owned additive scene is closed.");
                }
                if (first.IsValid())
                {
                    Assert.IsTrue(
                        first.path.StartsWith(assetRoot + "/", StringComparison.Ordinal),
                        "The captured first scene must remain inside its owned folder."
                    );
                    if (first.isLoaded && SceneManager.sceneCount == 1)
                        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    else
                        Assert.IsTrue(EditorSceneManager.CloseScene(first, true), "Only the captured first fixture scene is closed, including after Save As.");
                }
                testScene.Close();
                if (ownsAssetRoot)
                {
                    Assert.IsTrue(assetRoot.StartsWith("Assets/__McpSceneLifecycleIntegrity_", StringComparison.Ordinal));
                    Assert.IsTrue(AssetDatabase.DeleteAsset(assetRoot), "Only the exact successfully created fixture folder is deleted.");
                }
            }
            finally
            {
                if (originalActive.IsValid() && originalActive.isLoaded)
                    SceneManager.SetActiveScene(originalActive);
                Selection.objects = originalSelection;
                Selection.activeObject = originalActiveObject;
            }
        }

        private Scene NewOwnedScene()
        {
            Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            ownedScenes.Add(scene);
            Assert.IsTrue(scene.IsValid() && scene.isLoaded);
            return scene;
        }

        private static string SystemPath(string assetPath) => Path.Combine(Application.dataPath, assetPath.Substring("Assets/".Length));

        private static JObject Call(JObject request) => JObject.FromObject(ManageScene.HandleCommand(request));

        private static void Success(JObject response) => Assert.IsTrue(response.Value<bool>("success"), response.ToString());

        private static Scene[] LoadedScenes() => Enumerable.Range(0, SceneManager.sceneCount).Select(SceneManager.GetSceneAt).ToArray();

        private static int SceneIndex(Scene scene) => Array.IndexOf(LoadedScenes(), scene);

        [Test]
        public void SaveAsRequiresOptInForExistingDestination()
        {
            string destination = assetRoot + "/Destination.unity";
            File.Copy(SystemPath(secondPath), SystemPath(destination));
            AssetDatabase.ImportAsset(destination);
            byte[] before = File.ReadAllBytes(SystemPath(destination));
            var request = new JObject { ["action"] = "save", ["path"] = destination };
            JObject refused = Call(request);
            Assert.IsFalse(refused.Value<bool>("success"), refused.ToString());
            CollectionAssert.AreEqual(before, File.ReadAllBytes(SystemPath(destination)));
            Assert.AreEqual(firstPath, EditorSceneManager.GetActiveScene().path);
            Success(Call(new JObject { ["action"] = "save", ["path"] = firstPath }));
            request["allow_overwrite"] = true;
            Success(Call(request));
            Assert.AreEqual(destination, EditorSceneManager.GetActiveScene().path);
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void CreateSaveFailurePreservesOpenScenesAndActiveScene(bool template, bool throws)
        {
            Scene[] before = LoadedScenes();
            Scene active = SceneManager.GetActiveScene();
            var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            var saveField = typeof(ManageScene).GetField("SaveCreatedScene", flags);
            var originalSave = saveField.GetValue(null);
            string path = assetRoot + "/Failed.unity";
            bool saveAttempted = false;
            try
            {
                saveField.SetValue(
                    null,
                    new Func<Scene, string, bool>(
                        (scene, destination) =>
                        {
                            saveAttempted = true;
                            if (throws)
                                throw new InvalidOperationException("injected save failure");
                            return false;
                        }
                    )
                );
                var method = typeof(ManageScene).GetMethod(template ? "CreateSceneFromTemplate" : "CreateScene", flags);
                object[] arguments = template ? new object[] { SystemPath(path), path, "3d_basic" } : new object[] { SystemPath(path), path };
                JObject response = JObject.FromObject(method.Invoke(null, arguments));
                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                Assert.IsTrue(saveAttempted, "The fixture must reach its injected save failure rather than fail earlier: " + response);
                CollectionAssert.AreEqual(before, LoadedScenes());
                Assert.AreEqual(active, SceneManager.GetActiveScene());
                Assert.IsFalse(File.Exists(SystemPath(path)));
            }
            finally
            {
                saveField.SetValue(null, originalSave);
            }
        }

        [Test]
        public void CreateSaveFailureReportsPartialOutput()
        {
            Scene[] before = LoadedScenes();
            var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            var saveField = typeof(ManageScene).GetField("SaveCreatedScene", flags);
            var originalSave = saveField.GetValue(null);
            string path = assetRoot + "/Partial.unity";
            try
            {
                saveField.SetValue(
                    null,
                    new Func<Scene, string, bool>(
                        (scene, destination) =>
                        {
                            File.WriteAllText(SystemPath(destination), "partial");
                            return false;
                        }
                    )
                );
                var method = typeof(ManageScene).GetMethod("CreateScene", flags);
                var response = JObject.FromObject(method.Invoke(null, new object[] { SystemPath(path), path }));
                Assert.IsFalse(response.Value<bool>("success"));
                StringAssert.Contains("partial output", response.ToString());
                Assert.IsTrue(File.Exists(SystemPath(path)));
                CollectionAssert.AreEqual(before, LoadedScenes());
            }
            finally
            {
                saveField.SetValue(null, originalSave);
            }
        }

        private JObject Select(string action, bool includeName = true)
        {
            var request = new JObject { ["action"] = action, ["scenePath"] = secondPath };
            if (includeName)
                request["sceneName"] = sceneName;
            return request;
        }

        [Test]
        public void SaveFailurePreservesPreexistingOutputDirectoryAndContent()
        {
            string directory = assetRoot + "/Existing";
            Assert.IsNotEmpty(AssetDatabase.CreateFolder(assetRoot, "Existing"));
            string directoryGuid = AssetDatabase.AssetPathToGUID(directory);
            string occupiedPath = directory + "/Occupied.unity";
            Assert.IsNotEmpty(AssetDatabase.CreateFolder(directory, "Occupied.unity"));
            string occupiedGuid = AssetDatabase.AssetPathToGUID(occupiedPath);
            string sentinel = SystemPath(occupiedPath + "/Retained.txt");
            File.WriteAllText(sentinel, "retain existing output");
            bool previousIgnore = LogAssert.ignoreFailingMessages;
            JObject response;
            try
            {
                // Unity emits a native save diagnostic when a directory occupies the destination file.
                LogAssert.ignoreFailingMessages = true;
                response = Call(new JObject { ["action"] = "save", ["path"] = occupiedPath });
            }
            finally
            {
                LogAssert.ignoreFailingMessages = previousIgnore;
            }

            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(directoryGuid, AssetDatabase.AssetPathToGUID(directory));
            Assert.AreEqual(occupiedGuid, AssetDatabase.AssetPathToGUID(occupiedPath));
            Assert.AreEqual("retain existing output", File.ReadAllText(sentinel));
        }

        [TestCase("create", "rooted")]
        [TestCase("create", "traversal")]
        [TestCase("create", "invalid_leaf")]
        [TestCase("create", "invalid_ancestor")]
        [TestCase("save", "rooted")]
        [TestCase("save", "traversal")]
        [TestCase("save", "invalid_leaf")]
        [TestCase("save", "invalid_ancestor")]
        [TestCase("load", "rooted")]
        [TestCase("load", "traversal")]
        [TestCase("load", "invalid_leaf")]
        [TestCase("load", "invalid_ancestor")]
        public void HostileScenePath_IsRejectedBeforeSceneOrFilesystemChanges(string action, string kind)
        {
            string path =
                kind == "rooted" ? SystemPath(assetRoot + "/First")
                : kind == "traversal" ? assetRoot + "/Second/../First"
                : kind == "invalid_ancestor" ? assetRoot + "/Bad?Directory"
                : assetRoot + "/First";
            string name = kind == "invalid_leaf" ? sceneName + "?" : sceneName;
            Scene[] before = LoadedScenes();
            string[] files = Directory.GetFiles(SystemPath(assetRoot), "*", SearchOption.AllDirectories);
            bool wasDirty = first.isDirty;

            var response = Call(
                new JObject
                {
                    ["action"] = action,
                    ["path"] = path,
                    ["name"] = name,
                }
            );

            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.StartsWith("Invalid scene path:", response.Value<string>("error"));
            CollectionAssert.AreEqual(before, LoadedScenes());
            Assert.AreEqual(first, SceneManager.GetActiveScene());
            Assert.AreEqual(wasDirty, first.isDirty);
            CollectionAssert.AreEquivalent(files, Directory.GetFiles(SystemPath(assetRoot), "*", SearchOption.AllDirectories));
            Assert.IsFalse(Directory.Exists(SystemPath(assetRoot + "/Bad?Directory")));
        }

        [TestCase("create")]
        [TestCase("save")]
        [TestCase("load")]
        public void SceneNameWithDirectory_IsRejectedBeforeMutation(string action)
        {
            Scene[] before = LoadedScenes();
            var response = Call(
                new JObject
                {
                    ["action"] = action,
                    ["path"] = assetRoot + "/First",
                    ["name"] = "../Rejected",
                }
            );
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.StartsWith("Invalid scene path:", response.Value<string>("error"));
            CollectionAssert.AreEqual(before, LoadedScenes());
            Assert.AreEqual(first, SceneManager.GetActiveScene());
            Assert.IsFalse(File.Exists(SystemPath(assetRoot + "/Rejected.unity")));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ExactPath_ActivatesLaterSceneWithSameName(bool includeName)
        {
            Success(Call(Select("set_active_scene", includeName)));
            Assert.AreEqual(second, SceneManager.GetActiveScene());
            Success(Call(Select("set_active_scene", includeName)));
            Assert.AreEqual(second, SceneManager.GetActiveScene(), "Selecting the active scene again must preserve its exact identity.");
            Assert.IsTrue(first.isLoaded);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ExactPath_ClosesLaterSceneWithSameName(bool includeName)
        {
            JObject request = Select("close_scene", includeName);
            request["removeScene"] = true;
            Success(Call(request));
            Assert.IsTrue(first.IsValid() && first.isLoaded);
            Assert.IsFalse(second.IsValid() && second.isLoaded);
        }

        [Test]
        public void Unload_RetainsHierarchyEntryButReportsOnlyLoadedScenes()
        {
            int loadedBefore = LoadedScenes().Count(scene => scene.isLoaded);
            Scene[] before = LoadedScenes();
            JObject response = Call(Select("close_scene"));
            Success(response);
            CollectionAssert.AreEqual(before, LoadedScenes());
            Assert.IsTrue(first.isLoaded);
            Assert.IsTrue(second.IsValid());
            Assert.IsFalse(second.isLoaded);
            Assert.AreEqual(loadedBefore - 1, response["data"].Value<int>("loadedSceneCount"));

            JObject query = Call(new JObject { ["action"] = "get_loaded_scenes" });
            Success(query);
            Assert.AreEqual($"{loadedBefore - 1} scene(s) loaded.", query.Value<string>("message"));
            JToken unloaded = query["data"]["scenes"].Single(scene => scene.Value<string>("path") == secondPath);
            Assert.IsFalse(unloaded.Value<bool>("isLoaded"));
            Assert.AreEqual(0, unloaded.Value<int>("rootCount"));
        }

        [Test]
        public void RemovePreviouslyUnloadedScene_PreservesLoadedScenes()
        {
            Assert.IsTrue(EditorSceneManager.CloseScene(second, false));
            Scene[] loadedBefore = LoadedScenes().Where(scene => scene.isLoaded).ToArray();
            JObject request = Select("close_scene");
            request["removeScene"] = true;
            JObject response = Call(request);
            Success(response);
            CollectionAssert.AreEqual(loadedBefore, LoadedScenes().Where(scene => scene.isLoaded).ToArray());
            Assert.AreEqual(loadedBefore.Length, response["data"].Value<int>("loadedSceneCount"));
            Assert.IsFalse(second.IsValid());
            Assert.AreEqual(first, SceneManager.GetActiveScene());
        }

        [Test]
        public void AdditiveLoad_WithRetainedUnloadedScene_ReportsOnlyLoadedScenes()
        {
            Assert.IsTrue(EditorSceneManager.CloseScene(second, false));
            Scene third = NewOwnedScene();
            string thirdPath = assetRoot + "/Third.unity";
            Assert.IsTrue(EditorSceneManager.SaveScene(third, thirdPath));
            Assert.IsTrue(EditorSceneManager.CloseScene(third, true));
            int loadedBefore = LoadedScenes().Count(scene => scene.isLoaded);
            JObject response = Call(
                new JObject
                {
                    ["action"] = "load",
                    ["path"] = thirdPath,
                    ["additive"] = true,
                }
            );
            Scene loaded = SceneManager.GetSceneByPath(thirdPath);
            if (loaded.IsValid() && loaded.isLoaded)
                ownedScenes.Add(loaded);
            Success(response);
            Assert.IsTrue(loaded.IsValid() && loaded.isLoaded);
            Assert.IsTrue(first.isLoaded);
            Assert.IsTrue(second.IsValid() && !second.isLoaded);
            Assert.AreEqual(loadedBefore + 1, response["data"].Value<int>("loadedSceneCount"));
        }

        [TestCase(false, true)]
        [TestCase(true, true)]
        [TestCase(false, false)]
        [TestCase(true, false)]
        public void BuildSettingsIndices_CountOnlyEnabledScenes(bool firstEnabled, bool secondEnabled)
        {
            EditorBuildSettingsScene[] original = EditorBuildSettings.scenes;
            Scene[] before = LoadedScenes();
            try
            {
                EditorBuildSettings.scenes = new[]
                {
                    new EditorBuildSettingsScene(firstPath, firstEnabled),
                    new EditorBuildSettingsScene(secondPath, secondEnabled),
                };
                JObject response = Call(new JObject { ["action"] = "get_build_settings" });
                Success(response);
                var rows = (JArray)response["data"];
                Assert.AreEqual(2, rows.Count);
                Assert.AreEqual(firstPath, rows[0].Value<string>("path"));
                Assert.AreEqual(secondPath, rows[1].Value<string>("path"));
                Assert.AreEqual(firstEnabled, rows[0].Value<bool>("enabled"));
                Assert.AreEqual(secondEnabled, rows[1].Value<bool>("enabled"));
                Assert.AreEqual(firstEnabled ? 0 : -1, rows[0].Value<int>("buildIndex"));
                Assert.AreEqual(secondEnabled ? (firstEnabled ? 1 : 0) : -1, rows[1].Value<int>("buildIndex"));
                CollectionAssert.AreEqual(before, LoadedScenes());
                Assert.AreEqual(first, SceneManager.GetActiveScene());
            }
            finally
            {
                EditorBuildSettings.scenes = original;
            }
        }

        [Test]
        public void MoveToScene_DuplicateRootsRequireIdAndUndoRestoresSelectedRoot()
        {
            var selected = new GameObject("DuplicateMoveRoot");
            var other = new GameObject("DuplicateMoveRoot");
            other.SetActive(false);
            JObject request = Select("move_to_scene");
            request["target"] = selected.name;
            var ambiguous = Call(request);
            Assert.IsFalse(ambiguous.Value<bool>("success"), ambiguous.ToString());
            StringAssert.Contains("multiple", ambiguous.Value<string>("error"));
            Assert.AreEqual(first, selected.scene);
            Assert.AreEqual(first, other.scene);

            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            request["target"] = selected.GetInstanceIDCompat();
            var response = Call(request);
            Success(response);
            Assert.AreEqual(selected.GetInstanceIDCompat(), response["data"].Value<int>("instanceID"));
            Assert.AreEqual(firstPath, response["data"].Value<string>("sourceScenePath"));
            Assert.AreEqual(first.handle, response["data"].Value<int>("sourceSceneHandle"));
            Assert.AreEqual(second, selected.scene);
            Assert.AreEqual(first, other.scene);
            Undo.FlushUndoRecordObjects();
            Undo.CollapseUndoOperations(group);
            Undo.PerformUndo();
            Assert.AreEqual(first, selected.scene);
            Assert.AreEqual(first, other.scene);
        }

        [Test]
        public void MoveToScene_DuplicatePathsAcrossLoadedScenesDoNotMove()
        {
            var firstRoot = new GameObject("DuplicatePathRoot");
            var secondRoot = new GameObject("DuplicatePathRoot");
            SceneManager.MoveGameObjectToScene(secondRoot, second);
            secondRoot.SetActive(false);
            JObject request = Select("move_to_scene");
            request["target"] = "/DuplicatePathRoot";
            var response = Call(request);
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("multiple", response.Value<string>("error"));
            Assert.AreEqual(first, firstRoot.scene);
            Assert.AreEqual(second, secondRoot.scene);
        }

        [Test]
        public void MoveToScene_RootAndChildWithSameNameAreAmbiguous()
        {
            var root = new GameObject("MoveNameCollision");
            var parent = new GameObject("Parent");
            var child = new GameObject(root.name);
            child.transform.SetParent(parent.transform);
            JObject request = Select("move_to_scene");
            request["target"] = root.name;
            var response = Call(request);
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("multiple", response.Value<string>("error"));
            Assert.AreEqual(first, root.scene);
            Assert.AreEqual(first, child.scene);
        }

        [Test]
        public void MoveToScene_IntegerIdsNeverFallBackToNumericNames()
        {
            var missingName = new GameObject(int.MaxValue.ToString());
            var largeName = new GameObject("2147483648");
            var holder = new GameObject("ComponentHolder");
            var component = holder.AddComponent<BoxCollider>();
            var texture = new Texture2D(1, 1);
            var assetName = new GameObject(texture.GetInstanceIDCompat().ToString());
            SceneManager.MoveGameObjectToScene(missingName, second);
            SceneManager.MoveGameObjectToScene(largeName, second);
            SceneManager.MoveGameObjectToScene(assetName, second);
            try
            {
                JObject request = new JObject { ["action"] = "move_to_scene", ["scenePath"] = firstPath };
                foreach (long id in new long[] { int.MaxValue, 2147483648L, texture.GetInstanceIDCompat() })
                {
                    request["target"] = id;
                    var response = Call(request);
                    Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                    Assert.AreEqual(second, missingName.scene);
                    Assert.AreEqual(second, largeName.scene);
                    Assert.AreEqual(second, assetName.scene);
                    Assert.AreEqual(first, holder.scene);
                }
                request["target"] = missingName.name;
                Success(Call(request));
                Assert.AreEqual(first, missingName.scene);

                request["scenePath"] = secondPath;
                request["target"] = component.GetInstanceIDCompat();
                Success(Call(request));
                Assert.AreEqual(second, holder.scene);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(texture);
            }
        }

        [Test]
        public void MoveToScene_NumericNameAndLongNameRemainSupported()
        {
            var numeric = new GameObject("2147483647");
            JObject request = Select("move_to_scene");
            request["target"] = numeric.name;
            Success(Call(request));
            Assert.AreEqual(second, numeric.scene);

            var longNamed = new GameObject(new string('x', 1025));
            request["target"] = longNamed.GetInstanceIDCompat();
            var response = Call(request);
            Success(response);
            Assert.AreEqual(longNamed.GetInstanceIDCompat(), response["data"].Value<int>("instanceID"));
            Assert.AreEqual(second, longNamed.scene);
        }

        [Test]
        public void MoveToScene_UniqueInactiveSourceInAdditiveSceneAndChildRestriction()
        {
            var root = new GameObject("UniqueInactiveMoveRoot");
            var child = new GameObject("UniqueMoveChild");
            child.transform.SetParent(root.transform);
            SceneManager.MoveGameObjectToScene(root, second);
            root.SetActive(false);
            JObject request = new JObject
            {
                ["action"] = "move_to_scene",
                ["scenePath"] = firstPath,
                ["target"] = child.name,
            };
            var rejected = Call(request);
            Assert.IsFalse(rejected.Value<bool>("success"), rejected.ToString());
            StringAssert.Contains("not a root", rejected.Value<string>("error"));
            Assert.AreEqual(second, root.scene);
            request["target"] = root.name;
            var response = Call(request);
            Success(response);
            Assert.AreEqual(secondPath, response["data"].Value<string>("sourceScenePath"));
            Assert.AreEqual(first, root.scene);
            Assert.AreEqual(first, child.scene);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ExactPath_MovesOwnedRootToLaterSceneWithSameName(bool includeName)
        {
            var go = new GameObject("Owned_" + Guid.NewGuid().ToString("N"));
            Assert.AreEqual(first, go.scene);
            JObject request = Select("move_to_scene", includeName);
            request["target"] = go.GetInstanceIDCompat();
            Success(Call(request));
            Assert.AreEqual(second, go.scene);
            Assert.IsTrue(first.isLoaded);
        }

        [Test]
        public void MoveToScene_UndoRedoAndReload_PreservesBothSceneHierarchies()
        {
            var retained = new GameObject("RetainedSource");
            var go = new GameObject("MovedRoot");
            var child = new GameObject("MovedChild");
            child.transform.SetParent(go.transform, false);
            child.transform.localPosition = new Vector3(2, 3, 4);
            child.AddComponent<BoxCollider>().size = new Vector3(5, 6, 7);
            var destinationRoot = new GameObject("RetainedDestination");
            SceneManager.MoveGameObjectToScene(destinationRoot, second);
            Assert.IsTrue(EditorSceneManager.SaveScene(first, firstPath));
            Assert.IsTrue(EditorSceneManager.SaveScene(second, secondPath));

            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            JObject request = Select("move_to_scene");
            request["target"] = go.GetInstanceIDCompat();
            Success(Call(request));
            Undo.FlushUndoRecordObjects();
            Undo.CollapseUndoOperations(group);
            Assert.AreEqual(second, go.scene);
            Assert.IsTrue(first.isDirty && second.isDirty, "Moving a saved hierarchy must dirty both scenes.");
            Undo.PerformUndo();
            Assert.AreEqual(first, go.scene);
            Assert.AreEqual(first, child.scene);
            Assert.AreEqual(first, retained.scene);
            Assert.AreEqual(second, destinationRoot.scene);
            Undo.PerformRedo();
            Assert.AreEqual(second, go.scene);
            Assert.AreEqual(second, child.scene);
            Assert.AreEqual(go.transform, child.transform.parent);
            Assert.IsTrue(EditorSceneManager.SaveScene(first, firstPath));
            Assert.IsTrue(EditorSceneManager.SaveScene(second, secondPath));

            Assert.IsTrue(SceneManager.SetActiveScene(second));
            Assert.IsTrue(EditorSceneManager.CloseScene(first, true));
            first = EditorSceneManager.OpenScene(firstPath, OpenSceneMode.Additive);
            Assert.IsTrue(SceneManager.SetActiveScene(first));
            Assert.IsTrue(EditorSceneManager.CloseScene(second, true));
            ownedScenes.Remove(second);
            second = EditorSceneManager.OpenScene(secondPath, OpenSceneMode.Additive);
            ownedScenes.Add(second);
            CollectionAssert.AreEquivalent(new[] { "RetainedSource" }, first.GetRootGameObjects().Select(root => root.name));
            CollectionAssert.AreEquivalent(new[] { "RetainedDestination", "MovedRoot" }, second.GetRootGameObjects().Select(root => root.name));
            var reloaded = second.GetRootGameObjects().Single(root => root.name == "MovedRoot");
            Transform reloadedChild = reloaded.transform.Find("MovedChild");
            Assert.IsNotNull(reloadedChild);
            Assert.AreEqual(new Vector3(2, 3, 4), reloadedChild.localPosition);
            Assert.AreEqual(new Vector3(5, 6, 7), reloadedChild.GetComponent<BoxCollider>().size);
        }

        [TestCase("set_active_scene")]
        [TestCase("close_scene")]
        [TestCase("move_to_scene")]
        public void ConflictingSceneSelectors_DoNotMutateEitherScene(string action)
        {
            var go = new GameObject("Source");
            Scene[] before = LoadedScenes();
            JObject request = Select(action);
            request["target"] = go.GetInstanceIDCompat();
            request["sceneName"] = "OtherName";
            Assert.IsFalse(Call(request).Value<bool>("success"));
            request["sceneName"] = sceneName;
            request["scene_handle"] = MCPForUnity.Editor.Helpers.SceneValidation.SceneHandle(first);
            Assert.IsFalse(Call(request).Value<bool>("success"));
            CollectionAssert.AreEqual(before, LoadedScenes());
            Assert.AreEqual(first, SceneManager.GetActiveScene());
            Assert.AreEqual(first, go.scene);
            Assert.IsTrue(first.isLoaded && second.isLoaded);
        }

        [TestCase("set_active_scene")]
        [TestCase("close_scene")]
        [TestCase("move_to_scene")]
        public void MissingExplicitPath_DoesNotFallBackToMatchingName(string action)
        {
            var go = new GameObject("Owned_" + Guid.NewGuid().ToString("N"));
            Assert.AreEqual(first, go.scene);
            Scene[] before = LoadedScenes();
            JObject request = Select(action);
            request["scenePath"] = assetRoot + "/Missing.unity";
            request["target"] = go.GetInstanceIDCompat();
            Assert.IsFalse(Call(request).Value<bool>("success"));
            CollectionAssert.AreEqual(before, LoadedScenes());
            Assert.AreEqual(first, SceneManager.GetActiveScene());
            Assert.AreEqual(first, go.scene);
            Assert.IsTrue(first.isLoaded && second.isLoaded);
        }

        [TestCase("set_active_scene", "omitted")]
        [TestCase("close_scene", "null")]
        [TestCase("move_to_scene", "empty")]
        public void AmbiguousName_RejectsWithoutMutation(string action, string pathKind)
        {
            var go = new GameObject("Owned_" + Guid.NewGuid().ToString("N"));
            Scene[] before = LoadedScenes();
            JObject request = new JObject
            {
                ["action"] = action,
                ["sceneName"] = sceneName,
                ["target"] = go.GetInstanceIDCompat(),
            };
            if (pathKind != "omitted")
                request["scenePath"] = pathKind == "null" ? JValue.CreateNull() : new JValue("");
            JObject response = Call(request);
            Assert.IsFalse(response.Value<bool>("success"));
            StringAssert.Contains(firstPath, response.Value<string>("error"));
            StringAssert.Contains(secondPath, response.Value<string>("error"));
            CollectionAssert.AreEqual(before, LoadedScenes());
            Assert.AreEqual(first, SceneManager.GetActiveScene());
            Assert.AreEqual(first, go.scene);
            Assert.IsTrue(first.isLoaded && second.isLoaded);
        }

        [TestCase("missing_name")]
        [TestCase("unknown_template")]
        [TestCase("collision")]
        public void RejectedCreate_PerformsNoDirectoryOrScenePreparation(string kind)
        {
            string rejectedDir = assetRoot + "/Rejected";
            Scene[] before = LoadedScenes();
            JObject request = new JObject { ["action"] = "create", ["path"] = rejectedDir };
            if (kind == "unknown_template")
            {
                request["name"] = "New";
                request["template"] = "unknown";
            }
            if (kind == "collision")
            {
                request["name"] = sceneName;
                request["path"] = firstPath;
            }
            string guid = AssetDatabase.AssetPathToGUID(firstPath);
            Assert.IsFalse(Call(request).Value<bool>("success"));
            Assert.IsFalse(Directory.Exists(SystemPath(rejectedDir)));
            CollectionAssert.AreEqual(before, LoadedScenes());
            Assert.AreEqual(first, SceneManager.GetActiveScene());
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(firstPath));
        }

        [TestCase(null)]
        [TestCase("empty")]
        public void OccupiedSceneDirectoryIsRejectedBeforeReplacingSavedScenes(string template)
        {
            if (!Application.isBatchMode)
                Assert.Ignore("Scene replacement failure is exercised only in an isolated batch test Editor.");
            Scene[] before = LoadedScenes();
            if (before.Any(scene => string.IsNullOrEmpty(scene.path) || scene.isDirty))
                Assert.Ignore("This regression requires saved clean scenes so the replacement guard does not hide the destination failure.");
            SceneSetup[] setup = EditorSceneManager.GetSceneManagerSetup();
            string originalActivePath = originalActive.path;
            string destination = assetRoot + "/Occupied.unity";
            Assert.IsNotEmpty(AssetDatabase.CreateFolder(assetRoot, "Occupied.unity"));
            string guid = AssetDatabase.AssetPathToGUID(destination);
            string sentinel = SystemPath(destination + "/Retained.txt");
            File.WriteAllText(sentinel, "retained");
            bool previousIgnore = LogAssert.ignoreFailingMessages;
            try
            {
                LogAssert.ignoreFailingMessages = true;
                JObject response = Call(
                    new JObject
                    {
                        ["action"] = "create",
                        ["name"] = "Occupied",
                        ["path"] = assetRoot,
                        ["template"] = template,
                    }
                );
                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                CollectionAssert.AreEqual(before, LoadedScenes());
                Assert.AreEqual(first, SceneManager.GetActiveScene());
                Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(destination));
                Assert.AreEqual("retained", File.ReadAllText(sentinel));
            }
            finally
            {
                LogAssert.ignoreFailingMessages = previousIgnore;
                if (!before.SequenceEqual(LoadedScenes()))
                {
                    SceneSetup[] preserved = setup.Where(scene => scene.path != firstPath && scene.path != secondPath).ToArray();
                    if (preserved.Length == 0)
                        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    else
                        EditorSceneManager.RestoreSceneManagerSetup(preserved);
                    ownedScenes.Clear();
                    originalActive = SceneManager.GetSceneByPath(originalActivePath);
                }
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void FullFileSavePath_RoutesToRequestedDestination(bool backslashes)
        {
            string destination = assetRoot + "/Saved/Requested.unity";
            string originalGuid = AssetDatabase.AssetPathToGUID(firstPath);
            JObject response = Call(new JObject { ["action"] = "save", ["path"] = backslashes ? destination.Replace('/', '\\') : destination });
            Success(response);
            Assert.AreEqual(destination, first.path);
            Assert.AreEqual(destination, response["data"].Value<string>("path"));
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<SceneAsset>(destination));
            Assert.AreEqual(originalGuid, AssetDatabase.AssetPathToGUID(firstPath));
            Assert.AreEqual(first, SceneManager.GetActiveScene());
        }

        [TestCase("Backups")]
        [TestCase(".unity")]
        [TestCase("Backups.unity/")]
        [TestCase("")]
        public void SaveWithIncompleteDestination_PreservesDirtySceneAndFile(string suffix)
        {
            byte[] original = File.ReadAllBytes(SystemPath(firstPath));
            var marker = new GameObject("UnsavedMarker");
            Assert.AreEqual(first, marker.scene);
            Assert.IsTrue(EditorSceneManager.MarkSceneDirty(first));
            string destination = suffix.Length == 0 ? "" : assetRoot + "/" + suffix;
            JObject response = Call(new JObject { ["action"] = "save", ["path"] = destination });
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(first, SceneManager.GetActiveScene());
            Assert.AreEqual(firstPath, first.path);
            Assert.IsTrue(first.isDirty);
            CollectionAssert.AreEqual(original, File.ReadAllBytes(SystemPath(firstPath)));
        }

        [TestCase("")]
        [TestCase("/Other.unity")]
        public void ExplicitName_KeepsPrecedenceOverPathFilename(string suffix)
        {
            string destination = assetRoot + "/Named.unity";
            Success(
                Call(
                    new JObject
                    {
                        ["action"] = "save",
                        ["name"] = "Named",
                        ["path"] = assetRoot + suffix,
                    }
                )
            );
            Assert.AreEqual(destination, first.path);
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<SceneAsset>(destination));
            Assert.IsFalse(File.Exists(SystemPath(assetRoot + "/Other.unity")));
        }

        [Test]
        public void UntitledOwnedAdditiveScene_SaveAsUsesFullPath()
        {
            Scene untitled = NewOwnedScene();
            Assert.IsEmpty(untitled.path);
            if (SceneManager.GetActiveScene() != untitled)
                Assert.IsTrue(SceneManager.SetActiveScene(untitled));
            Assert.AreEqual(untitled, SceneManager.GetActiveScene());
            string destination = assetRoot + "/UntitledSaved.unity";
            Success(Call(new JObject { ["action"] = "save", ["path"] = destination }));
            Assert.AreEqual(destination, untitled.path);
            Assert.IsTrue(first.isLoaded && second.isLoaded);
        }

        [Test]
        public void SaveWithoutPath_KeepsCurrentFile()
        {
            string guid = AssetDatabase.AssetPathToGUID(firstPath);
            Success(Call(new JObject { ["action"] = "save" }));
            Assert.AreEqual(firstPath, first.path);
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(firstPath));
        }

        [Test]
        public void SaveCurrentScene_RejectsAncestorChangedToLinkBeforeOverwriting()
        {
            string owner = Path.GetFullPath(SystemPath(assetRoot)) + Path.DirectorySeparatorChar;
            string original = SystemPath(assetRoot + "/First");
            string retained = SystemPath(assetRoot + "/RetainedFirst");
            string target = SystemPath(assetRoot + "/OwnedOutside");
            foreach (string path in new[] { original, retained, target })
                StringAssert.StartsWith(owner, Path.GetFullPath(path));
            Directory.CreateDirectory(target);
            string sentinel = Path.Combine(target, sceneName + ".unity");
            File.WriteAllText(sentinel, "owned sentinel");
            Directory.Move(original, retained);
            bool linked = false;
            try
            {
                linked = Application.platform == RuntimePlatform.WindowsEditor ? CreateSymbolicLinkW(original, target, 1 | 2) : symlink(target, original) == 0;
                if (!linked)
                    Assert.Ignore("Owned symbolic-link creation unavailable: " + Marshal.GetLastWin32Error());
                Scene[] before = LoadedScenes();
                var response = Call(new JObject { ["action"] = "save" });
                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                StringAssert.Contains("symbolic links or junctions", response.Value<string>("error"));
                Assert.AreEqual("owned sentinel", File.ReadAllText(sentinel));
                CollectionAssert.AreEqual(before, LoadedScenes());
                Assert.AreEqual(first, SceneManager.GetActiveScene());
            }
            finally
            {
                // Remove only the link itself, then restore the exact captured owned directory.
                if (linked)
                    Directory.Delete(original);
                Directory.Move(retained, original);
            }
        }

        [Test]
        public void AdditivePathLoad_PreservesAllExistingScenes()
        {
            Assert.IsTrue(EditorSceneManager.CloseScene(second, true));
            Scene[] before = LoadedScenes();
            JObject response = Call(
                new JObject
                {
                    ["action"] = "load",
                    ["path"] = secondPath,
                    ["additive"] = true,
                }
            );
            Scene loaded = SceneManager.GetSceneByPath(secondPath);
            if (loaded.IsValid() && loaded.isLoaded)
                ownedScenes.Add(loaded);
            Success(response);
            Assert.IsTrue(loaded.IsValid() && loaded.isLoaded);
            CollectionAssert.IsSubsetOf(before, LoadedScenes());
            Assert.AreEqual(before.Length + 1, SceneManager.sceneCount);
            Assert.IsTrue(first.isLoaded);
        }

        [TestCase("load_additive")]
        [TestCase("close_dirty")]
        public void ExistingLoadAndDirtyCloseGuards_PreserveOwnedScenes(string kind)
        {
            Scene[] before = LoadedScenes();
            JObject request;
            if (kind == "load_additive")
                request = new JObject
                {
                    ["action"] = "load",
                    ["path"] = secondPath,
                    ["additive"] = true,
                };
            else
            {
                Assert.IsTrue(EditorSceneManager.MarkSceneDirty(second));
                request = Select("close_scene");
                request["removeScene"] = true;
            }
            Assert.IsFalse(Call(request).Value<bool>("success"));
            CollectionAssert.AreEqual(before, LoadedScenes());
            Assert.IsTrue(first.isLoaded && second.isLoaded);
        }

        [TestCase("negative")]
        [TestCase("null")]
        [TestCase("true")]
        [TestCase("false")]
        public void InvalidOrUnparsedBuildIndex_PerformsNoLoad(string kind)
        {
            JToken index =
                kind == "negative" ? new JValue(-1)
                : kind == "null" ? JValue.CreateNull()
                : new JValue(kind == "true");
            Scene[] before = LoadedScenes();
            Assert.IsFalse(
                Call(
                        new JObject
                        {
                            ["action"] = "load",
                            ["buildIndex"] = index,
                            ["additive"] = true,
                        }
                    )
                    .Value<bool>("success")
            );
            CollectionAssert.AreEqual(before, LoadedScenes());
            Assert.AreEqual(first, SceneManager.GetActiveScene());
        }
    }
}

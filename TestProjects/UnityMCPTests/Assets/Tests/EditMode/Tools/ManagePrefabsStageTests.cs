using System;
using System.IO;
using System.Linq;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Editor.Tools.GameObjects;
using MCPForUnity.Editor.Tools.Prefabs;
using MCPForUnity.Runtime.Helpers;
using MCPForUnityTests.Editor.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using static MCPForUnityTests.Editor.TestUtilities;
using Object = UnityEngine.Object;

namespace MCPForUnityTests.Editor.Tools
{
    public class ManagePrefabsStageTests
    {
        private readonly PrefabTestSceneFixture sceneFixture = new PrefabTestSceneFixture();
        private string tempDirectory;
        private string tempDirectoryGuid;
        private Object[] originalSelection;
        private Object originalActiveObject;
        private Scene originalActiveScene;
        private bool capturedState;

        [OneTimeSetUp]
        public void OneTimeSetUp() => sceneFixture.PrepareRunnerBootstrap();

        [OneTimeTearDown]
        public void OneTimeTearDown() => sceneFixture.RestoreRunnerBootstrap();

        [SetUp]
        public void SetUp()
        {
            capturedState = false;
            tempDirectory = null;
            tempDirectoryGuid = null;
            if (PrefabStageUtility.GetCurrentPrefabStage() != null)
                Assert.Ignore("This fixture preserves the existing Prefab Stage, including unsaved changes.");
            originalSelection = Selection.objects;
            originalActiveObject = Selection.activeObject;
            originalActiveScene = SceneManager.GetActiveScene();
            capturedState = true;
            Scene ownedScene = sceneFixture.Create("McpPrefabStage_", Guid.NewGuid().ToString("N"));
            tempDirectory = "Assets/ManagePrefabsStageTests_" + Guid.NewGuid().ToString("N");
            Assert.IsFalse(AssetDatabase.IsValidFolder(tempDirectory));
            Assert.IsFalse(Directory.Exists(Path.Combine(Application.dataPath, tempDirectory.Substring("Assets/".Length))));
            tempDirectoryGuid = AssetDatabase.CreateFolder("Assets", tempDirectory.Substring("Assets/".Length));
            Assert.IsNotEmpty(tempDirectoryGuid);
            string scenePath = tempDirectory + "/" + ownedScene.name + ".unity";
            Assert.IsTrue(EditorSceneManager.SaveScene(ownedScene, scenePath));
            Assert.AreEqual(scenePath, ownedScene.path);
        }

        [TearDown]
        public void TearDown()
        {
            if (!capturedState)
                return;
            try
            {
                CloseOwnedPrefabStage();
                sceneFixture.Close();
                if (!string.IsNullOrEmpty(tempDirectoryGuid))
                {
                    StringAssert.StartsWith("Assets/ManagePrefabsStageTests_", tempDirectory);
                    Assert.AreEqual(tempDirectoryGuid, AssetDatabase.AssetPathToGUID(tempDirectory));
                    Assert.IsTrue(AssetDatabase.DeleteAsset(tempDirectory));
                }
            }
            finally
            {
                if (originalActiveScene.IsValid() && originalActiveScene.isLoaded)
                    SceneManager.SetActiveScene(originalActiveScene);
                Selection.objects = originalSelection;
                Selection.activeObject = originalActiveObject;
            }
        }

        private void CloseOwnedPrefabStage()
        {
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage == null)
                return;
            Assert.IsNotEmpty(tempDirectoryGuid);
            Assert.AreEqual(tempDirectoryGuid, AssetDatabase.AssetPathToGUID(tempDirectory));
            StringAssert.StartsWith(tempDirectory + "/", stage.assetPath, "A foreign Prefab Stage must never be closed by this fixture.");
            if (stage.scene.isDirty)
            {
                var saved = ToJObject(ManagePrefabs.HandleCommand(new JObject { ["action"] = "save_prefab_stage" }));
                Assert.IsTrue(saved.Value<bool>("success"), saved.ToString());
            }
            StageUtility.GoToMainStage();
        }

        [Test]
        public void OpenPrefabStage_RequiresPrefabPath()
        {
            var result = ToJObject(ManagePrefabs.HandleCommand(new JObject { ["action"] = "open_prefab_stage" }));

            Assert.IsFalse(result.Value<bool>("success"));
            StringAssert.Contains("prefabPath", result.Value<string>("error"));
        }

        [Test]
        public void OpenPrefabStage_RejectsNonPrefabPath()
        {
            var result = ToJObject(ManagePrefabs.HandleCommand(new JObject { ["action"] = "open_prefab_stage", ["prefabPath"] = "Assets/Temp/NotPrefab.txt" }));

            Assert.IsFalse(result.Value<bool>("success"));
            StringAssert.Contains(".prefab", result.Value<string>("error"));
        }

        [Test]
        public void OpenPrefabStage_OpensPrefabStageAndReturnsStageData()
        {
            string prefabPath = CreateTestPrefab("OpenStageRoot");

            try
            {
                var result = ToJObject(ManagePrefabs.HandleCommand(new JObject { ["action"] = "open_prefab_stage", ["prefabPath"] = prefabPath }));

                Assert.IsTrue(result.Value<bool>("success"));
                Assert.AreEqual(prefabPath, result["data"].Value<string>("prefabPath"));
                Assert.AreEqual(prefabPath, result["data"].Value<string>("openedPrefabPath"));
                Assert.AreEqual("OpenStageRoot", result["data"].Value<string>("rootName"));

                var stage = PrefabStageUtility.GetCurrentPrefabStage();
                Assert.IsNotNull(stage);
                Assert.AreEqual(prefabPath, stage.assetPath);

                var closeResult = ToJObject(ManagePrefabs.HandleCommand(new JObject { ["action"] = "close_prefab_stage" }));
                Assert.IsTrue(closeResult.Value<bool>("success"));
                Assert.IsNull(PrefabStageUtility.GetCurrentPrefabStage());
            }
            finally
            {
                CloseOwnedPrefabStage();
                SafeDeleteAsset(prefabPath);
            }
        }

        [Test]
        public void StageComponentRemovalKeepsLiteralSlashNamesake()
        {
            var ordinary = new GameObject("MainSceneBody");
            ordinary.AddComponent<Rigidbody>();
            string path = CreateTestPrefab("StageSegments");
            var opened = ToJObject(ManagePrefabs.HandleCommand(new JObject { ["action"] = "open_prefab_stage", ["prefabPath"] = path }));
            Assert.IsTrue(opened.Value<bool>("success"), opened.ToString());
            var root = PrefabStageUtility.GetCurrentPrefabStage().prefabContentsRoot;
            try
            {
                foreach (bool explicitId in new[] { false, true })
                {
                    var request = new JObject { ["action"] = "get_rigidbody", ["target"] = ordinary.GetInstanceIDCompat() };
                    if (explicitId)
                        request["search_method"] = "by_id";
                    var read = ToJObject(MCPForUnity.Editor.Tools.Physics.ManagePhysics.HandleCommand(request));
                    Assert.IsFalse(read.Value<bool>("success"), read.ToString());
                }
            }
            finally
            {
                Object.DestroyImmediate(ordinary);
            }
            GameObject Child(GameObject parent, string name)
            {
                var child = new GameObject(name);
                StageUtility.PlaceGameObjectInCurrentStage(child);
                child.transform.SetParent(parent.transform);
                return child;
            }
            var decoy = Child(root, "Rig/Arm").AddComponent<BoxCollider>();
            var intended = Child(Child(root, "Rig"), "Arm").AddComponent<BoxCollider>();
            var removed = ToJObject(
                ManageComponents.HandleCommand(
                    new JObject
                    {
                        ["action"] = "remove",
                        ["componentType"] = "UnityEngine.BoxCollider",
                        ["target"] = new JObject { ["find"] = "Rig/Arm", ["method"] = "by_path" },
                    }
                )
            );
            Assert.IsTrue(removed.Value<bool>("success"), removed.ToString());
            Assert.IsTrue(intended == null && decoy != null);
        }

        [Test]
        public void OpenPrefabStage_AcceptsPathAlias()
        {
            string prefabPath = CreateTestPrefab("AliasRoot");

            try
            {
                var result = ToJObject(ManagePrefabs.HandleCommand(new JObject { ["action"] = "open_prefab_stage", ["path"] = prefabPath }));

                Assert.IsTrue(result.Value<bool>("success"));
                Assert.AreEqual(prefabPath, result["data"].Value<string>("openedPrefabPath"));
                Assert.IsNotNull(PrefabStageUtility.GetCurrentPrefabStage());
            }
            finally
            {
                CloseOwnedPrefabStage();
                SafeDeleteAsset(prefabPath);
            }
        }

        [Test]
        public void OpenPrefabStage_PrefabPathTakesPrecedenceOverPath()
        {
            string prefabPath = CreateTestPrefab("PrefabPathRoot");
            string aliasPath = CreateTestPrefab("AliasPathRoot");

            try
            {
                var result = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "open_prefab_stage",
                            ["prefabPath"] = prefabPath,
                            ["path"] = aliasPath,
                        }
                    )
                );

                Assert.IsTrue(result.Value<bool>("success"));

                var currentStage = PrefabStageUtility.GetCurrentPrefabStage();
                Assert.IsNotNull(currentStage, "Expected a prefab stage to be open.");
                Assert.AreEqual(prefabPath, currentStage.assetPath, "prefabPath should take precedence over path when both are provided.");
            }
            finally
            {
                CloseOwnedPrefabStage();
                SafeDeleteAsset(prefabPath);
                SafeDeleteAsset(aliasPath);
            }
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void StageSaveReportsMissingParticleMaterialsAfterReload(bool close, bool child)
        {
            string path = CreateTestPrefab("ParticleStageRoot");
            string materialPath = Path.ChangeExtension(path, ".mat");
            bool created = false;
            try
            {
                AssertOpenPrefabStage(path);
                var root = PrefabStageUtility.GetCurrentPrefabStage().prefabContentsRoot;
                var target = child ? new GameObject("ParticleChild") : root;
                if (child)
                    target.transform.SetParent(root.transform, false);
                target.AddComponent<ParticleSystem>();
                var renderer = target.GetComponent<ParticleSystemRenderer>();
                renderer.sharedMaterial = null;
                var request = new JObject { ["action"] = close ? "close_prefab_stage" : "save_prefab_stage", ["saveBeforeClose"] = true };
                var response = ToJObject(ManagePrefabs.HandleCommand(request));
                Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                var report = response["data"]["verification"];
                Assert.AreEqual("issues_found", (string)report["status"], report.ToString());
                StringAssert.Contains("missing_material", report.ToString());
                CloseOwnedPrefabStage();
                var imported = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                Assert.IsNull(imported.GetComponentInChildren<ParticleSystemRenderer>(true).sharedMaterial);
                Assert.IsFalse(File.Exists(materialPath));
                AssetDatabase.CreateAsset(new Material(Shader.Find("Sprites/Default")), materialPath);
                created = true;
                AssertOpenPrefabStage(path);
                root = PrefabStageUtility.GetCurrentPrefabStage().prefabContentsRoot;
                root.GetComponentInChildren<ParticleSystemRenderer>(true).sharedMaterial = AssetDatabase.LoadAssetAtPath<Material>(materialPath);
                response = ToJObject(ManagePrefabs.HandleCommand(request));
                Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                StringAssert.DoesNotContain("missing_material", response["data"]["verification"].ToString());
                CloseOwnedPrefabStage();
                imported = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                Assert.AreEqual(materialPath, AssetDatabase.GetAssetPath(imported.GetComponentInChildren<ParticleSystemRenderer>(true).sharedMaterial));
            }
            finally
            {
                CloseOwnedPrefabStage();
                SafeDeleteAsset(path);
                if (created)
                    SafeDeleteAsset(materialPath);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void StageRefusesReplacementAfterMaterialPreparation(bool close)
        {
            string path = CreateTestPrefab("StageMaterial");
            byte[] before = File.ReadAllBytes(path);
            AssertOpenPrefabStage(path);
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            var child = new GameObject("Runtime");
            child.transform.SetParent(stage.prefabContentsRoot.transform, false);
            var source = child.AddComponent<MeshRenderer>();
            var original = new Material(Shader.Find("Standard"));
            source.sharedMaterial = original;
            Material replacement = null;
            string materialPath = null;
            byte[] peerBytes = null;
            void Replace(string message, string stack, LogType type)
            {
                if (materialPath != null || !message.Contains("runtime material(s) before prefab save."))
                    return;
                materialPath = AssetDatabase.GetAssetPath(source.sharedMaterial);
                replacement = new Material(original.shader);
                AssetDatabase.DeleteAsset(materialPath);
                AssetDatabase.CreateAsset(replacement, materialPath);
                peerBytes = File.ReadAllBytes(materialPath);
                replacement.color = Color.yellow;
                EditorUtility.SetDirty(replacement);
            }
            Application.logMessageReceived += Replace;
            try
            {
                var request = new JObject { ["action"] = close ? "close_prefab_stage" : "save_prefab_stage" };
                if (close)
                    request["saveBeforeClose"] = true;
                var result = ToJObject(ManagePrefabs.HandleCommand(request));
                Assert.IsFalse(result.Value<bool>("success"), result.ToString());
                Assert.AreSame(stage, PrefabStageUtility.GetCurrentPrefabStage());
                Assert.IsNotNull(peerBytes);
                Assert.AreEqual(original, source.sharedMaterial);
                CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
                CollectionAssert.AreEqual(peerBytes, File.ReadAllBytes(materialPath));
                Assert.IsTrue(replacement != null && EditorUtility.IsDirty(replacement));
            }
            finally
            {
                Application.logMessageReceived -= Replace;
                if (child != null)
                    Object.DestroyImmediate(child);
                Object.DestroyImmediate(original);
            }
        }

        [Test]
        public void SavePrefabStage_PersistsPrefabContentChanges()
        {
            string prefabPath = CreateTestPrefab("SaveStageRoot");

            try
            {
                AssertOpenPrefabStage(prefabPath);

                var stage = PrefabStageUtility.GetCurrentPrefabStage();
                Assert.IsNotNull(stage, "Expected prefab stage to be open.");

                var child = new GameObject("SavedChild");
                child.transform.SetParent(stage.prefabContentsRoot.transform, false);

                var saveResult = ToJObject(ManagePrefabs.HandleCommand(new JObject { ["action"] = "save_prefab_stage" }));

                Assert.IsTrue(saveResult.Value<bool>("success"), $"Expected save to succeed but got: {saveResult}");
                Assert.AreEqual(prefabPath, saveResult["data"].Value<string>("prefabPath"));

                CloseOwnedPrefabStage();

                GameObject reloaded = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                Assert.IsNotNull(reloaded.transform.Find("SavedChild"), "Saved prefab should contain the new child after save_prefab_stage.");
            }
            finally
            {
                CloseOwnedPrefabStage();
                SafeDeleteAsset(prefabPath);
            }
        }

        [Test]
        public void ClosePrefabStage_SaveBeforeClose_PersistsChanges()
        {
            string prefabPath = CreateTestPrefab("CloseSaveRoot");

            try
            {
                AssertOpenPrefabStage(prefabPath);

                var stage = PrefabStageUtility.GetCurrentPrefabStage();
                Assert.IsNotNull(stage, "Expected prefab stage to be open.");

                var child = new GameObject("CloseSavedChild");
                child.transform.SetParent(stage.prefabContentsRoot.transform, false);

                var closeResult = ToJObject(ManagePrefabs.HandleCommand(new JObject { ["action"] = "close_prefab_stage", ["saveBeforeClose"] = true }));

                Assert.IsTrue(closeResult.Value<bool>("success"), $"Expected close with save to succeed but got: {closeResult}");
                Assert.IsNull(PrefabStageUtility.GetCurrentPrefabStage(), "Prefab stage should be closed after close_prefab_stage.");

                GameObject reloaded = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                Assert.IsNotNull(
                    reloaded.transform.Find("CloseSavedChild"),
                    "Saved prefab should contain the new child after close_prefab_stage(saveBeforeClose: true)."
                );
            }
            finally
            {
                CloseOwnedPrefabStage();
                SafeDeleteAsset(prefabPath);
            }
        }

        [Test]
        public void FixtureCleanup_PreservesForeignFolderSceneAndSelection()
        {
            string sentinelPath = CreateTestPrefab("ForeignSentinel");
            string sentinelGuid = AssetDatabase.AssetPathToGUID(sentinelPath);
            byte[] sentinelBytes = File.ReadAllBytes(sentinelPath);
            var sentinel = AssetDatabase.LoadAssetAtPath<GameObject>(sentinelPath);
            Selection.activeObject = sentinel;
            Object[] selected = Selection.objects;
            Scene active = SceneManager.GetActiveScene();
            Scene[] scenes = Enumerable.Range(0, SceneManager.sceneCount).Select(SceneManager.GetSceneAt).ToArray();
            var nested = new ManagePrefabsStageTests();
            try
            {
                nested.SetUp();
                Assert.AreNotEqual(tempDirectory, nested.tempDirectory);
                Assert.IsTrue(AssetDatabase.IsValidFolder(nested.tempDirectory));
            }
            finally
            {
                nested.TearDown();
            }
            Assert.IsFalse(AssetDatabase.IsValidFolder(nested.tempDirectory));
            Assert.AreEqual(sentinelGuid, AssetDatabase.AssetPathToGUID(sentinelPath));
            CollectionAssert.AreEqual(sentinelBytes, File.ReadAllBytes(sentinelPath));
            Assert.AreEqual("ForeignSentinel", AssetDatabase.LoadAssetAtPath<GameObject>(sentinelPath).name);
            CollectionAssert.AreEqual(scenes, Enumerable.Range(0, SceneManager.sceneCount).Select(SceneManager.GetSceneAt).ToArray());
            Assert.AreEqual(active, SceneManager.GetActiveScene());
            CollectionAssert.AreEqual(selected, Selection.objects);
            Assert.AreEqual(sentinel, Selection.activeObject);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void FixtureGuard_PreservesExistingPrefabStageAndUnsavedChanges(bool dirty)
        {
            string prefabPath = CreateTestPrefab("ForeignStage");
            byte[] sourceBytes = File.ReadAllBytes(prefabPath);
            AssertOpenPrefabStage(prefabPath);
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            Assert.IsNotNull(stage);
            if (dirty)
            {
                var child = new GameObject("UnsavedForeignChild");
                child.transform.SetParent(stage.prefabContentsRoot.transform, false);
                child.transform.localPosition = new Vector3(2, 3, 4);
                EditorSceneManager.MarkSceneDirty(stage.scene);
            }
            bool wasDirty = stage.scene.isDirty;
            Assert.AreEqual(dirty, wasDirty);
            string rootName = stage.prefabContentsRoot.name;
            Selection.activeObject = stage.prefabContentsRoot;
            Object[] selected = Selection.objects;
            Object activeObject = Selection.activeObject;
            Scene activeScene = SceneManager.GetActiveScene();
            Scene[] scenes = Enumerable.Range(0, SceneManager.sceneCount).Select(SceneManager.GetSceneAt).ToArray();
            var nested = new ManagePrefabsStageTests();
            try
            {
                Assert.Throws<IgnoreException>(() => nested.SetUp(), "An existing foreign stage must be guarded before any fixture mutation.");
            }
            finally
            {
                nested.TearDown();
            }
            Assert.IsNull(nested.tempDirectory);
            Assert.AreSame(stage, PrefabStageUtility.GetCurrentPrefabStage());
            Assert.AreEqual(wasDirty, stage.scene.isDirty);
            Assert.AreEqual(rootName, stage.prefabContentsRoot.name);
            Transform unsavedChild = stage.prefabContentsRoot.transform.Find("UnsavedForeignChild");
            Assert.AreEqual(dirty, unsavedChild != null);
            if (dirty)
                Assert.AreEqual(new Vector3(2, 3, 4), unsavedChild.localPosition);
            CollectionAssert.AreEqual(sourceBytes, File.ReadAllBytes(prefabPath));
            CollectionAssert.AreEqual(selected, Selection.objects);
            Assert.AreEqual(activeObject, Selection.activeObject);
            Assert.AreEqual(activeScene, SceneManager.GetActiveScene());
            CollectionAssert.AreEqual(scenes, Enumerable.Range(0, SceneManager.sceneCount).Select(SceneManager.GetSceneAt).ToArray());
        }

        private static void AssertOpenPrefabStage(string prefabPath)
        {
            var openResult = ToJObject(ManagePrefabs.HandleCommand(new JObject { ["action"] = "open_prefab_stage", ["prefabPath"] = prefabPath }));

            Assert.IsTrue(openResult.Value<bool>("success"), $"Expected open to succeed but got: {openResult}");
        }

        [Test]
        public void ModifyInactiveExactId_UsesPrefabStageAndRejectsSceneObject()
        {
            var outside = new GameObject("OutsidePrefabStage");
            outside.SetActive(false);
            int outsideId = outside.GetInstanceIDCompat();
            string prefabPath = CreateTestPrefab("InactiveStageRoot");
            AssertOpenPrefabStage(prefabPath);
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            var child = new GameObject("InactiveChild");
            child.transform.SetParent(stage.prefabContentsRoot.transform, false);
            child.SetActive(false);
            var insideResponse = JObject.FromObject(
                ManageGameObject.HandleCommand(
                    new JObject
                    {
                        ["action"] = "modify",
                        ["target"] = child.GetInstanceIDCompat(),
                        ["newName"] = "RenamedChild",
                    }
                )
            );
            Assert.IsTrue(insideResponse.Value<bool>("success"), insideResponse.ToString());
            Assert.AreEqual("RenamedChild", child.name);
            Assert.IsFalse(child.activeSelf);
            var outsideResponse = JObject.FromObject(
                ManageGameObject.HandleCommand(
                    new JObject
                    {
                        ["action"] = "modify",
                        ["target"] = outsideId,
                        ["newName"] = "Forbidden",
                    }
                )
            );
            Assert.IsFalse(outsideResponse.Value<bool>("success"), outsideResponse.ToString());
            Assert.AreEqual("OutsidePrefabStage", outside.name);
        }

        [Test]
        public void ModifyPrefabRoot_RejectsRenameAndPreservesUndoRedoAndDirtyContent()
        {
            string path = CreateTestPrefab("RenameStageRoot");
            string guid = AssetDatabase.AssetPathToGUID(path);
            AssertOpenPrefabStage(path);
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            var autoSave = typeof(PrefabStage).GetProperty(
                "autoSave",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
            );
            Assert.IsNotNull(autoSave);
            bool previousAutoSave = (bool)autoSave.GetValue(stage);
            try
            {
                autoSave.SetValue(stage, false);
                var unsaved = new GameObject("UnsavedBeforeRename");
                unsaved.transform.SetParent(stage.prefabContentsRoot.transform, false);
                EditorSceneManager.MarkSceneDirty(stage.scene);
                var response = JObject.FromObject(
                    ManageGameObject.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify",
                            ["target"] = stage.prefabContentsRoot.GetInstanceIDCompat(),
                            ["newName"] = "RenamedStageRoot",
                        }
                    )
                );
                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                StringAssert.Contains("unsupported", response.Value<string>("error"));
                Assert.AreEqual(path, AssetDatabase.GUIDToAssetPath(guid));
                Assert.AreEqual(Vector3.zero, stage.prefabContentsRoot.transform.localPosition);
                AssertRootMatchesAsset(stage, guid, "after rejected rename");

                var modification = JObject.FromObject(
                    ManageGameObject.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify",
                            ["target"] = stage.prefabContentsRoot.GetInstanceIDCompat(),
                            ["position"] = new JArray(2, 3, 4),
                        }
                    )
                );
                Assert.IsTrue(modification.Value<bool>("success"), modification.ToString());
                Assert.AreEqual(new Vector3(2, 3, 4), stage.prefabContentsRoot.transform.localPosition);
                Undo.PerformUndo();
                Assert.AreEqual(Vector3.zero, stage.prefabContentsRoot.transform.localPosition);
                AssertRootMatchesAsset(stage, guid, "after Undo");
                Undo.PerformRedo();
                Assert.AreEqual(new Vector3(2, 3, 4), stage.prefabContentsRoot.transform.localPosition);
                AssertRootMatchesAsset(stage, guid, "after Redo");
            }
            finally
            {
                autoSave.SetValue(stage, previousAutoSave);
            }
        }

        private static void AssertRootMatchesAsset(PrefabStage stage, string guid, string phase)
        {
            string assetPath = AssetDatabase.GUIDToAssetPath(guid);
            TestContext.WriteLine($"{phase}: root={stage.prefabContentsRoot.name}, path={assetPath}, dirty={stage.scene.isDirty}");
            Assert.IsNotEmpty(assetPath, phase);
            Assert.AreEqual(Path.GetFileNameWithoutExtension(assetPath), stage.prefabContentsRoot.name, phase);
            Assert.IsTrue(stage.scene.isDirty, phase);
            Assert.IsNotNull(stage.prefabContentsRoot.transform.Find("UnsavedBeforeRename"), phase);
        }

        private string CreateTestPrefab(string rootName)
        {
            string prefabPath = Path.Combine(tempDirectory, $"{rootName}.prefab").Replace('\\', '/');
            var root = new GameObject(rootName);

            try
            {
                PrefabUtility.SaveAsPrefabAsset(root, prefabPath);
            }
            finally
            {
                Object.DestroyImmediate(root, true);
            }

            return prefabPath;
        }

        [Test]
        public void TraceProperty_PreservesVariantOriginsAfterSceneReopen()
        {
            var owned = SceneManager.GetActiveScene();
            string basePath = tempDirectory + "/Base.prefab";
            string aPath = tempDirectory + "/VariantA.prefab";
            string bPath = tempDirectory + "/VariantB.prefab";
            var prototype = new GameObject("Base", typeof(Light));
            prototype.GetComponent<Light>().intensity = 1;
            var source = PrefabUtility.SaveAsPrefabAsset(prototype, basePath);
            Object.DestroyImmediate(prototype);

            GameObject Variant(GameObject parent, string path, Action<Light> edit)
            {
                var clone = (GameObject)PrefabUtility.InstantiatePrefab(parent, owned);
                try
                {
                    edit(clone.GetComponent<Light>());
                    PrefabUtility.RecordPrefabInstancePropertyModifications(clone.GetComponent<Light>());
                    var variant = PrefabUtility.SaveAsPrefabAsset(clone, path);
                    Assert.AreEqual(PrefabAssetType.Variant, PrefabUtility.GetPrefabAssetType(variant));
                    return variant;
                }
                finally
                {
                    Object.DestroyImmediate(clone);
                }
            }

            var a = Variant(source, aPath, light =>
            {
                light.intensity = 2;
                light.range = 21;
            });
            var b = Variant(a, bPath, light =>
            {
                light.intensity = 3;
                light.spotAngle = 47;
            });
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(b, owned);
            instance.GetComponent<Light>().intensity = 4;
            PrefabUtility.RecordPrefabInstancePropertyModifications(instance.GetComponent<Light>());
            EditorSceneManager.MarkSceneDirty(owned);
            var other = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            try
            {
                SceneManager.SetActiveScene(other);
                var unsaved = new GameObject("Unrelated changes");
                string otherPath = tempDirectory + "/Other.unity";
                Assert.IsTrue(EditorSceneManager.SaveScene(other, otherPath));
                byte[] otherBytes = File.ReadAllBytes(otherPath);
                unsaved.name = "Keep this edit";
                EditorSceneManager.MarkSceneDirty(other);
                Selection.activeObject = unsaved;
                SceneManager.SetActiveScene(owned);

                void Check(GameObject target, bool dirty)
                {
                    var light = target.GetComponent<Light>();
                    JArray Trace(string property, int origin)
                    {
                        var response = ToJObject(
                            ManagePrefabs.HandleCommand(
                                new JObject
                                {
                                    ["action"] = "trace_property",
                                    ["target"] = target.GetInstanceIDCompat(),
                                    ["objectId"] = light.GetInstanceIDCompat(),
                                    ["propertyPath"] = property,
                                }
                            )
                        );
                        Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                        var data = response["data"];
                        Assert.AreEqual(origin, (int)data["originIndex"], response.ToString());
                        Assert.AreEqual(dirty, (bool)data["sceneDirty"]);
                        var layers = (JArray)data["layers"];
                        CollectionAssert.AreEqual(new[] { "", bPath, aPath, basePath }, layers.Select(layer => (string)layer["assetPath"]));
                        return layers;
                    }
                    var intensities = Trace("m_Intensity", 0);
                    CollectionAssert.AreEqual(new[] { 4f, 3f, 2f, 1f }, intensities.Select(layer => (float)layer["value"]));
                    CollectionAssert.AreEqual(new[] { "override", "override", "override", "defined" }, intensities.Select(layer => (string)layer["status"]));
                    Assert.AreEqual(light.spotAngle, (float)Trace("m_SpotAngle", 1)[0]["value"]);
                    Assert.AreEqual(light.range, (float)Trace("m_Range", 2)[0]["value"]);
                    Assert.AreEqual(light.bounceIntensity, (float)Trace("m_BounceIntensity", 3)[0]["value"]);
                    Assert.AreSame(unsaved, Selection.activeObject);
                    Assert.AreEqual("Keep this edit", unsaved.name);
                    Assert.IsTrue(other.isDirty);
                    CollectionAssert.AreEqual(otherBytes, File.ReadAllBytes(otherPath));
                }
                Check(instance, true);
                Assert.IsTrue(EditorSceneManager.SaveScene(owned));
                var reopened = sceneFixture.ReopenSavedScene();
                Check(reopened.GetRootGameObjects().Single(), false);
            }
            finally
            {
                if (other.IsValid() && other.isLoaded)
                    EditorSceneManager.CloseScene(other, true);
            }
        }

        [TestCase("save_prefab_stage", "prefabPath")]
        [TestCase("close_prefab_stage", "path")]
        public void StageOperations_RespectExpectedPrefabPath(string action, string key)
        {
            string stagePath = CreateTestPrefab("ExpectedStage");
            string otherPath = CreateTestPrefab("OtherStage");
            AssertOpenPrefabStage(stagePath);
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            var autoSave = typeof(PrefabStage).GetProperty(
                "autoSave",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
            );
            Assert.IsNotNull(autoSave);
            bool wasAutoSave = (bool)autoSave.GetValue(stage);
            try
            {
                autoSave.SetValue(stage, false);
                var child = new GameObject("UnsavedChild");
                child.transform.SetParent(stage.prefabContentsRoot.transform, false);
                EditorSceneManager.MarkSceneDirty(stage.scene);
                byte[] original = File.ReadAllBytes(stagePath);
                foreach (string expected in new[] { otherPath, "../outside.prefab", "", "Assets/not-prefab.txt" })
                {
                    var response = ToJObject(
                        ManagePrefabs.HandleCommand(
                            new JObject
                            {
                                ["action"] = action,
                                [key] = expected,
                                ["saveBeforeClose"] = true,
                            }
                        )
                    );
                    Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                    Assert.AreSame(stage, PrefabStageUtility.GetCurrentPrefabStage());
                    Assert.IsTrue(stage.scene.isDirty);
                    Assert.IsNotNull(stage.prefabContentsRoot.transform.Find("UnsavedChild"));
                    CollectionAssert.AreEqual(original, File.ReadAllBytes(stagePath));
                }
                var renderer = child.AddComponent<MeshRenderer>();
                var transient = new Material(Shader.Find("Sprites/Default"));
                renderer.sharedMaterial = transient;
                var matched = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = action,
                            [key] = stagePath,
                            ["saveBeforeClose"] = true,
                        }
                    )
                );
                Assert.IsTrue(matched.Value<bool>("success"), matched.ToString());
                Assert.AreEqual(1, (int)matched["data"]["materialsPersisted"]);
                var savedRenderer = AssetDatabase.LoadAssetAtPath<GameObject>(stagePath).transform.Find("UnsavedChild").GetComponent<MeshRenderer>();
                Assert.IsTrue(EditorUtility.IsPersistent(savedRenderer.sharedMaterial));
                Assert.AreEqual((string)matched["data"]["materialPaths"][0], AssetDatabase.GetAssetPath(savedRenderer.sharedMaterial));
                if (transient != null)
                    Object.DestroyImmediate(transient);
                Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<GameObject>(stagePath).transform.Find("UnsavedChild"));
            }
            finally
            {
                if (PrefabStageUtility.GetCurrentPrefabStage() == stage)
                    autoSave.SetValue(stage, wasAutoSave);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CreateFromGameObject_ChecksFinalDestinationBeforeUnpacking(bool sameDestination)
        {
            string stagePath = CreateTestPrefab("DestinationStage");
            string sourcePath = CreateTestPrefab("SourceInstance");
            string destination = sameDestination ? stagePath : CreateTestPrefab("OtherDestination");
            var source = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(sourcePath));
            AssertOpenPrefabStage(stagePath);
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            var autoSave = typeof(PrefabStage).GetProperty(
                "autoSave",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
            );
            Assert.IsNotNull(autoSave);
            bool wasAutoSave = (bool)autoSave.GetValue(stage);
            try
            {
                autoSave.SetValue(stage, false);
                var child = new GameObject("UnsavedChild");
                child.transform.SetParent(stage.prefabContentsRoot.transform, false);
                EditorSceneManager.MarkSceneDirty(stage.scene);
                byte[] original = File.ReadAllBytes(stagePath);
                var response = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "create_from_gameobject",
                            ["target"] = source.GetInstanceIDCompat(),
                            ["searchInactive"] = true,
                            ["prefabPath"] = destination,
                            ["allowOverwrite"] = true,
                            ["unlinkIfInstance"] = true,
                        }
                    )
                );
                Assert.AreEqual(!sameDestination, response.Value<bool>("success"), response.ToString());
                if (sameDestination)
                    StringAssert.Contains("dirty Prefab Stage", response.Value<string>("error"));
                Assert.AreEqual(sameDestination ? sourcePath : destination, PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(source));
                CollectionAssert.AreEqual(original, File.ReadAllBytes(stagePath));
                Assert.AreSame(stage, PrefabStageUtility.GetCurrentPrefabStage());
                Assert.IsTrue(stage.scene.isDirty);
                Assert.AreSame(child.transform, stage.prefabContentsRoot.transform.Find("UnsavedChild"));
            }
            finally
            {
                autoSave.SetValue(stage, wasAutoSave);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ModifyAsset_PreservesDirtyStageAndOnlyRejectsSameAsset(bool sameAsset)
        {
            string stagePath = CreateTestPrefab("DirtyAssetStage");
            string targetPath = sameAsset ? stagePath : CreateTestPrefab("OtherAssetTarget");
            AssertOpenPrefabStage(stagePath);
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            var autoSave = typeof(PrefabStage).GetProperty(
                "autoSave",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
            );
            Assert.IsNotNull(autoSave);
            bool wasAutoSave = (bool)autoSave.GetValue(stage);
            try
            {
                autoSave.SetValue(stage, false);
                var child = new GameObject("UnsavedChild");
                child.transform.SetParent(stage.prefabContentsRoot.transform, false);
                EditorSceneManager.MarkSceneDirty(stage.scene);
                byte[] original = File.ReadAllBytes(stagePath);
                var response = ToJObject(
                    ManageAsset.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify",
                            ["path"] = targetPath,
                            ["properties"] = new JObject { ["Transform"] = new JObject { ["localPosition"] = new JArray(2, 3, 4) } },
                        }
                    )
                );
                Assert.AreEqual(!sameAsset, response.Value<bool>("success"), response.ToString());
                Assert.AreSame(stage, PrefabStageUtility.GetCurrentPrefabStage());
                Assert.IsTrue(stage.scene.isDirty);
                Assert.IsNotNull(stage.prefabContentsRoot.transform.Find("UnsavedChild"));
                CollectionAssert.AreEqual(original, File.ReadAllBytes(stagePath));
                if (!sameAsset)
                    Assert.AreEqual(new Vector3(2, 3, 4), AssetDatabase.LoadAssetAtPath<GameObject>(targetPath).transform.localPosition);
                var saved = ToJObject(ManagePrefabs.HandleCommand(new JObject { ["action"] = "save_prefab_stage" }));
                Assert.IsTrue(saved.Value<bool>("success"), saved.ToString());
                Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<GameObject>(stagePath).transform.Find("UnsavedChild"));
            }
            finally
            {
                autoSave.SetValue(stage, wasAutoSave);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ModifyContents_PreservesDirtyStageAndOnlyRejectsSameAsset(bool sameAsset)
        {
            string stagePath = CreateTestPrefab("DirtyStage");
            string targetPath = sameAsset ? stagePath : CreateTestPrefab("OtherAsset");
            AssertOpenPrefabStage(stagePath);
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            var autoSave = typeof(PrefabStage).GetProperty(
                "autoSave",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
            );
            Assert.IsNotNull(autoSave, "The native regression requires a controllable Auto Save setting.");
            bool wasAutoSave = (bool)autoSave.GetValue(stage);
            try
            {
                autoSave.SetValue(stage, false);
                var unsaved = new GameObject("UnsavedChild");
                unsaved.transform.SetParent(stage.prefabContentsRoot.transform, false);
                EditorSceneManager.MarkSceneDirty(stage.scene);
                Selection.activeGameObject = unsaved;
                byte[] stageBytes = File.ReadAllBytes(stagePath);
                byte[] targetBytes = File.ReadAllBytes(targetPath);
                string stageGuid = AssetDatabase.AssetPathToGUID(stagePath);
                string targetGuid = AssetDatabase.AssetPathToGUID(targetPath);
                var selected = Selection.objects;
                var response = JObject.FromObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = targetPath,
                            ["position"] = new JArray(2, 3, 4),
                        }
                    )
                );
                Assert.AreEqual(!sameAsset, response.Value<bool>("success"), response.ToString());
                Assert.AreSame(stage, PrefabStageUtility.GetCurrentPrefabStage());
                Assert.IsTrue(stage.scene.isDirty);
                Assert.IsFalse((bool)autoSave.GetValue(stage));
                Assert.IsNotNull(stage.prefabContentsRoot.transform.Find("UnsavedChild"));
                CollectionAssert.AreEqual(selected, Selection.objects);
                CollectionAssert.AreEqual(stageBytes, File.ReadAllBytes(stagePath));
                if (sameAsset)
                    CollectionAssert.AreEqual(targetBytes, File.ReadAllBytes(targetPath));
                Assert.AreEqual(stageGuid, AssetDatabase.AssetPathToGUID(stagePath));
                Assert.AreEqual(targetGuid, AssetDatabase.AssetPathToGUID(targetPath));
                var saved = JObject.FromObject(ManagePrefabs.HandleCommand(new JObject { ["action"] = "save_prefab_stage" }));
                Assert.IsTrue(saved.Value<bool>("success"), saved.ToString());
                Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<GameObject>(stagePath).transform.Find("UnsavedChild"));
                Assert.AreEqual(Vector3.zero, AssetDatabase.LoadAssetAtPath<GameObject>(stagePath).transform.localPosition);
                if (!sameAsset)
                    Assert.AreEqual(new Vector3(2, 3, 4), AssetDatabase.LoadAssetAtPath<GameObject>(targetPath).transform.localPosition);
            }
            finally
            {
                autoSave.SetValue(stage, wasAutoSave);
            }
        }
    }
}

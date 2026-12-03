using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MCPForUnity.Editor.Tools.Prefabs;
using MCPForUnity.Runtime.Helpers;
using MCPForUnityTests.Editor.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace MCPForUnity.Tests.EditMode.Tools
{
    public class ManagePrefabOverridesTests
    {
        private string Folder;
        private string PrefabPath => Folder + "/Source.prefab";
        private Scene previousScene;
        private Scene scene;
        private GameObject instance;
        private bool restoreEmptyScene;
        private readonly PrefabTestSceneFixture bootstrapFixture = new PrefabTestSceneFixture();

        [OneTimeSetUp]
        public void PrepareRunnerBootstrap()
        {
            bootstrapFixture.PrepareRunnerBootstrap();
        }

        [OneTimeTearDown]
        public void RestoreRunnerBootstrap()
        {
            bootstrapFixture.RestoreRunnerBootstrap();
        }

        [SetUp]
        public void SetUp()
        {
            scene = default;
            previousScene = default;
            Folder = null;
            restoreEmptyScene = false;
            if (PrefabStageUtility.GetCurrentPrefabStage() != null)
                Assert.Ignore("Run prefab override fixtures in the main stage; the current prefab stage is preserved.");
            previousScene = SceneManager.GetActiveScene();
            bool emptyPath = string.IsNullOrEmpty(previousScene.path);
            restoreEmptyScene = SceneManager.sceneCount == 1 && previousScene.IsValid() && emptyPath && !previousScene.isDirty && previousScene.rootCount == 0;
            if (!restoreEmptyScene)
            {
                for (int i = 0; i < SceneManager.sceneCount; i++)
                    if (string.IsNullOrEmpty(SceneManager.GetSceneAt(i).path))
                        Assert.Ignore(
                            $"Preserving existing scenes: sceneCount={SceneManager.sceneCount}, pathEmpty={(emptyPath ? 1 : 0)}, dirty={(previousScene.isDirty ? 1 : 0)}, rootCount={previousScene.rootCount}."
                        );
            }
            // Single replacement is restricted to the clean, empty initial scene. All
            // populated/saved scenes remain loaded; an unsaved populated scene is preserved.
            scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, restoreEmptyScene ? NewSceneMode.Single : NewSceneMode.Additive);
            string suffix = System.Guid.NewGuid().ToString("N");
            scene.name = "McpPrefabOverrides_" + suffix;
            Assert.IsTrue(scene.IsValid() && scene.isLoaded, "The owned editor fixture scene must be loaded.");
            // NewScene(Single) already selects its scene. SetActiveScene can return false
            // for that redundant request in Edit Mode; assert the actual active-scene state.
            if (SceneManager.GetActiveScene() != scene)
                Assert.IsTrue(SceneManager.SetActiveScene(scene), "The owned additive fixture scene must become active.");
            Assert.AreEqual(scene, SceneManager.GetActiveScene(), "Prefab commands must resolve against the owned fixture scene.");
            Folder = "Assets/__McpPrefabOverrides_" + suffix;
            Assert.IsFalse(AssetDatabase.IsValidFolder(Folder));
            AssetDatabase.CreateFolder("Assets", "__McpPrefabOverrides_" + suffix);
            var source = new GameObject("Source");
            var child = new GameObject("Child");
            child.transform.SetParent(source.transform);
            child.AddComponent<BoxCollider>();
            PrefabUtility.SaveAsPrefabAsset(source, PrefabPath);
            Object.DestroyImmediate(source);
            instance = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath), scene);
            Undo.ClearAll();
        }

        [TearDown]
        public void TearDown()
        {
            if (scene.IsValid())
                Undo.ClearAll();
            if (previousScene.IsValid() && previousScene.isLoaded)
                SceneManager.SetActiveScene(previousScene);
            if (scene.IsValid() && scene.isLoaded)
            {
                StringAssert.StartsWith("McpPrefabOverrides_", scene.name);
                if (restoreEmptyScene)
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                else
                    EditorSceneManager.CloseScene(scene, true);
            }
            if (!string.IsNullOrEmpty(Folder))
            {
                StringAssert.StartsWith("Assets/__McpPrefabOverrides_", Folder);
                AssetDatabase.DeleteAsset(Folder);
            }
        }

        private JObject Command(string action, JArray ids = null, string path = null, JObject expected = null)
        {
            var args = new JObject { ["action"] = action, ["target"] = instance.GetInstanceIDCompat() };
            if (ids != null)
                args["overrideIds"] = ids;
            if (path != null)
                args["prefabPath"] = path;
            if (expected != null)
                args["expectedFingerprints"] = expected;
            return JObject.FromObject(ManagePrefabs.HandleCommand(args));
        }

        private BoxCollider OverrideCollider()
        {
            var collider = instance.GetComponentInChildren<BoxCollider>();
            collider.isTrigger = true;
            collider.size = new Vector3(2, 3, 4);
            PrefabUtility.RecordPrefabInstancePropertyModifications(collider);
            return collider;
        }

        private string PropertyId(string path)
        {
            JObject result = Command("list_overrides");
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            return result["data"]["entries"].Single(e => e.Value<string>("propertyPath") == path).Value<string>("overrideId");
        }

        private JObject WithDetailedRowCount(int expectedCount, Func<JObject> command)
        {
            Type implementation = typeof(ManagePrefabs).Assembly.GetType("MCPForUnity.Editor.Tools.Prefabs.PrefabInstanceOverrides", true);
            FieldInfo observer = implementation.GetField("DetailMaterializedForTests", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(observer);
            object previous = observer.GetValue(null);
            int count = 0;
            observer.SetValue(null, (Action)(() => count++));
            JObject result;
            try
            {
                result = command();
            }
            finally
            {
                observer.SetValue(null, previous);
            }
            Assert.AreEqual(expectedCount, count, "Only returned listing rows should materialize descriptions and property values.");
            return result;
        }

        private JObject ListPage(int offset = 0, int pageSize = 100, int? objectId = null, string propertyFilter = null)
        {
            var args = new JObject
            {
                ["action"] = "list_overrides",
                ["target"] = instance.GetInstanceIDCompat(),
                ["offset"] = offset,
                ["pageSize"] = pageSize,
            };
            if (objectId.HasValue)
                args["objectId"] = objectId.Value;
            if (propertyFilter != null)
                args["propertyFilter"] = propertyFilter;
            return JObject.FromObject(ManagePrefabs.HandleCommand(args));
        }

        [TestCase("apply_overrides", false)]
        [TestCase("apply_overrides", true)]
        [TestCase("revert_overrides", false)]
        [TestCase("revert_overrides", true)]
        public void ReviewedSelectionRejectsInstanceOrSourceDriftBeforeAnyWrite(string action, bool sourceDrift)
        {
            var collider = OverrideCollider();
            var entries = (JArray)Command("list_overrides")["data"]["entries"];
            var trigger = entries.Single(e => (string)e["propertyPath"] == "m_IsTrigger");
            var size = entries.Single(e => (string)e["propertyPath"] == "m_Size");
            var ids = new JArray(trigger["overrideId"], size["overrideId"]);
            var expected = new JObject
            {
                [(string)trigger["overrideId"]] = trigger["reviewFingerprint"],
                [(string)size["overrideId"]] = size["reviewFingerprint"],
            };
            string path = action == "apply_overrides" ? PrefabPath : null;
            if (sourceDrift)
            {
                var contents = PrefabUtility.LoadPrefabContents(PrefabPath);
                try
                {
                    contents.GetComponentInChildren<BoxCollider>().size = Vector3.one * 7;
                    Assert.IsNotNull(PrefabUtility.SaveAsPrefabAsset(contents, PrefabPath));
                }
                finally
                {
                    PrefabUtility.UnloadPrefabContents(contents);
                }
            }
            else
            {
                collider.size = Vector3.one * 8;
                PrefabUtility.RecordPrefabInstancePropertyModifications(collider);
            }
            var rejected = Command(action, ids, path, expected);
            Assert.IsFalse(rejected.Value<bool>("success"), rejected.ToString());
            StringAssert.Contains("fingerprint mismatch", rejected.Value<string>("error"));
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath).GetComponentInChildren<BoxCollider>();
            Assert.IsTrue(collider.isTrigger);
            Assert.IsFalse(asset.isTrigger);
            Assert.AreEqual(sourceDrift ? new Vector3(2, 3, 4) : Vector3.one * 8, collider.size);
            Assert.AreEqual(sourceDrift ? Vector3.one * 7 : Vector3.one, asset.size);
        }

        [TestCase("apply_overrides")]
        [TestCase("revert_overrides")]
        public void ReviewedSelectionAllowsUnrelatedFieldChange(string action)
        {
            var collider = OverrideCollider();
            var entry = Command("list_overrides")["data"]["entries"].Single(e => (string)e["propertyPath"] == "m_IsTrigger");
            string id = (string)entry["overrideId"];
            string fingerprint = (string)entry["reviewFingerprint"];
            Assert.IsNotEmpty(fingerprint);
            collider.size = Vector3.one * 8;
            PrefabUtility.RecordPrefabInstancePropertyModifications(collider);
            string path = action == "apply_overrides" ? PrefabPath : null;
            var result = Command(action, new JArray(id), path, new JObject { [id] = fingerprint });
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(action == "apply_overrides", collider.isTrigger);
            Assert.AreEqual(Vector3.one * 8, collider.size);
        }

        [TestCase("list_overrides")]
        [TestCase("LIST_OVERRIDES")]
        [TestCase("List_Overrides")]
        public void List_ReportsValuesAndGroupsWithoutChangingOverrides(string action)
        {
            BoxCollider collider = OverrideCollider();
            var result = Command(action);
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var entry = result["data"]["entries"].Single(e => e.Value<string>("propertyPath") == "m_IsTrigger");
            Assert.AreEqual(true, entry.Value<bool>("currentValue"));
            Assert.AreEqual(false, entry.Value<bool>("prefabValue"));
            Assert.AreEqual(collider.GetInstanceIDCompat(), entry["target"].Value<int>("instanceId"));
            Assert.IsNotEmpty((JArray)result["data"]["groups"]);
            Assert.IsTrue(collider.isTrigger);
        }

        [Test]
        public void ReopenedVariantInstanceInheritsBaseChangeAndKeepsExplicitOverrides()
        {
            Assert.IsTrue(EditorSceneManager.SaveScene(scene, Folder + "/" + scene.name + ".unity"));
            instance.name = "Unsaved unrelated edit";
            EditorSceneManager.MarkSceneDirty(scene);
            Scene owned = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            try
            {
                string variantPath = Folder + "/ShopVariant.prefab";
                string instancePath = Folder + "/ShopScene.unity";
                var source = AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath);
                var variantRoot = (GameObject)PrefabUtility.InstantiatePrefab(source, owned);
                var variantCollider = variantRoot.GetComponentInChildren<BoxCollider>();
                variantCollider.isTrigger = true;
                PrefabUtility.RecordPrefabInstancePropertyModifications(variantCollider);
                var variant = PrefabUtility.SaveAsPrefabAsset(variantRoot, variantPath);
                Assert.AreEqual(PrefabAssetType.Variant, PrefabUtility.GetPrefabAssetType(variant));
                Object.DestroyImmediate(variantRoot);
                var placed = (GameObject)PrefabUtility.InstantiatePrefab(variant, owned);
                var placedCollider = placed.GetComponentInChildren<BoxCollider>();
                placedCollider.center = Vector3.up;
                PrefabUtility.RecordPrefabInstancePropertyModifications(placedCollider);
                Assert.IsTrue(EditorSceneManager.SaveScene(owned, instancePath));
                Assert.IsTrue(EditorSceneManager.CloseScene(owned, true));

                var contents = PrefabUtility.LoadPrefabContents(PrefabPath);
                try
                {
                    contents.GetComponentInChildren<BoxCollider>().size = new Vector3(2, 3, 4);
                    Assert.IsNotNull(PrefabUtility.SaveAsPrefabAsset(contents, PrefabPath));
                }
                finally
                {
                    PrefabUtility.UnloadPrefabContents(contents);
                }
                owned = EditorSceneManager.OpenScene(instancePath, OpenSceneMode.Additive);
                var reopened = owned.GetRootGameObjects().Single();
                var collider = reopened.GetComponentInChildren<BoxCollider>();
                Assert.AreEqual(variantPath, PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(reopened));
                Assert.AreEqual(new Vector3(2, 3, 4), collider.size);
                Assert.IsTrue(collider.isTrigger);
                Assert.AreEqual(Vector3.up, collider.center);
                // The public command resolves scene targets in the active scene.
                if (SceneManager.GetActiveScene() != owned)
                    Assert.IsTrue(SceneManager.SetActiveScene(owned));
                var report = JObject.FromObject(
                    ManagePrefabs.HandleCommand(new JObject { ["action"] = "list_overrides", ["target"] = reopened.GetInstanceIDCompat() })
                );
                Assert.IsTrue(report.Value<bool>("success"), report.ToString());
                var paths = report["data"]["entries"].Select(entry => entry.Value<string>("propertyPath")).Where(path => path != null).ToArray();
                Assert.IsTrue(paths.Any(path => path.StartsWith("m_Center", StringComparison.Ordinal)), report.ToString());
                Assert.IsFalse(paths.Any(path => path.StartsWith("m_Size", StringComparison.Ordinal) || path == "m_IsTrigger"), report.ToString());
                Assert.IsFalse(owned.isDirty);
                Assert.IsTrue(scene.isLoaded && scene.isDirty);
                Assert.AreEqual("Unsaved unrelated edit", instance.name);
            }
            finally
            {
                if (scene.IsValid() && scene.isLoaded && SceneManager.GetActiveScene() != scene)
                    SceneManager.SetActiveScene(scene);
                if (owned.IsValid() && owned.isLoaded)
                    EditorSceneManager.CloseScene(owned, true);
            }
        }

        [TestCase("revert_overrides")]
        [TestCase("REVERT_OVERRIDES")]
        [TestCase("Revert_Overrides")]
        public void Revert_OnlySelectedPropertyAndSupportsUndo(string action)
        {
            BoxCollider collider = OverrideCollider();
            string id = PropertyId("m_IsTrigger");
            var result = WithDetailedRowCount(0, () => Command(action, new JArray(id)));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.IsFalse(collider.isTrigger);
            JToken verified = result["data"]
                ["verification"]["observed_values"]["selected_field_verification"]["observed_values"][0]["observed_values"]
                .Single(record => record.Value<string>("property_path") == "m_IsTrigger");
            Assert.IsFalse(verified.Value<bool>("value"), result.ToString());
            Assert.IsTrue(verified.Value<bool>("matches_requested"), result.ToString());
            Assert.AreEqual(new Vector3(2, 3, 4), collider.size);
            Assert.IsTrue(scene.isDirty);
            Undo.PerformUndo();
            Assert.IsTrue(collider.isTrigger);
        }

        [TestCase("apply_overrides")]
        [TestCase("APPLY_OVERRIDES")]
        [TestCase("Apply_Overrides")]
        public void Apply_OnlySelectedPropertyPersistsToAsset(string action)
        {
            OverrideCollider();
            string id = PropertyId("m_IsTrigger");
            var result = WithDetailedRowCount(0, () => Command(action, new JArray(id), PrefabPath));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var assetCollider = AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath).GetComponentInChildren<BoxCollider>();
            Assert.IsTrue(assetCollider.isTrigger);
            JToken verified = result["data"]
                ["verification"]["observed_values"]["selected_field_verification"]["observed_values"][0]["observed_values"]
                .Single(record => record.Value<string>("property_path") == "m_IsTrigger");
            Assert.IsTrue(verified.Value<bool>("value"), result.ToString());
            Assert.IsTrue(verified.Value<bool>("matches_requested"), result.ToString());
            Assert.AreEqual(Vector3.one, assetCollider.size);
            Assert.AreEqual(new Vector3(2, 3, 4), instance.GetComponentInChildren<BoxCollider>().size);
        }

        [TestCase("LIST_OVERRIDES")]
        [TestCase("List_Overrides")]
        public void List_WithSelectionRemainsReadOnly(string action)
        {
            BoxCollider collider = OverrideCollider();
            var result = Command(action, new JArray(PropertyId("m_IsTrigger")));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.IsTrue(collider.isTrigger, "Listing must not revert a selected override.");
            Assert.IsNotEmpty((JArray)result["data"]["entries"]);
            Assert.IsFalse(AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath).GetComponentInChildren<BoxCollider>().isTrigger);
        }

        [TestCase("APPLY_OVERRIDES")]
        [TestCase("Apply_Overrides")]
        public void Apply_RequiresDestinationBeforeChangingOverrides(string action)
        {
            BoxCollider collider = OverrideCollider();
            var result = Command(action, new JArray(PropertyId("m_IsTrigger")));
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            Assert.IsTrue(collider.isTrigger);
            Assert.AreEqual(new Vector3(2, 3, 4), collider.size);
            Assert.IsFalse(AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath).GetComponentInChildren<BoxCollider>().isTrigger);
        }

        [Test]
        public void LargePrefabInstanceListsAllAddedOverridesWithBoundedPages()
        {
            var added = new GameObject[10001];
            for (int index = 0; index < 10001; index++)
            {
                added[index] = new GameObject("Added" + index);
                added[index].transform.SetParent(instance.transform, false);
            }
            string[] expectedIds = added
                .Select(go => "added_gameobject:" + go.GetInstanceIDCompat() + ":added")
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToArray();
            foreach (int offset in new[] { 0, 5000, 10000, 10001 })
            {
                int expectedCount = Math.Min(100, 10001 - offset);
                JObject result = WithDetailedRowCount(expectedCount, () => ListPage(offset));
                Assert.IsTrue(result.Value<bool>("success"), result.ToString());
                Assert.AreEqual(10001, result["data"].Value<int>("total"));
                var entries = (JArray)result["data"]["entries"];
                Assert.AreEqual(expectedCount, entries.Count);
                CollectionAssert.AreEqual(expectedIds.Skip(offset).Take(100), entries.Select(entry => entry.Value<string>("overrideId")));
                CollectionAssert.AreEqual(
                    entries.Select(entry => entry["target"].Value<int>("instanceId")),
                    result["data"]["groups"].Select(group => group["target"].Value<int>("instanceId"))
                );
                Assert.AreEqual(offset + expectedCount < 10001 ? (int?)(offset + expectedCount) : null, result["data"].Value<int?>("nextOffset"));
            }
            JObject filtered = WithDetailedRowCount(1, () => ListPage(objectId: added[5000].GetInstanceIDCompat()));
            Assert.AreEqual(1, filtered["data"].Value<int>("total"));
            Assert.AreEqual(added[5000].name, filtered["data"]["entries"][0]["target"].Value<string>("name"));
            Assert.AreEqual("Source/" + added[5000].name, filtered["data"]["entries"][0]["target"].Value<string>("path"));
            JObject noMatches = WithDetailedRowCount(0, () => ListPage(propertyFilter: "m_"));
            Assert.AreEqual(0, noMatches["data"].Value<int>("total"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void List_FiltersBeforeMaterializingPropertyValuesAndPreservesGroups(bool useOwnerId)
        {
            BoxCollider collider = OverrideCollider();
            JObject all = Command("list_overrides");
            int objectId = useOwnerId ? collider.gameObject.GetInstanceIDCompat() : collider.GetInstanceIDCompat();
            JToken[] expected = all["data"]
                ["entries"]
                .Where(entry => entry.Value<string>("propertyPath").IndexOf("m_", StringComparison.OrdinalIgnoreCase) >= 0)
                .ToArray();
            Assert.Greater(expected.Length, 1);
            JObject result = WithDetailedRowCount(1, () => ListPage(1, 1, objectId, "M_"));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(expected.Length, result["data"].Value<int>("total"));
            Assert.IsTrue(JToken.DeepEquals(expected[1], result["data"]["entries"][0]), result.ToString());
            Assert.IsTrue(JToken.DeepEquals(expected[1]["target"], result["data"]["groups"][0]["target"]));
            CollectionAssert.AreEqual(new[] { expected[1].Value<string>("overrideId") }, result["data"]["groups"][0]["overrideIds"].Values<string>());
        }

        [TestCase("apply_overrides")]
        [TestCase("revert_overrides")]
        public void Writes_RevalidatePreviouslyListedOverridesBeforeChangingAnyProperty(string action)
        {
            BoxCollider collider = OverrideCollider();
            string staleId = PropertyId("m_IsTrigger");
            string retainedId = PropertyId("m_Size");
            using (var serialized = new SerializedObject(collider))
            using (var property = serialized.FindProperty("m_IsTrigger"))
                PrefabUtility.RevertPropertyOverride(property, InteractionMode.AutomatedAction);
            JObject result = WithDetailedRowCount(0, () => Command(action, new JArray(retainedId, staleId), action == "apply_overrides" ? PrefabPath : null));
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("no longer exists", result.Value<string>("error"));
            Assert.AreEqual(new Vector3(2, 3, 4), collider.size);
            Assert.AreEqual(Vector3.one, AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath).GetComponentInChildren<BoxCollider>().size);
        }

        [Test]
        public void InvalidSelection_FailsBeforeAnyPropertyChanges()
        {
            BoxCollider collider = OverrideCollider();
            var result = Command("revert_overrides", new JArray(PropertyId("m_IsTrigger"), "property:stale:id"));
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.IsTrue(collider.isTrigger);
            Assert.AreEqual(new Vector3(2, 3, 4), collider.size);
        }

        [Test]
        public void SelectedPropertyDispositionRetainsUnselectedOverride()
        {
            BoxCollider collider = OverrideCollider();
            string id = PropertyId("m_IsTrigger");
            JObject result = Command("revert_overrides", new JArray(id));
            Assert.IsTrue((bool)result["success"], result.ToString());
            Assert.AreEqual("reverted", (string)result["data"]["dispositions"][0]["disposition"]);
            Assert.IsFalse(collider.isTrigger);
            Assert.AreEqual(new Vector3(2, 3, 4), collider.size);
            Assert.Greater((int)result["data"]["verification"]["observed_values"]["remaining_property_count"], 0);
            Assert.IsFalse((bool)result["data"]["verification"]["observed_values"]["selected"][0]["still_overridden"]);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RemainingPropertyCountIncludesGameObjectOverrides(bool retainSize)
        {
            BoxCollider collider = instance.GetComponentInChildren<BoxCollider>();
            collider.isTrigger = true;
            if (retainSize)
                collider.size = new Vector3(2, 3, 4);
            PrefabUtility.RecordPrefabInstancePropertyModifications(collider);
            collider.gameObject.SetActive(false);
            PrefabUtility.RecordPrefabInstancePropertyModifications(collider.gameObject);

            JObject result = Command("revert_overrides", new JArray(PropertyId("m_IsTrigger")));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.IsFalse(collider.isTrigger);
            Assert.IsFalse(collider.gameObject.activeSelf);
            JObject listing = Command("list_overrides");
            Assert.IsTrue(listing.Value<bool>("success"), listing.ToString());
            var paths = listing["data"]["entries"].Where(entry => (string)entry["kind"] == "property").Select(entry => (string)entry["propertyPath"]).ToArray();
            CollectionAssert.AreEquivalent(retainSize ? new[] { "m_IsActive", "m_Size" } : new[] { "m_IsActive" }, paths);
            JToken observed = result["data"]["verification"]["observed_values"];
            Assert.IsTrue(observed.Value<bool>("remaining_count_exact"), observed.ToString());
            Assert.AreEqual(paths.Length, observed.Value<int>("remaining_property_count"));
        }

        [Test]
        public void RemainingPropertyCountIsPartialForLargeHierarchy()
        {
            BoxCollider collider = OverrideCollider();
            string selected = PropertyId("m_IsTrigger");
            for (int index = 0; index < 128; index++)
                new GameObject("Added" + index).transform.SetParent(instance.transform, false);

            JObject result = Command("revert_overrides", new JArray(selected));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.IsFalse(collider.isTrigger);
            JToken verification = result["data"]["verification"];
            Assert.IsFalse(verification.Value<bool>("complete"));
            JToken observed = verification["observed_values"];
            Assert.IsFalse(observed.Value<bool>("remaining_count_exact"));
            Assert.LessOrEqual(observed.Value<int>("objects_scanned"), 128);
            Assert.LessOrEqual(observed.Value<int>("fields_scanned"), 1024);
        }

        [Test]
        public void Writes_RequireExplicitSelectionAndDestination()
        {
            OverrideCollider();
            Assert.IsFalse(Command("revert_overrides").Value<bool>("success"));
            Assert.IsFalse(Command("revert_overrides", new JArray()).Value<bool>("success"));
            Assert.IsFalse(Command("apply_overrides", new JArray(PropertyId("m_IsTrigger"))).Value<bool>("success"));
            Assert.IsFalse(Command("apply_overrides", new JArray(PropertyId("m_IsTrigger")), "Assets/../Outside.prefab").Value<bool>("success"));
            Assert.IsTrue(instance.GetComponentInChildren<BoxCollider>().isTrigger);
        }

        [Test]
        public void List_RejectsAmbiguousNamesAndSupportsObjectPagingFilter()
        {
            BoxCollider collider = OverrideCollider();
            var args = new JObject
            {
                ["action"] = "list_overrides",
                ["target"] = instance.GetInstanceIDCompat(),
                ["objectId"] = collider.GetInstanceIDCompat(),
                ["propertyFilter"] = "m_",
                ["pageSize"] = 1,
            };
            var result = JObject.FromObject(ManagePrefabs.HandleCommand(args));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(1, ((JArray)result["data"]["entries"]).Count);
            Assert.IsNotNull(result["data"]["nextOffset"].Value<int?>());
            var duplicate = new GameObject(instance.name);
            args["target"] = instance.name;
            result = JObject.FromObject(ManagePrefabs.HandleCommand(args));
            Assert.IsFalse(result.Value<bool>("success"));
            StringAssert.Contains("ambiguous", result.Value<string>("error"));
            Object.DestroyImmediate(duplicate);
        }

        [Test]
        public void StructuralOverrides_ListAndRevertAddedGameObject()
        {
            var added = new GameObject("Added");
            added.transform.SetParent(instance.transform);
            var result = Command("list_overrides");
            var entry = result["data"]["entries"].Single(e => e.Value<string>("kind") == "added_gameobject");
            result = WithDetailedRowCount(0, () => Command("revert_overrides", new JArray(entry.Value<string>("overrideId"))));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.IsNull(instance.transform.Find("Added"));
            Undo.PerformUndo();
            Assert.IsNotNull(instance.transform.Find("Added"));
        }

        [Test]
        public void StructuralOverrides_ListAndRevertRemovedComponent()
        {
            Object.DestroyImmediate(instance.GetComponentInChildren<BoxCollider>());
            var result = Command("list_overrides");
            var entry = result["data"]["entries"].Single(e => e.Value<string>("kind") == "removed_component");
            result = Command("revert_overrides", new JArray(entry.Value<string>("overrideId")));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.IsNotNull(instance.GetComponentInChildren<BoxCollider>());
        }

        [TestCase("apply_overrides")]
        [TestCase("APPLY_OVERRIDES")]
        [TestCase("Apply_Overrides")]
        public void StructuralOverrides_ApplyAddedObjectIncludesItsSubtreeOnly(string action)
        {
            var added = new GameObject("Added");
            added.transform.SetParent(instance.transform);
            var grandchild = new GameObject("Grandchild");
            grandchild.transform.SetParent(added.transform);
            OverrideCollider();
            var listed = Command("list_overrides");
            var entry = listed["data"]["entries"].Single(e => e.Value<string>("kind") == "added_gameobject");
            var result = WithDetailedRowCount(0, () => Command(action, new JArray(entry.Value<string>("overrideId")), PrefabPath));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath);
            Assert.IsNotNull(asset.transform.Find("Added/Grandchild"));
            Assert.IsFalse(asset.GetComponentInChildren<BoxCollider>().isTrigger);
            Assert.IsTrue(instance.GetComponentInChildren<BoxCollider>().isTrigger);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void StructuralOverrides_AddedComponentUsesExplicitSelection(bool apply)
        {
            var component = instance.AddComponent<AudioSource>();
            var listed = Command("list_overrides");
            var entry = listed["data"]["entries"].Single(e => e.Value<string>("kind") == "added_component");
            var result = WithDetailedRowCount(0, () =>
                Command(apply ? "apply_overrides" : "revert_overrides", new JArray(entry.Value<string>("overrideId")), apply ? PrefabPath : null)
            );
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(apply, instance.GetComponent<AudioSource>() != null);
            Assert.AreEqual(apply, AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath).GetComponent<AudioSource>() != null);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void StructuralOverrides_NonTransformDependencyFailsBeforeMutation(bool apply)
        {
            var source = instance.AddComponent<AudioSource>();
            var filter = instance.AddComponent<AudioLowPassFilter>();
            var listed = Command("list_overrides");
            var entry = listed["data"]
                ["entries"]
                .Single(e => e.Value<string>("kind") == "added_component" && e["target"].Value<int>("instanceId") == source.GetInstanceIDCompat());
            var result = Command(apply ? "apply_overrides" : "revert_overrides", new JArray(entry.Value<string>("overrideId")), apply ? PrefabPath : null);
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("RequireComponent", result.Value<string>("error"));
            Assert.IsTrue(source != null);
            Assert.IsTrue(filter != null);
            Assert.IsNull(AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath).GetComponent<AudioSource>());
            Assert.IsNull(AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath).GetComponent<AudioLowPassFilter>());
        }

        [TestCase(false)]
        [TestCase(true)]
        public void StructuralOverrides_CoupledComponentFailsBeforeMutation(bool apply)
        {
            var particles = instance.AddComponent<ParticleSystem>();
            var renderer = instance.GetComponent<ParticleSystemRenderer>();
            var listed = Command("list_overrides");
            var entry = listed["data"]
                ["entries"]
                .Single(e => e.Value<string>("kind") == "added_component" && e["target"].Value<int>("instanceId") == particles.GetInstanceIDCompat());
            var result = Command(apply ? "apply_overrides" : "revert_overrides", new JArray(entry.Value<string>("overrideId")), apply ? PrefabPath : null);
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("Coupled", result.Value<string>("error"));
            Assert.IsTrue(particles != null);
            Assert.IsTrue(renderer != null);
            Assert.IsNull(AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath).GetComponent<ParticleSystem>());
        }

        [TestCase(false)]
        [TestCase(true)]
        public void StructuralOverrides_ListAndChangeRemovedGameObject(bool apply)
        {
            var listed = Command("list_overrides");
            var capabilities = listed["data"]["removedGameObjectCapabilities"];
            bool canList = typeof(PrefabUtility).GetMethod("GetRemovedGameObjects", new[] { typeof(GameObject) }) != null;
            Assert.AreEqual(canList, capabilities.Value<bool>("list"));
            string method = apply ? "ApplyRemovedGameObject" : "RevertRemovedGameObject";
            bool canWrite =
                canList && typeof(PrefabUtility).GetMethod(method, new[] { typeof(GameObject), typeof(GameObject), typeof(InteractionMode) }) != null;
            Assert.AreEqual(canWrite, capabilities.Value<bool>(apply ? "apply" : "revert"));
            string action = apply ? "apply_overrides" : "revert_overrides";
            if (!canWrite)
            {
                var rejected = Command(action, new JArray("removed_gameobject:stale:id"), apply ? PrefabPath : null);
                Assert.IsFalse(rejected.Value<bool>("success"));
                StringAssert.Contains("active Editor", rejected.Value<string>("error"));
                Assert.IsNotNull(instance.transform.Find("Child"));
                return;
            }
            Object.DestroyImmediate(instance.transform.Find("Child").gameObject);
            listed = Command("list_overrides");
            var entry = listed["data"]["entries"].Single(e => e.Value<string>("kind") == "removed_gameobject");
            var result = Command(action, new JArray(entry.Value<string>("overrideId")), apply ? PrefabPath : null);
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(!apply, instance.transform.Find("Child") != null);
            Assert.AreEqual(!apply, AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath).transform.Find("Child") != null);
        }

        private sealed class RemovedItem
        {
            public GameObject parentOfRemovedGameObjectInInstance { get; set; }
            public GameObject assetGameObject { get; set; }
        }

        private static class ReadOnlyRemovedObjects
        {
            public static List<RemovedItem> GetRemovedGameObjects(GameObject root)
            {
                var source = PrefabUtility.GetCorrespondingObjectFromSource(root);
                return new List<RemovedItem>
                {
                    new RemovedItem { parentOfRemovedGameObjectInInstance = root, assetGameObject = source.transform.Find("Child").gameObject },
                };
            }
        }

        [TestCase(typeof(object), false)]
        [TestCase(typeof(ReadOnlyRemovedObjects), true)]
        public void StructuralOverrides_AbsentOrReadOnlyApiKeepsOtherOverridesAndRejectsWrites(Type provider, bool canList)
        {
            var api = new PrefabInstanceOverrides.RemovedGameObjectApi(provider);
            var collider = OverrideCollider();
            var listed = JObject.FromObject(PrefabInstanceOverrides.Handle(instance, "list_overrides", new JObject(), api));
            Assert.IsTrue(listed.Value<bool>("success"), listed.ToString());
            var capabilities = listed["data"]["removedGameObjectCapabilities"];
            Assert.AreEqual(canList, capabilities.Value<bool>("list"));
            Assert.IsFalse(capabilities.Value<bool>("apply"));
            Assert.IsFalse(capabilities.Value<bool>("revert"));
            Assert.IsFalse(listed["data"].Value<bool>("removedGameObjectsSupported"));
            var rows = (JArray)listed["data"]["entries"];
            Assert.IsTrue(rows.Any(row => row.Value<string>("kind") == "property"));
            string removed = rows.SingleOrDefault(row => row.Value<string>("kind") == "removed_gameobject")?.Value<string>("overrideId");
            Assert.AreEqual(canList, removed != null);
            foreach (string action in new[] { "apply_overrides", "revert_overrides" })
            {
                var args = new JObject
                {
                    ["prefabPath"] = PrefabPath,
                    ["overrideIds"] = new JArray(PropertyId("m_IsTrigger"), removed ?? "removed_gameobject:stale:id"),
                };
                var rejected = JObject.FromObject(PrefabInstanceOverrides.Handle(instance, action, args, api));
                Assert.IsFalse(rejected.Value<bool>("success"), rejected.ToString());
                StringAssert.Contains("active Editor", rejected.Value<string>("error"));
                Assert.IsTrue(collider.isTrigger);
                Assert.IsFalse(AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath).GetComponentInChildren<BoxCollider>().isTrigger);
            }
        }

        [Test]
        public void NestedInstance_RequiresItsOwnDestinationAsset()
        {
            Object.DestroyImmediate(instance);
            var outer = new GameObject("Outer");
            var nested = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath), scene);
            nested.transform.SetParent(outer.transform);
            string outerPath = Folder + "/Outer.prefab";
            PrefabUtility.SaveAsPrefabAsset(outer, outerPath);
            Object.DestroyImmediate(outer);
            outer = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(outerPath), scene);
            instance = outer.transform.GetChild(0).gameObject;
            OverrideCollider();
            var listed = Command("list_overrides");
            Assert.AreEqual(PrefabPath, listed["data"].Value<string>("prefabPath"));
            var rejected = Command("apply_overrides", new JArray(PropertyId("m_IsTrigger")), outerPath);
            Assert.IsFalse(rejected.Value<bool>("success"));
            Assert.IsFalse(AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath).GetComponentInChildren<BoxCollider>().isTrigger);
        }
    }
}

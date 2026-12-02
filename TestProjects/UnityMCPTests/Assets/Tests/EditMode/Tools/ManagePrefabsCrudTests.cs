using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using MCPForUnity.Editor.Tools.Prefabs;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;
using static MCPForUnityTests.Editor.TestUtilities;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace MCPForUnityTests.Editor.Tools
{
    /// <summary>
    /// Tests for Prefab CRUD operations: create_from_gameobject, get_info, get_hierarchy, modify_contents.
    /// </summary>
    public class ManagePrefabsCrudTests
    {
        private const string TempDirectory = "Assets/Temp/ManagePrefabsCrudTests";

        [SetUp]
        public void SetUp()
        {
            StageUtility.GoToMainStage();
            EnsureFolder(TempDirectory);
        }

        [TearDown]
        public void TearDown()
        {
            StageUtility.GoToMainStage();

            if (AssetDatabase.IsValidFolder(TempDirectory))
            {
                AssetDatabase.DeleteAsset(TempDirectory);
            }

            CleanupEmptyParentFolders(TempDirectory);
        }

        [Test]
        public void CreateFromPrefabChild_DoesNotUnpackOuterInstanceOrSiblings()
        {
            string sourcePath = TempDirectory + "/Outer.prefab";
            var nested = new GameObject("Nested");
            new GameObject("Child").transform.SetParent(nested.transform);
            var nestedAsset = PrefabUtility.SaveAsPrefabAsset(nested, TempDirectory + "/Nested.prefab");
            UnityEngine.Object.DestroyImmediate(nested);
            var root = new GameObject("Outer");
            var nestedInstance = (GameObject)PrefabUtility.InstantiatePrefab(nestedAsset);
            nestedInstance.transform.SetParent(root.transform);
            new GameObject("Sibling").transform.SetParent(root.transform);
            var asset = PrefabUtility.SaveAsPrefabAsset(root, sourcePath);
            UnityEngine.Object.DestroyImmediate(root);
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(asset);
            try
            {
                var child = instance.transform.Find("Nested/Child").gameObject;
                var sibling = instance.transform.Find("Sibling").gameObject;
                var result = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "create_from_gameobject",
                            ["target"] = child.GetInstanceIDCompat(),
                            ["prefabPath"] = TempDirectory + "/New.prefab",
                            ["unlinkIfInstance"] = true,
                        }
                    )
                );
                Assert.IsFalse(result.Value<bool>("success"), result.ToString());
                Assert.IsTrue(PrefabUtility.IsPartOfPrefabInstance(instance));
                Assert.IsTrue(PrefabUtility.IsPartOfPrefabInstance(child));
                Assert.IsTrue(PrefabUtility.IsPartOfPrefabInstance(sibling));
                Assert.IsNull(AssetDatabase.LoadAssetAtPath<GameObject>(TempDirectory + "/New.prefab"));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(instance);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CreateFromPrefabRoot_SaveFailurePreservesLinksOverridesAndReferences(bool saveBeforeFailure)
        {
            string sourcePath = TempDirectory + "/Source.prefab";
            string nestedPath = TempDirectory + "/Nested.prefab";
            string destination = TempDirectory + "/Failed.prefab";
            var nestedRoot = new GameObject("Nested");
            var nestedAsset = PrefabUtility.SaveAsPrefabAsset(nestedRoot, nestedPath);
            UnityEngine.Object.DestroyImmediate(nestedRoot);
            var root = new GameObject("Source");
            ((GameObject)PrefabUtility.InstantiatePrefab(nestedAsset)).transform.SetParent(root.transform);
            var asset = PrefabUtility.SaveAsPrefabAsset(root, sourcePath);
            UnityEngine.Object.DestroyImmediate(root);
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(asset);
            var nested = instance.transform.GetChild(0);
            instance.layer = 7;
            PrefabUtility.RecordPrefabInstancePropertyModifications(instance);
            nested.localScale = new Vector3(2, 3, 4);
            PrefabUtility.RecordPrefabInstancePropertyModifications(nested);
            var holder = new GameObject("ExternalReference");
            var reference = holder.AddComponent<SkinnedMeshRenderer>();
            reference.rootBone = nested;
            int instanceId = instance.GetInstanceIDCompat();
            int nestedId = nested.gameObject.GetInstanceIDCompat();
            var field = typeof(ManagePrefabs).GetField("SavePrefabForCreate", BindingFlags.Static | BindingFlags.NonPublic);
            var original = (Func<GameObject, string, InteractionMode, bool>)field.GetValue(null);
            try
            {
                field.SetValue(
                    null,
                    new Func<GameObject, string, InteractionMode, bool>(
                        (source, path, mode) =>
                        {
                            if (saveBeforeFailure)
                                Assert.IsTrue(original(source, path, mode));
                            return false;
                        }
                    )
                );
                var result = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "create_from_gameobject",
                            ["target"] = instanceId,
                            ["prefabPath"] = destination,
                            ["unlinkIfInstance"] = true,
                        }
                    )
                );
                Assert.IsFalse(result.Value<bool>("success"), result.ToString());
                Assert.AreEqual(sourcePath, PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(instance));
                Assert.AreEqual(nestedPath, PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(nested.gameObject));
                Assert.AreEqual(instanceId, instance.GetInstanceIDCompat());
                Assert.AreEqual(nestedId, instance.transform.GetChild(0).gameObject.GetInstanceIDCompat());
                Assert.AreEqual(nested, reference.rootBone);
                Assert.AreEqual(7, instance.layer);
                Assert.AreEqual(new Vector3(2, 3, 4), nested.localScale);
                Assert.IsTrue(new SerializedObject(instance).FindProperty("m_Layer").prefabOverride);
                Assert.IsTrue(new SerializedObject(nested).FindProperty("m_LocalScale.x").prefabOverride);
                Assert.AreEqual(saveBeforeFailure, AssetDatabase.LoadAssetAtPath<GameObject>(destination) != null);
            }
            finally
            {
                field.SetValue(null, original);
                UnityEngine.Object.DestroyImmediate(holder);
                UnityEngine.Object.DestroyImmediate(instance);
            }
        }

        #region CREATE Tests

        [Test]
        public void CreateFromPrefabRoot_OverwriteProtectsLinkedSourcesAndAllowsUnrelatedDestination()
        {
            string nestedPath = CreateTestPrefab("Nested");
            string addedPath = CreateTestPrefab("Added");
            string unrelatedPath = CreateTestPrefab("Unrelated");
            string basePath = TempDirectory + "/Base.prefab";
            string variantPath = TempDirectory + "/Variant.prefab";
            var root = new GameObject("Base");
            var nestedAsset = AssetDatabase.LoadAssetAtPath<GameObject>(nestedPath);
            ((GameObject)PrefabUtility.InstantiatePrefab(nestedAsset)).transform.SetParent(root.transform);
            var baseAsset = PrefabUtility.SaveAsPrefabAsset(root, basePath);
            UnityEngine.Object.DestroyImmediate(root);
            var baseInstance = (GameObject)PrefabUtility.InstantiatePrefab(baseAsset);
            var variantAsset = PrefabUtility.SaveAsPrefabAsset(baseInstance, variantPath);
            UnityEngine.Object.DestroyImmediate(baseInstance);
            Assert.AreEqual(PrefabAssetType.Variant, PrefabUtility.GetPrefabAssetType(variantAsset));
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(variantAsset);
            try
            {
                var nested = instance.transform.GetChild(0).gameObject;
                var added = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(addedPath));
                added.transform.SetParent(instance.transform);
                added.SetActive(false);
                nested.layer = 7;
                PrefabUtility.RecordPrefabInstancePropertyModifications(nested);
                var ids = new[] { instance.GetInstanceIDCompat(), nested.GetInstanceIDCompat(), added.GetInstanceIDCompat() };
                var request = new JObject
                {
                    ["action"] = "create_from_gameobject",
                    ["target"] = ids[0],
                    ["allowOverwrite"] = true,
                    ["unlinkIfInstance"] = true,
                };
                foreach (string destination in new[] { variantPath, basePath, nestedPath, addedPath })
                {
                    var before = File.ReadAllBytes(destination);
                    int undoGroup = Undo.GetCurrentGroup();
                    request["prefabPath"] = destination;
                    var rejected = ToJObject(ManagePrefabs.HandleCommand(request));
                    Assert.IsFalse(rejected.Value<bool>("success"), rejected.ToString());
                    StringAssert.Contains("linked instance depends on it", rejected.Value<string>("error"));
                    Assert.AreEqual(undoGroup, Undo.GetCurrentGroup(), "Rejection must precede the native unpack group.");
                    CollectionAssert.AreEqual(before, File.ReadAllBytes(destination));
                    Assert.AreEqual(variantPath, PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(instance));
                    Assert.AreEqual(nestedPath, PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(nested));
                    Assert.AreEqual(addedPath, PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(added));
                    Assert.AreEqual(ids[0], instance.GetInstanceIDCompat());
                    Assert.AreEqual(ids[1], instance.transform.GetChild(0).gameObject.GetInstanceIDCompat());
                    Assert.AreEqual(ids[2], instance.transform.GetChild(1).gameObject.GetInstanceIDCompat());
                    Assert.AreEqual(7, nested.layer);
                    Assert.IsTrue(new SerializedObject(nested).FindProperty("m_Layer").prefabOverride);
                }

                string unrelatedGuid = AssetDatabase.AssetPathToGUID(unrelatedPath);
                request["prefabPath"] = unrelatedPath;
                var replaced = ToJObject(ManagePrefabs.HandleCommand(request));
                Assert.IsTrue(replaced.Value<bool>("success"), replaced.ToString());
                Assert.IsTrue(replaced["data"].Value<bool>("wasReplaced"));
                Assert.AreEqual(unrelatedGuid, AssetDatabase.AssetPathToGUID(unrelatedPath));
                Assert.AreEqual(unrelatedPath, PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(instance));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(instance);
            }
        }

        [TestCase("integer_id")]
        [TestCase("string_id")]
        [TestCase("name")]
        [TestCase("path")]
        [TestCase("absolute_path")]
        public void CreateFromGameObject_TargetFormsReturnSavedRootForSubsequentEdit(string targetForm)
        {
            string prefabPath = TempDirectory + "/ProbeCube.prefab";
            GameObject parent = new GameObject("PrefabTargetParent");
            GameObject source = new GameObject("McpProbeCube");
            source.transform.SetParent(parent.transform);
            GameObject child = new GameObject("PreservedChild");
            child.transform.SetParent(source.transform);
            JToken target = source.name;
            if (targetForm == "integer_id")
                target = source.GetInstanceIDCompat();
            if (targetForm == "string_id")
                target = source.GetInstanceIDCompat().ToString();
            if (targetForm == "path")
                target = "PrefabTargetParent/McpProbeCube";
            if (targetForm == "absolute_path")
                target = "/PrefabTargetParent/McpProbeCube";
            try
            {
                var result = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "create_from_gameobject",
                            ["target"] = target,
                            ["prefabPath"] = prefabPath,
                        }
                    )
                );
                Assert.IsTrue(result.Value<bool>("success"), result.ToString());
                GameObject saved = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                Assert.IsNotNull(saved);
                Assert.AreEqual("ProbeCube", saved.name);
                Assert.AreEqual(saved.name, result["data"].Value<string>("rootObjectName"));
                Assert.AreEqual(saved.name, result["data"].Value<string>("rootObjectPath"));
                Assert.AreEqual("McpProbeCube", source.name);
                Assert.AreEqual(source.name, result["data"].Value<string>("instanceName"));
                Assert.AreEqual(parent.transform, source.transform.parent);
                Assert.IsNotNull(saved.transform.Find("PreservedChild"));
                var modified = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["target"] = result["data"]["rootObjectPath"],
                            ["scale"] = new JArray(0.75f, 0.75f, 0.75f),
                        }
                    )
                );
                Assert.IsTrue(modified.Value<bool>("success"), modified.ToString());
                Assert.AreEqual(Vector3.one * 0.75f, AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath).transform.localScale);
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
                UnityEngine.Object.DestroyImmediate(parent);
            }
        }

        [Test]
        public void CreateFromGameObject_RejectsAmbiguousNameBeforeSaving()
        {
            string prefabPath = TempDirectory + "/Ambiguous.prefab";
            GameObject first = new GameObject("DuplicatePrefabTarget");
            GameObject second = new GameObject("DuplicatePrefabTarget");
            try
            {
                var result = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "create_from_gameobject",
                            ["target"] = first.name,
                            ["prefabPath"] = prefabPath,
                        }
                    )
                );
                Assert.IsFalse(result.Value<bool>("success"));
                StringAssert.Contains("ambiguous", result.Value<string>("error"));
                Assert.IsNull(AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath));
                Assert.IsFalse(PrefabUtility.IsPartOfPrefabInstance(first));
                Assert.IsFalse(PrefabUtility.IsPartOfPrefabInstance(second));
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
                UnityEngine.Object.DestroyImmediate(first);
                UnityEngine.Object.DestroyImmediate(second);
            }
        }

        [Test]
        public void CreateFromGameObject_CreatesNewPrefab()
        {
            string prefabPath = Path.Combine(TempDirectory, "NewPrefab.prefab").Replace('\\', '/');
            GameObject sceneObject = new GameObject("TestObject");

            try
            {
                var result = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "create_from_gameobject",
                            ["target"] = sceneObject.name,
                            ["prefabPath"] = prefabPath,
                        }
                    )
                );

                Assert.IsTrue(result.Value<bool>("success"));
                Assert.AreEqual(prefabPath, result["data"].Value<string>("prefabPath"));
                Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath));
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
                if (sceneObject != null)
                    UnityEngine.Object.DestroyImmediate(sceneObject, true);
            }
        }

        [Test]
        public void CreateFromGameObject_HandlesExistingPrefabsAndLinks()
        {
            // Tests: unlinkIfInstance, allowOverwrite, unique path generation
            string prefabPath = Path.Combine(TempDirectory, "Existing.prefab").Replace('\\', '/');
            GameObject sourceObject = new GameObject("SourceObject");

            try
            {
                // Create initial prefab and link source object
                PrefabUtility.SaveAsPrefabAssetAndConnect(sourceObject, prefabPath, InteractionMode.AutomatedAction);
                Assert.IsTrue(PrefabUtility.IsAnyPrefabInstanceRoot(sourceObject));

                // Without unlink - should fail (already linked)
                string newPath = Path.Combine(TempDirectory, "New.prefab").Replace('\\', '/');
                var failResult = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "create_from_gameobject",
                            ["target"] = sourceObject.name,
                            ["prefabPath"] = newPath,
                        }
                    )
                );
                Assert.IsFalse(failResult.Value<bool>("success"));
                Assert.IsTrue(failResult.Value<string>("error").Contains("already linked"));

                // With unlinkIfInstance - should succeed
                var unlinkResult = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "create_from_gameobject",
                            ["target"] = sourceObject.name,
                            ["prefabPath"] = newPath,
                            ["unlinkIfInstance"] = true,
                        }
                    )
                );
                Assert.IsTrue(unlinkResult.Value<bool>("success"));
                Assert.IsTrue(unlinkResult["data"].Value<bool>("wasUnlinked"));

                // With allowOverwrite - should replace
                GameObject anotherObject = new GameObject("AnotherObject");
                var overwriteResult = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "create_from_gameobject",
                            ["target"] = anotherObject.name,
                            ["prefabPath"] = newPath,
                            ["allowOverwrite"] = true,
                        }
                    )
                );
                Assert.IsTrue(overwriteResult.Value<bool>("success"));
                Assert.IsTrue(overwriteResult["data"].Value<bool>("wasReplaced"));
                UnityEngine.Object.DestroyImmediate(anotherObject, true);

                // Without overwrite on existing - should generate unique path
                GameObject thirdObject = new GameObject("ThirdObject");
                var uniqueResult = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "create_from_gameobject",
                            ["target"] = thirdObject.name,
                            ["prefabPath"] = newPath,
                        }
                    )
                );
                Assert.IsTrue(uniqueResult.Value<bool>("success"));
                Assert.AreNotEqual(newPath, uniqueResult["data"].Value<string>("prefabPath"));
                SafeDeleteAsset(uniqueResult["data"].Value<string>("prefabPath"));
                UnityEngine.Object.DestroyImmediate(thirdObject, true);
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
                SafeDeleteAsset(Path.Combine(TempDirectory, "New.prefab").Replace('\\', '/'));
                if (sourceObject != null)
                    UnityEngine.Object.DestroyImmediate(sourceObject, true);
            }
        }

        [Test]
        public void CreateFromGameObject_FindsInactiveObject_WhenSearchInactiveIsTrue()
        {
            string prefabPath = Path.Combine(TempDirectory, "InactiveTest.prefab").Replace('\\', '/');
            GameObject inactiveObject = new GameObject("InactiveObject");
            inactiveObject.SetActive(false);

            try
            {
                // Without searchInactive - should fail to find inactive object
                var failResult = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "create_from_gameobject",
                            ["target"] = inactiveObject.name,
                            ["prefabPath"] = prefabPath,
                        }
                    )
                );
                Assert.IsFalse(failResult.Value<bool>("success"));

                // With searchInactive - should succeed
                var successResult = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "create_from_gameobject",
                            ["target"] = inactiveObject.name,
                            ["prefabPath"] = prefabPath,
                            ["searchInactive"] = true,
                        }
                    )
                );
                Assert.IsTrue(successResult.Value<bool>("success"));
                Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath));
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
                if (inactiveObject != null)
                    UnityEngine.Object.DestroyImmediate(inactiveObject, true);
            }
        }

        #endregion

        #region READ Tests

        [Test]
        public void GetInfo_ReturnsMetadata()
        {
            string prefabPath = CreateTestPrefab("InfoTest");

            try
            {
                var result = ToJObject(ManagePrefabs.HandleCommand(new JObject { ["action"] = "get_info", ["prefabPath"] = prefabPath }));

                Assert.IsTrue(result.Value<bool>("success"));
                var data = result["data"] as JObject;
                Assert.AreEqual(prefabPath, data.Value<string>("assetPath"));
                Assert.IsNotNull(data.Value<string>("guid"));
                Assert.AreEqual("Regular", data.Value<string>("prefabType"));
                Assert.AreEqual("InfoTest", data.Value<string>("rootObjectName"));
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
            }
        }

        [Test]
        public void GetHierarchy_ReturnsHierarchyWithNestingInfo()
        {
            // Create a prefab with nested prefab instance
            string childPrefabPath = CreateTestPrefab("ChildPrefab");
            string containerPath = null;

            try
            {
                GameObject container = new GameObject("Container");
                GameObject child1 = new GameObject("Child1");
                child1.transform.parent = container.transform;

                // Add nested prefab instance
                GameObject nestedInstance = PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(childPrefabPath)) as GameObject;
                nestedInstance.transform.parent = container.transform;

                containerPath = Path.Combine(TempDirectory, "Container.prefab").Replace('\\', '/');
                PrefabUtility.SaveAsPrefabAsset(container, containerPath, out bool _);
                UnityEngine.Object.DestroyImmediate(container);
                AssetDatabase.Refresh();

                var result = ToJObject(ManagePrefabs.HandleCommand(new JObject { ["action"] = "get_hierarchy", ["prefabPath"] = containerPath }));

                Assert.IsTrue(result.Value<bool>("success"));
                var data = result["data"] as JObject;
                var items = data["items"] as JArray;
                Assert.IsTrue(data.Value<int>("total") >= 3); // Container, Child1, nested prefab

                // Verify root and nested prefab info
                var root = items.Cast<JObject>().FirstOrDefault(j => j["prefab"]["isRoot"].Value<bool>());
                Assert.IsNotNull(root);
                Assert.AreEqual("Container", root.Value<string>("name"));

                var nested = items.Cast<JObject>().FirstOrDefault(j => j["prefab"]["isNestedRoot"].Value<bool>());
                Assert.IsNotNull(nested);
                Assert.AreEqual(1, nested["prefab"]["nestingDepth"].Value<int>());
            }
            finally
            {
                if (containerPath != null)
                    SafeDeleteAsset(containerPath);
                SafeDeleteAsset(childPrefabPath);
            }
        }

        #endregion

        #region UPDATE Tests (ModifyContents)

        private string CreatePagingPrefab(int width, int depth = 0, int nameLength = 9)
        {
            string path = TempDirectory + "/Paging.prefab";
            var root = new GameObject("PagingRoot");
            try
            {
                for (int i = 0; i < width; i++)
                    new GameObject(new string('x', nameLength)).transform.SetParent(root.transform, false);
                Transform parent = root.transform;
                for (int i = 0; i < depth; i++)
                {
                    var child = new GameObject("Depth" + i);
                    child.transform.SetParent(parent, false);
                    parent = child.transform;
                }
                PrefabUtility.SaveAsPrefabAsset(root, path);
                return path;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        private static JObject ReadHierarchyPage(string path, int size = 50, string cursor = null, int depth = 64)
        {
            return ToJObject(
                ManagePrefabs.HandleCommand(
                    new JObject
                    {
                        ["action"] = "get_hierarchy",
                        ["prefabPath"] = path,
                        ["page_size"] = size,
                        ["max_depth"] = depth,
                        ["cursor"] = cursor,
                    }
                )
            );
        }

        [Test]
        public void HierarchyPaging_WideStablePrefabHasOrderedUniqueContinuationAndUnloads()
        {
            string path = CreatePagingPrefab(603);
            int scenesBefore = UnityEngine.SceneManagement.SceneManager.sceneCount;
            int previewsBefore = EditorSceneManager.previewSceneCount;
            var keys = new List<string>();
            string cursor = null;
            int pages = 0;
            do
            {
                var response = ReadHierarchyPage(path, 37, cursor);
                Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                var data = (JObject)response["data"];
                var items = (JArray)data["items"];
                Assert.LessOrEqual(items.Count, 37);
                Assert.LessOrEqual(data.Value<int>("work_used"), data.Value<int>("work_limit"));
                Assert.LessOrEqual(System.Text.Encoding.UTF8.GetByteCount(response.ToString(Newtonsoft.Json.Formatting.None)), 262144);
                keys.AddRange(items.Select(item => item.Value<string>("hierarchyKey")));
                cursor = data.Value<string>("next_cursor");
                if (cursor != null)
                {
                    Assert.IsFalse(data.Value<bool>("total_known"));
                    Assert.AreEqual(JTokenType.Null, data["total"].Type);
                }
                else
                    Assert.AreEqual(604, data.Value<int>("total"));
                Assert.AreEqual(scenesBefore, UnityEngine.SceneManagement.SceneManager.sceneCount);
                Assert.AreEqual(previewsBefore, EditorSceneManager.previewSceneCount);
                Assert.Less(++pages, 30);
            } while (cursor != null);
            Assert.AreEqual(604, keys.Count);
            Assert.AreEqual(keys.Count, keys.Distinct().Count());
            CollectionAssert.AreEqual(new[] { "0", "0/0", "0/1" }, keys.Take(3));
            Assert.IsNull(PrefabStageUtility.GetCurrentPrefabStage());
        }

        [TestCase(37)]
        [TestCase(150)]
        public void HierarchyPaging_MeasuresWholeTraversalAndNativeLoads(int pageSize)
        {
            string path = CreatePagingPrefab(603);
            Assert.IsTrue(ReadHierarchyPage(path, pageSize).Value<bool>("success"));
            int previewScenes = EditorSceneManager.previewSceneCount;
            var field = typeof(ManagePrefabs).GetField("LoadHierarchyPrefabContents", BindingFlags.Static | BindingFlags.NonPublic);
            var original = (Func<string, GameObject>)field.GetValue(null);
            int nativeLoads = 0;
            long nativeLoadTicks = 0;
            Func<string, GameObject> measure = assetPath =>
            {
                long start = Stopwatch.GetTimestamp();
                try
                {
                    return original(assetPath);
                }
                finally
                {
                    nativeLoads++;
                    nativeLoadTicks += Stopwatch.GetTimestamp() - start;
                }
            };
            var keys = new HashSet<string>();
            long handlerTicks = 0;
            long maxPageTicks = 0;
            int pages = 0;
            string cursor = null;
            try
            {
                field.SetValue(null, measure);
                do
                {
                    var request = new JObject
                    {
                        ["action"] = "get_hierarchy",
                        ["prefabPath"] = path,
                        ["page_size"] = pageSize,
                        ["cursor"] = cursor,
                    };
                    long start = Stopwatch.GetTimestamp();
                    object result = ManagePrefabs.HandleCommand(request);
                    long ticks = Stopwatch.GetTimestamp() - start;
                    handlerTicks += ticks;
                    maxPageTicks = Math.Max(maxPageTicks, ticks);
                    var response = ToJObject(result);
                    Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                    var data = (JObject)response["data"];
                    foreach (JObject row in data["items"])
                        Assert.IsTrue(keys.Add(row.Value<string>("hierarchyKey")));
                    cursor = data.Value<string>("next_cursor");
                    Assert.AreEqual(previewScenes, EditorSceneManager.previewSceneCount);
                    Assert.Less(++pages, 30);
                } while (cursor != null);
            }
            finally
            {
                field.SetValue(null, original);
            }
            Assert.AreEqual(604, keys.Count);
            Assert.Greater(pages, 1);
            Assert.Greater(nativeLoads, 0, "The traversal must exercise the measured native load boundary.");
            Assert.LessOrEqual(nativeLoads, pages);
            double ms = 1000.0 / Stopwatch.Frequency;
            TestContext.WriteLine(
                FormattableString.Invariant(
                    $"prefab_hierarchy_paging nodes={keys.Count} page_size={pageSize} pages={pages} native_loads={nativeLoads} native_load_ms={nativeLoadTicks * ms:F3} handler_ms={handlerTicks * ms:F3} slowest_page_ms={maxPageTicks * ms:F3}"
                )
            );
        }

        [Test]
        public void HierarchyPaging_DeepScopeAndOutputAreExplicitlyBounded()
        {
            string path = CreatePagingPrefab(0, 150);
            var data = (JObject)ReadHierarchyPage(path, 500, depth: 12)["data"];
            Assert.AreEqual(13, ((JArray)data["items"]).Count);
            Assert.IsTrue(data.Value<bool>("depth_limited"));
            Assert.AreEqual(12, data.Value<int>("max_depth"));
            Assert.IsNull(data.Value<string>("next_cursor"));
            path = CreatePagingPrefab(200, nameLength: 4096);
            var response = ReadHierarchyPage(path, 500);
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.LessOrEqual(System.Text.Encoding.UTF8.GetByteCount(response.ToString(Newtonsoft.Json.Formatting.None)), 262144);
            Assert.IsTrue(response["data"].Value<bool>("metadata_truncated"));
        }

        [TestCase("page_size", "0")]
        [TestCase("page_size", "501")]
        [TestCase("page_size", "1.5")]
        [TestCase("page_size", "true")]
        [TestCase("max_depth", "-1")]
        [TestCase("max_depth", "129")]
        [TestCase("cursor", "123")]
        public void HierarchyPaging_InvalidOptionsAreRejectedWithoutLoading(string key, string json)
        {
            string path = CreatePagingPrefab(1);
            int count = UnityEngine.SceneManagement.SceneManager.sceneCount;
            var response = ToJObject(
                ManagePrefabs.HandleCommand(
                    new JObject
                    {
                        ["action"] = "get_hierarchy",
                        ["prefabPath"] = path,
                        [key] = JToken.Parse(json),
                    }
                )
            );
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(count, UnityEngine.SceneManagement.SceneManager.sceneCount);
        }

        [Test]
        public void HierarchyPaging_CursorRejectsChangedOptionsAndSavedSource()
        {
            string path = CreatePagingPrefab(8);
            string cursor = ReadHierarchyPage(path, 2)["data"].Value<string>("next_cursor");
            Assert.IsNotEmpty(cursor);
            Assert.IsFalse(ReadHierarchyPage(path, 3, cursor).Value<bool>("success"));
            var contents = PrefabUtility.LoadPrefabContents(path);
            try
            {
                contents.transform.GetChild(0).name = "Changed";
                PrefabUtility.SaveAsPrefabAsset(contents, path);
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(contents);
            }
            var response = ReadHierarchyPage(path, 2, cursor);
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("stale_cursor", response.ToString());
        }

        [Test]
        public void HierarchyPaging_CancellationIsCheckedAfterWorkHasStarted()
        {
            var helper = typeof(ManagePrefabs).Assembly.GetType("MCPForUnity.Editor.Helpers.HierarchyPaging", true);
            var type = helper.GetNestedType("Budget", BindingFlags.NonPublic);
            using var cancellation = new CancellationTokenSource();
            var budget = Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { cancellation.Token }, null);
            var spend = type.GetMethod("Spend", BindingFlags.Instance | BindingFlags.NonPublic);
            spend.Invoke(budget, new object[] { 1 });
            cancellation.Cancel();
            var exception = Assert.Throws<TargetInvocationException>(() => spend.Invoke(budget, new object[] { 1 }));
            Assert.IsInstanceOf<OperationCanceledException>(exception.InnerException);
            Assert.AreEqual(1, type.GetField("Used", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(budget));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void HierarchyPaging_LoadedScopeUnloadsAfterCancellationOrReadFailure(bool cancel)
        {
            string path = CreatePagingPrefab(603);
            var helper = typeof(ManagePrefabs).Assembly.GetType("MCPForUnity.Editor.Helpers.HierarchyPaging", true);
            var flags = BindingFlags.Static | BindingFlags.NonPublic;
            var options = helper.GetMethod("Parse", flags).Invoke(null, new object[] { new JObject(), false });
            var state = helper.GetMethod("Resume", flags).Invoke(null, new object[] { options, "prefab:" + path, "owned-revision" });
            var build = typeof(ManagePrefabs).GetMethod("BuildHierarchyPage", flags);
            var lifecycle = typeof(ManagePrefabs).GetMethod("ReadLoadedPrefab", flags);
            int scenes = UnityEngine.SceneManagement.SceneManager.sceneCount;
            int previews = EditorSceneManager.previewSceneCount;
            using var cancellation = new CancellationTokenSource();
            bool observedLoadedPreview = false;
            Func<GameObject, object> read = contents =>
            {
                observedLoadedPreview = EditorSceneManager.IsPreviewScene(contents.scene) && EditorSceneManager.previewSceneCount > previews;
                if (!cancel)
                    throw new InvalidOperationException("Owned read failure after native load.");
                cancellation.Cancel();
                try
                {
                    return build.Invoke(null, new object[] { contents.transform, path, options, state, cancellation.Token });
                }
                catch (TargetInvocationException exception)
                {
                    throw exception.InnerException ?? exception;
                }
            };
            var failure = Assert.Throws<TargetInvocationException>(() => lifecycle.Invoke(null, new object[] { path, read }));
            Assert.IsTrue(observedLoadedPreview, "The actual read scope must contain a loaded prefab preview before failure/cancellation.");
            if (cancel)
                Assert.IsInstanceOf<OperationCanceledException>(failure.InnerException);
            else
                Assert.IsInstanceOf<InvalidOperationException>(failure.InnerException);
            Assert.AreEqual(scenes, UnityEngine.SceneManagement.SceneManager.sceneCount);
            Assert.AreEqual(previews, EditorSceneManager.previewSceneCount);
            Assert.IsNull(PrefabStageUtility.GetCurrentPrefabStage());
        }

        [Test]
        public void HierarchyPaging_TokenOverloadPreservesSuccessAndRejectsPreCancelledWork()
        {
            string path = CreatePagingPrefab(1);
            var request = new JObject { ["action"] = "get_hierarchy", ["prefabPath"] = path };
            var field = typeof(ManagePrefabs).GetField("LoadHierarchyPrefabContents", BindingFlags.Static | BindingFlags.NonPublic);
            var original = (Func<string, GameObject>)field.GetValue(null);
            int loads = 0;
            Func<string, GameObject> observe = assetPath =>
            {
                loads++;
                return original(assetPath);
            };
            try
            {
                field.SetValue(null, observe);
                var response = ToJObject(ManagePrefabs.HandleCommand(request, CancellationToken.None).GetAwaiter().GetResult());
                Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                Assert.AreEqual(2, ((JArray)response["data"]["items"]).Count);
                Assert.AreEqual(1, loads);
                int previews = EditorSceneManager.previewSceneCount;
                using var cancellation = new CancellationTokenSource();
                cancellation.Cancel();
                Assert.Throws<OperationCanceledException>(() => ManagePrefabs.HandleCommand(request, cancellation.Token));
                Assert.AreEqual(1, loads, "Pre-cancelled dispatch must not open the prefab.");
                Assert.AreEqual(previews, EditorSceneManager.previewSceneCount);
            }
            finally
            {
                field.SetValue(null, original);
            }
        }

        [Test]
        public void HierarchyPaging_DeepContinuationResumesAfterWorkLimitWithoutOmissions()
        {
            string path = CreatePagingPrefab(0, 150);
            string cursor = null;
            var keys = new List<string>();
            bool workLimited = false;
            int pages = 0;
            int previews = EditorSceneManager.previewSceneCount;
            do
            {
                var response = ReadHierarchyPage(path, 500, cursor, 128);
                Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                var data = (JObject)response["data"];
                var items = (JArray)data["items"];
                Assert.Greater(items.Count, 0, "Every continuation must make progress.");
                Assert.LessOrEqual(data.Value<int>("work_used"), 4096);
                Assert.AreEqual(1409, data.Value<int>("hierarchy_key_limit"));
                Assert.AreEqual(512, data.Value<int>("string_limit"));
                foreach (var item in items)
                    Assert.LessOrEqual(item.Value<string>("hierarchyKey").Length, data.Value<int>("hierarchy_key_limit"));
                workLimited |= data.Value<bool>("work_limited");
                keys.AddRange(items.Select(item => item.Value<string>("hierarchyKey")));
                cursor = data.Value<string>("next_cursor");
                if (cursor == null)
                {
                    Assert.AreEqual(129, data.Value<int>("total"));
                    Assert.IsTrue(data.Value<bool>("depth_limited"));
                }
                Assert.AreEqual(previews, EditorSceneManager.previewSceneCount);
                Assert.Less(++pages, 30);
            } while (cursor != null);
            Assert.IsTrue(workLimited);
            Assert.AreEqual(129, keys.Count);
            Assert.AreEqual(129, keys.Distinct().Count());
            Assert.AreEqual(1409, ("0" + string.Concat(Enumerable.Repeat("/" + int.MaxValue, 128))).Length);
            for (int i = 0; i < keys.Count; i++)
                Assert.AreEqual("0" + string.Concat(Enumerable.Repeat("/0", i)), keys[i]);
        }

        [Test]
        public void HierarchyPaging_OutputLimitedContinuationMakesProgressAndUnloads()
        {
            string path = CreatePagingPrefab(400, nameLength: 4096);
            string cursor = null;
            var keys = new List<string>();
            bool outputLimited = false;
            int previews = EditorSceneManager.previewSceneCount;
            int pages = 0;
            do
            {
                var response = ReadHierarchyPage(path, 500, cursor);
                Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                var data = (JObject)response["data"];
                Assert.LessOrEqual(System.Text.Encoding.UTF8.GetByteCount(response.ToString(Newtonsoft.Json.Formatting.None)), 262144);
                Assert.Greater(((JArray)data["items"]).Count, 0);
                outputLimited |= data.Value<bool>("output_limited");
                keys.AddRange(((JArray)data["items"]).Select(item => item.Value<string>("hierarchyKey")));
                cursor = data.Value<string>("next_cursor");
                Assert.AreEqual(previews, EditorSceneManager.previewSceneCount);
                Assert.Less(++pages, 10);
            } while (cursor != null);
            Assert.IsTrue(outputLimited);
            Assert.AreEqual(401, keys.Count);
            Assert.AreEqual(401, keys.Distinct().Count());
        }

        [Test]
        public void ModifyContents_ModifiesTransformWithoutOpeningStage()
        {
            string prefabPath = CreateTestPrefab("ModifyTest");

            try
            {
                StageUtility.GoToMainStage();
                Assert.IsNull(PrefabStageUtility.GetCurrentPrefabStage());

                var result = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["position"] = new JArray(1f, 2f, 3f),
                            ["rotation"] = new JArray(45f, 0f, 0f),
                            ["scale"] = new JArray(2f, 2f, 2f),
                        }
                    )
                );

                Assert.IsTrue(result.Value<bool>("success"));

                // Verify no stage was opened (headless editing)
                Assert.IsNull(PrefabStageUtility.GetCurrentPrefabStage());

                // Verify changes persisted
                GameObject reloaded = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                Assert.AreEqual(new Vector3(1f, 2f, 3f), reloaded.transform.localPosition);
                Assert.AreEqual(new Vector3(2f, 2f, 2f), reloaded.transform.localScale);
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
            }
        }

        [Test]
        public void ModifyContents_TargetsChildrenByNameAndPath()
        {
            string prefabPath = CreateNestedTestPrefab("TargetTest");

            try
            {
                // Target by name
                var nameResult = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["target"] = "Child1",
                            ["position"] = new JArray(10f, 10f, 10f),
                        }
                    )
                );
                Assert.IsTrue(nameResult.Value<bool>("success"));

                // Target by path
                var pathResult = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["target"] = "Child1/Grandchild",
                            ["scale"] = new JArray(3f, 3f, 3f),
                        }
                    )
                );
                Assert.IsTrue(pathResult.Value<bool>("success"));

                // Verify changes
                GameObject reloaded = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                Assert.AreEqual(new Vector3(10f, 10f, 10f), reloaded.transform.Find("Child1").localPosition);
                Assert.AreEqual(new Vector3(3f, 3f, 3f), reloaded.transform.Find("Child1/Grandchild").localScale);
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
            }
        }

        [TestCase("all")]
        [TestCase("position")]
        [TestCase("rotation")]
        [TestCase("scale")]
        [TestCase("none")]
        public void ModifyContents_ReparentAppliesExplicitLocalTransformsAfterParentChange(string fields)
        {
            string path = TempDirectory + "/Reparent.prefab";
            var root = new GameObject("Reparent");
            Vector3 expectedPosition;
            Quaternion expectedRotation;
            Vector3 expectedScale;
            try
            {
                var oldParent = new GameObject("OldParent").transform;
                oldParent.SetParent(root.transform, false);
                oldParent.localPosition = new Vector3(-3, 4, 5);
                oldParent.localEulerAngles = new Vector3(10, 30, 20);
                oldParent.localScale = new Vector3(2, 3, 4);
                var newParent = new GameObject("NewParent").transform;
                newParent.SetParent(root.transform, false);
                newParent.localPosition = new Vector3(10, -6, 7);
                newParent.localEulerAngles = new Vector3(25, 70, 15);
                newParent.localScale = new Vector3(3, 5, 2);
                var child = new GameObject("Child").transform;
                child.SetParent(oldParent, false);
                child.localPosition = new Vector3(2, 1, -3);
                child.localEulerAngles = new Vector3(20, 15, 35);
                child.localScale = new Vector3(1, 2, 4);
                Assert.IsNotNull(PrefabUtility.SaveAsPrefabAsset(root, path));

                // Omitted fields retain SetParent(worldPositionStays: true) behavior.
                child.SetParent(newParent, true);
                expectedPosition = fields == "all" || fields == "position" ? new Vector3(1, 2, 3) : child.localPosition;
                expectedRotation = fields == "all" || fields == "rotation" ? Quaternion.Euler(40, 50, 60) : child.localRotation;
                expectedScale = fields == "all" || fields == "scale" ? new Vector3(2, 4, 6) : child.localScale;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
            }

            var request = new JObject
            {
                ["action"] = "modify_contents",
                ["prefabPath"] = path,
                ["target"] = "OldParent/Child",
                ["parent"] = "NewParent",
            };
            if (fields == "all" || fields == "position")
                request["position"] = new JArray(1, 2, 3);
            if (fields == "all" || fields == "rotation")
                request["rotation"] = new JArray(40, 50, 60);
            if (fields == "all" || fields == "scale")
                request["scale"] = new JArray(2, 4, 6);
            var result = ToJObject(ManagePrefabs.HandleCommand(request));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var reloaded = PrefabUtility.LoadPrefabContents(path);
            try
            {
                Assert.IsNull(reloaded.transform.Find("OldParent/Child"));
                var child = reloaded.transform.Find("NewParent/Child");
                Assert.IsNotNull(child);
                Assert.Less(Vector3.Distance(expectedPosition, child.localPosition), 0.0001f);
                Assert.Less(Quaternion.Angle(expectedRotation, child.localRotation), 0.01f);
                Assert.Less(Vector3.Distance(expectedScale, child.localScale), 0.0001f);
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(reloaded);
            }
        }

        [Test]
        public void ModifyContents_AddsAndRemovesComponents()
        {
            string prefabPath = CreateTestPrefab("ComponentTest");
            // Cube primitive has BoxCollider by default

            try
            {
                // Add Rigidbody
                var addResult = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["componentsToAdd"] = new JArray("Rigidbody"),
                        }
                    )
                );
                Assert.IsTrue(addResult.Value<bool>("success"));

                // Remove BoxCollider
                var removeResult = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["componentsToRemove"] = new JArray("BoxCollider"),
                        }
                    )
                );
                Assert.IsTrue(removeResult.Value<bool>("success"));

                // Verify
                GameObject reloaded = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                Assert.IsNotNull(reloaded.GetComponent<Rigidbody>());
                Assert.IsNull(reloaded.GetComponent<BoxCollider>());
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
            }
        }

        [Test]
        public void ModifyContents_SetsPropertiesAndRenames()
        {
            string prefabPath = CreateNestedTestPrefab("PropertiesTest");

            try
            {
                var result = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["target"] = "Child1",
                            ["name"] = "RenamedChild",
                            ["tag"] = "MainCamera",
                            ["layer"] = "UI",
                            ["setActive"] = false,
                        }
                    )
                );

                Assert.IsTrue(result.Value<bool>("success"));

                GameObject reloaded = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                Transform renamed = reloaded.transform.Find("RenamedChild");
                Assert.IsNotNull(renamed);
                Assert.IsNull(reloaded.transform.Find("Child1")); // Old name gone
                Assert.AreEqual("MainCamera", renamed.gameObject.tag);
                Assert.AreEqual(LayerMask.NameToLayer("UI"), renamed.gameObject.layer);
                Assert.IsFalse(renamed.gameObject.activeSelf);
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
            }
        }

        [Test]
        public void ModifyContents_WorksOnComplexMultiComponentPrefab()
        {
            // Create a complex prefab: Vehicle with multiple children, each with multiple components
            string prefabPath = CreateComplexTestPrefab("Vehicle");

            try
            {
                // Modify root - add Rigidbody
                var rootResult = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["componentsToAdd"] = new JArray("Rigidbody"),
                        }
                    )
                );
                Assert.IsTrue(rootResult.Value<bool>("success"));

                // Modify child by name - reposition FrontWheel, add SphereCollider
                var wheelResult = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["target"] = "FrontWheel",
                            ["position"] = new JArray(0f, 0.5f, 2f),
                            ["componentsToAdd"] = new JArray("SphereCollider"),
                        }
                    )
                );
                Assert.IsTrue(wheelResult.Value<bool>("success"));

                // Modify nested child by path - scale Barrel inside Turret
                var barrelResult = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["target"] = "Turret/Barrel",
                            ["scale"] = new JArray(0.5f, 0.5f, 3f),
                            ["tag"] = "Player",
                        }
                    )
                );
                Assert.IsTrue(barrelResult.Value<bool>("success"));

                // Remove component from child
                var removeResult = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["target"] = "BackWheel",
                            ["componentsToRemove"] = new JArray("BoxCollider"),
                        }
                    )
                );
                Assert.IsTrue(removeResult.Value<bool>("success"));

                // Verify all changes persisted
                GameObject reloaded = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);

                // Root has Rigidbody
                Assert.IsNotNull(reloaded.GetComponent<Rigidbody>(), "Root should have Rigidbody");

                // FrontWheel repositioned and has SphereCollider
                Transform frontWheel = reloaded.transform.Find("FrontWheel");
                Assert.AreEqual(new Vector3(0f, 0.5f, 2f), frontWheel.localPosition);
                Assert.IsNotNull(frontWheel.GetComponent<SphereCollider>(), "FrontWheel should have SphereCollider");

                // Turret/Barrel scaled and tagged
                Transform barrel = reloaded.transform.Find("Turret/Barrel");
                Assert.AreEqual(new Vector3(0.5f, 0.5f, 3f), barrel.localScale);
                Assert.AreEqual("Player", barrel.gameObject.tag);

                // BackWheel BoxCollider removed
                Transform backWheel = reloaded.transform.Find("BackWheel");
                Assert.IsNull(backWheel.GetComponent<BoxCollider>(), "BackWheel BoxCollider should be removed");
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
            }
        }

        [Test]
        public void ModifyContents_ReparentsChildWithinPrefab()
        {
            string prefabPath = CreateNestedTestPrefab("ReparentTest");

            try
            {
                // Reparent Child2 under Child1
                var result = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["target"] = "Child2",
                            ["parent"] = "Child1",
                        }
                    )
                );

                Assert.IsTrue(result.Value<bool>("success"));

                // Verify Child2 is now under Child1
                GameObject reloaded = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                Assert.IsNull(reloaded.transform.Find("Child2"), "Child2 should no longer be direct child of root");
                Assert.IsNotNull(reloaded.transform.Find("Child1/Child2"), "Child2 should now be under Child1");
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
            }
        }

        [Test]
        public void ModifyContents_PreventsHierarchyLoops()
        {
            string prefabPath = CreateNestedTestPrefab("HierarchyLoopTest");

            try
            {
                // Attempt to parent Child1 under its own descendant (Grandchild)
                var result = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["target"] = "Child1",
                            ["parent"] = "Child1/Grandchild",
                        }
                    )
                );

                Assert.IsFalse(result.Value<bool>("success"));
                Assert.IsTrue(
                    result.Value<string>("error").Contains("hierarchy loop") || result.Value<string>("error").Contains("would create"),
                    "Error should mention hierarchy loop prevention"
                );
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
            }
        }

        [TestCase("", "Child1")]
        [TestCase(null, "Child1")]
        [TestCase("", "Child1/Grandchild")]
        public void ModifyContents_RejectsDetachingChildAndPreservesAsset(string parent, string target)
        {
            string prefabPath = CreateNestedTestPrefab("DetachChildTest");

            try
            {
                byte[] originalAsset = File.ReadAllBytes(prefabPath);
                var result = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["target"] = target,
                            ["name"] = "UnexpectedRename",
                            ["parent"] = parent == null ? JValue.CreateNull() : new JValue(parent),
                        }
                    )
                );

                Assert.IsFalse(result.Value<bool>("success"), $"Expected rejection but got: {result}");
                StringAssert.Contains("Cannot detach", result.Value<string>("error"));
                CollectionAssert.AreEqual(originalAsset, File.ReadAllBytes(prefabPath));

                GameObject reloaded = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                Assert.IsNotNull(reloaded.transform.Find("Child1/Grandchild"));
                Assert.IsNotNull(reloaded.transform.Find("Child2"));
                Assert.IsNull(reloaded.transform.Find("UnexpectedRename"));
                Assert.IsNull(PrefabStageUtility.GetCurrentPrefabStage());
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
            }
        }

        [Test]
        public void ModifyContents_ReparentsNestedChildToNamedPrefabRoot()
        {
            string prefabPath = CreateNestedTestPrefab("NamedRootReparentTest");

            try
            {
                var result = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["target"] = "Child1/Grandchild",
                            ["parent"] = "NamedRootReparentTest",
                        }
                    )
                );

                Assert.IsTrue(result.Value<bool>("success"), $"Expected success but got: {result}");
                GameObject reloaded = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                Assert.IsNotNull(reloaded.transform.Find("Grandchild"));
                Assert.IsNull(reloaded.transform.Find("Child1/Grandchild"));
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
            }
        }

        [Test]
        public void ModifyContents_CreateChild_AddsSingleChildWithPrimitive()
        {
            string prefabPath = CreateTestPrefab("CreateChildTest");

            try
            {
                var result = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["createChild"] = new JObject
                            {
                                ["name"] = "NewSphere",
                                ["primitive_type"] = "Sphere",
                                ["position"] = new JArray(1f, 2f, 3f),
                                ["scale"] = new JArray(0.5f, 0.5f, 0.5f),
                            },
                        }
                    )
                );

                Assert.IsTrue(result.Value<bool>("success"));

                GameObject reloaded = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                Transform child = reloaded.transform.Find("NewSphere");
                Assert.IsNotNull(child, "Child should exist");
                Assert.AreEqual(new Vector3(1f, 2f, 3f), child.localPosition);
                Assert.AreEqual(new Vector3(0.5f, 0.5f, 0.5f), child.localScale);
                Assert.IsNotNull(child.GetComponent<SphereCollider>(), "Sphere primitive should have SphereCollider");
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
            }
        }

        [Test]
        public void ModifyContents_CreateChild_AddsEmptyGameObject()
        {
            string prefabPath = CreateTestPrefab("EmptyChildTest");

            try
            {
                var result = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["createChild"] = new JObject { ["name"] = "EmptyChild", ["position"] = new JArray(0f, 5f, 0f) },
                        }
                    )
                );

                Assert.IsTrue(result.Value<bool>("success"));

                GameObject reloaded = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                Transform child = reloaded.transform.Find("EmptyChild");
                Assert.IsNotNull(child, "Empty child should exist");
                Assert.AreEqual(new Vector3(0f, 5f, 0f), child.localPosition);
                // Empty GO should only have Transform
                Assert.AreEqual(1, child.GetComponents<Component>().Length, "Empty child should only have Transform");
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
            }
        }

        [Test]
        public void ModifyContents_CreateChild_AddsMultipleChildrenFromArray()
        {
            string prefabPath = CreateTestPrefab("MultiChildTest");

            try
            {
                var result = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["createChild"] = new JArray
                            {
                                new JObject
                                {
                                    ["name"] = "Child1",
                                    ["primitive_type"] = "Cube",
                                    ["position"] = new JArray(1f, 0f, 0f),
                                },
                                new JObject
                                {
                                    ["name"] = "Child2",
                                    ["primitive_type"] = "Sphere",
                                    ["position"] = new JArray(-1f, 0f, 0f),
                                },
                                new JObject { ["name"] = "Child3", ["position"] = new JArray(0f, 1f, 0f) },
                            },
                        }
                    )
                );

                Assert.IsTrue(result.Value<bool>("success"));

                GameObject reloaded = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                Assert.IsNotNull(reloaded.transform.Find("Child1"), "Child1 should exist");
                Assert.IsNotNull(reloaded.transform.Find("Child2"), "Child2 should exist");
                Assert.IsNotNull(reloaded.transform.Find("Child3"), "Child3 should exist");
                Assert.IsNotNull(reloaded.transform.Find("Child1").GetComponent<BoxCollider>(), "Child1 should be Cube");
                Assert.IsNotNull(reloaded.transform.Find("Child2").GetComponent<SphereCollider>(), "Child2 should be Sphere");
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
            }
        }

        [Test]
        public void ModifyContents_CreateChild_SupportsNestedParenting()
        {
            string prefabPath = CreateNestedTestPrefab("NestedCreateChildTest");

            try
            {
                var result = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["createChild"] = new JObject
                            {
                                ["name"] = "NewGrandchild",
                                ["parent"] = "Child1",
                                ["primitive_type"] = "Capsule",
                            },
                        }
                    )
                );

                Assert.IsTrue(result.Value<bool>("success"));

                GameObject reloaded = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                Transform newChild = reloaded.transform.Find("Child1/NewGrandchild");
                Assert.IsNotNull(newChild, "NewGrandchild should be under Child1");
                Assert.IsNotNull(newChild.GetComponent<CapsuleCollider>(), "Should be Capsule primitive");
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
            }
        }

        [Test]
        public void ModifyContents_CreateChild_ReturnsErrorForInvalidInput()
        {
            string prefabPath = CreateTestPrefab("InvalidChildTest");

            try
            {
                // Missing required 'name' field
                var missingName = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["createChild"] = new JObject { ["primitive_type"] = "Cube" },
                        }
                    )
                );
                Assert.IsFalse(missingName.Value<bool>("success"));
                Assert.IsTrue(missingName.Value<string>("error").Contains("name"));

                // Invalid parent
                var invalidParent = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["createChild"] = new JObject { ["name"] = "TestChild", ["parent"] = "NonexistentParent" },
                        }
                    )
                );
                Assert.IsFalse(invalidParent.Value<bool>("success"));
                Assert.IsTrue(invalidParent.Value<string>("error").Contains("not found"));

                // Invalid primitive type
                var invalidPrimitive = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["createChild"] = new JObject { ["name"] = "TestChild", ["primitive_type"] = "InvalidType" },
                        }
                    )
                );
                Assert.IsFalse(invalidPrimitive.Value<bool>("success"));
                Assert.IsTrue(invalidPrimitive.Value<string>("error").Contains("Invalid primitive type"));
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
            }
        }

        #endregion

        #region Delete Child Tests

        [Test]
        public void ModifyContents_DeleteChild_DeletesSingleChild()
        {
            string prefabPath = CreateNestedTestPrefab("DeleteSingleChild");

            try
            {
                var result = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["deleteChild"] = "Child1",
                        }
                    )
                );

                Assert.IsTrue(result.Value<bool>("success"), $"Expected success but got: {result}");

                GameObject reloaded = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                Assert.IsNull(reloaded.transform.Find("Child1"), "Child1 should be deleted");
                Assert.IsNotNull(reloaded.transform.Find("Child2"), "Child2 should still exist");
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
            }
        }

        [Test]
        public void ModifyContents_DeleteChild_DeletesNestedChild()
        {
            string prefabPath = CreateNestedTestPrefab("DeleteNestedChild");

            try
            {
                var result = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["target"] = "Child1",
                            ["deleteChild"] = "Grandchild",
                        }
                    )
                );

                Assert.IsTrue(result.Value<bool>("success"), $"Expected success but got: {result}");

                GameObject reloaded = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                Assert.IsNull(reloaded.transform.Find("Child1/Grandchild"), "Grandchild should be deleted");
                Assert.IsNotNull(reloaded.transform.Find("Child1"), "Child1 should still exist");
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
            }
        }

        [Test]
        public void ModifyContents_DeleteChild_DeletesMultipleChildrenFromArray()
        {
            string prefabPath = CreateNestedTestPrefab("DeleteMultipleChildren");

            try
            {
                var result = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["deleteChild"] = new JArray { "Child1", "Child2" },
                        }
                    )
                );

                Assert.IsTrue(result.Value<bool>("success"), $"Expected success but got: {result}");

                GameObject reloaded = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                Assert.IsNull(reloaded.transform.Find("Child1"), "Child1 should be deleted");
                Assert.IsNull(reloaded.transform.Find("Child2"), "Child2 should be deleted");
                // Only the root should remain
                Assert.AreEqual(0, reloaded.transform.childCount, "Root should have no children");
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
            }
        }

        [Test]
        public void ModifyContents_DeleteChild_ReturnsErrorForNonexistentChild()
        {
            string prefabPath = CreateNestedTestPrefab("DeleteNonexistentChild");

            try
            {
                var result = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["deleteChild"] = "DeleteNonexistentChild", // This also tests whether it searches itself
                        }
                    )
                );

                Assert.IsFalse(result.Value<bool>("success"));
                Assert.IsTrue(result.Value<string>("error").Contains("not found"), $"Expected 'not found' error but got: {result.Value<string>("error")}");
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
            }
        }

        #endregion

        #region Component Properties Tests

        [Test]
        public void ModifyContents_ComponentProperties_SetsSimpleProperties()
        {
            string prefabPath = CreatePrefabWithComponents("CompPropSimple", typeof(Rigidbody));

            try
            {
                var result = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["componentProperties"] = new JObject
                            {
                                ["Rigidbody"] = new JObject { ["mass"] = 42f, ["useGravity"] = false },
                            },
                        }
                    )
                );

                Assert.IsTrue(result.Value<bool>("success"), $"Expected success but got: {result}");
                Assert.IsTrue(result["data"].Value<bool>("modified"));

                // Verify changes persisted
                GameObject reloaded = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                var rb = reloaded.GetComponent<Rigidbody>();
                Assert.IsNotNull(rb);
                Assert.AreEqual(42f, rb.mass, 0.01f);
                Assert.IsFalse(rb.useGravity);
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
            }
        }

        [Test]
        public void ModifyContents_ComponentProperties_SetsMultipleComponents()
        {
            string prefabPath = CreatePrefabWithComponents("CompPropMulti", typeof(Rigidbody), typeof(Light));

            try
            {
                var result = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["componentProperties"] = new JObject
                            {
                                ["Rigidbody"] = new JObject { ["mass"] = 10f },
                                ["Light"] = new JObject { ["intensity"] = 3.5f },
                            },
                        }
                    )
                );

                Assert.IsTrue(result.Value<bool>("success"), $"Expected success but got: {result}");

                GameObject reloaded = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                Assert.AreEqual(10f, reloaded.GetComponent<Rigidbody>().mass, 0.01f);
                Assert.AreEqual(3.5f, reloaded.GetComponent<Light>().intensity, 0.01f);
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
            }
        }

        [Test]
        public void ModifyContents_ComponentProperties_SetsOnChildTarget()
        {
            // Create a prefab with a child that has a Rigidbody
            EnsureFolder(TempDirectory);
            GameObject root = new GameObject("ChildTargetTest");
            GameObject child = new GameObject("Child1") { transform = { parent = root.transform } };
            child.AddComponent<Rigidbody>();

            string prefabPath = Path.Combine(TempDirectory, "ChildTargetTest.prefab").Replace('\\', '/');
            PrefabUtility.SaveAsPrefabAsset(root, prefabPath, out bool success);
            UnityEngine.Object.DestroyImmediate(root);
            AssetDatabase.Refresh();
            Assert.IsTrue(success);

            try
            {
                var result = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["target"] = "Child1",
                            ["componentProperties"] = new JObject
                            {
                                ["Rigidbody"] = new JObject { ["mass"] = 99f, ["drag"] = 2.5f },
                            },
                        }
                    )
                );

                Assert.IsTrue(result.Value<bool>("success"), $"Expected success but got: {result}");

                GameObject reloaded = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                var childRb = reloaded.transform.Find("Child1").GetComponent<Rigidbody>();
                Assert.AreEqual(99f, childRb.mass, 0.01f);
#if UNITY_6000_0_OR_NEWER
                Assert.AreEqual(2.5f, childRb.linearDamping, 0.01f);
#else
                Assert.AreEqual(2.5f, childRb.drag, 0.01f);
#endif
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
            }
        }

        [Test]
        public void ModifyContents_ComponentProperties_ReturnsErrorForMissingComponent()
        {
            string prefabPath = CreateTestPrefab("CompPropMissing");

            try
            {
                var result = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["componentProperties"] = new JObject { ["Rigidbody"] = new JObject { ["mass"] = 5f } },
                        }
                    )
                );

                Assert.IsFalse(result.Value<bool>("success"));
                Assert.IsTrue(result.Value<string>("error").Contains("not found"), $"Expected 'not found' error but got: {result.Value<string>("error")}");
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
            }
        }

        [Test]
        public void ModifyContents_ComponentProperties_ReturnsErrorForInvalidType()
        {
            string prefabPath = CreateTestPrefab("CompPropInvalidType");

            try
            {
                var result = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["componentProperties"] = new JObject { ["NonexistentComponent"] = new JObject { ["foo"] = "bar" } },
                        }
                    )
                );

                Assert.IsFalse(result.Value<bool>("success"));
                Assert.IsTrue(result.Value<string>("error").Contains("not found"), $"Expected 'not found' error but got: {result.Value<string>("error")}");
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
            }
        }

        [Test]
        public void ModifyContents_ComponentProperties_CombinesWithOtherModifications()
        {
            string prefabPath = CreatePrefabWithComponents("CompPropCombined", typeof(Rigidbody));

            try
            {
                var result = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["position"] = new JArray(5f, 10f, 15f),
                            ["componentProperties"] = new JObject { ["Rigidbody"] = new JObject { ["mass"] = 25f } },
                        }
                    )
                );

                Assert.IsTrue(result.Value<bool>("success"), $"Expected success but got: {result}");

                GameObject reloaded = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                Assert.AreEqual(new Vector3(5f, 10f, 15f), reloaded.transform.localPosition);
                Assert.AreEqual(25f, reloaded.GetComponent<Rigidbody>().mass, 0.01f);
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
            }
        }

        #endregion

        #region Error Handling

        [Test]
        public void HandleCommand_ValidatesParameters()
        {
            // Null params
            var nullResult = ToJObject(ManagePrefabs.HandleCommand(null));
            Assert.IsFalse(nullResult.Value<bool>("success"));
            Assert.IsTrue(nullResult.Value<string>("error").Contains("null"));

            // Missing action
            var missingAction = ToJObject(ManagePrefabs.HandleCommand(new JObject()));
            Assert.IsFalse(missingAction.Value<bool>("success"));
            Assert.IsTrue(missingAction.Value<string>("error").Contains("Action parameter is required"));

            // Unknown action
            var unknownAction = ToJObject(ManagePrefabs.HandleCommand(new JObject { ["action"] = "invalid" }));
            Assert.IsFalse(unknownAction.Value<bool>("success"));
            Assert.IsTrue(unknownAction.Value<string>("error").Contains("Unknown action"));

            // Path traversal
            GameObject testObj = new GameObject("Test");
            var traversal = ToJObject(
                ManagePrefabs.HandleCommand(
                    new JObject
                    {
                        ["action"] = "create_from_gameobject",
                        ["target"] = "Test",
                        ["prefabPath"] = "../../etc/passwd",
                    }
                )
            );
            Assert.IsFalse(traversal.Value<bool>("success"));
            Assert.IsTrue(traversal.Value<string>("error").Contains("path traversal") || traversal.Value<string>("error").Contains("Invalid"));
            UnityEngine.Object.DestroyImmediate(testObj, true);
        }

        [TestCase("Assets/../Outside.prefab")]
        [TestCase("/Outside.prefab")]
        [TestCase("Packages/Outside.prefab")]
        [TestCase("Assets/Invalid?.prefab")]
        public void CreateFromGameObject_RejectsUnsafePathsBeforeUnlinking(string outputPath)
        {
            string sourcePath = CreateTestPrefab("ValidationSource");
            byte[] savedSource = File.ReadAllBytes(sourcePath);
            var source = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(sourcePath));
            try
            {
                var result = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "create_from_gameobject",
                            ["target"] = source.GetInstanceIDCompat(),
                            ["prefabPath"] = outputPath,
                            ["unlinkIfInstance"] = true,
                        }
                    )
                );
                Assert.IsFalse(result.Value<bool>("success"));
                Assert.IsNotEmpty(result.Value<string>("error"));
                Assert.AreEqual(PrefabInstanceStatus.Connected, PrefabUtility.GetPrefabInstanceStatus(source));
                Assert.AreEqual(sourcePath, PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(source));
                CollectionAssert.AreEqual(savedSource, File.ReadAllBytes(sourcePath));
                LogAssert.NoUnexpectedReceived();
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(source);
            }
        }

        [Test]
        public void ModifyContents_ReturnsErrorsForInvalidInputs()
        {
            string prefabPath = CreateTestPrefab("ErrorTest");

            try
            {
                // Invalid target
                var invalidTarget = ToJObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify_contents",
                            ["prefabPath"] = prefabPath,
                            ["target"] = "NonexistentChild",
                        }
                    )
                );
                Assert.IsFalse(invalidTarget.Value<bool>("success"));
                Assert.IsTrue(invalidTarget.Value<string>("error").Contains("not found"));

                // Invalid path
                const string missingPath = TempDirectory + "/Nonexistent.prefab";
                var invalidPath = ToJObject(ManagePrefabs.HandleCommand(new JObject { ["action"] = "modify_contents", ["prefabPath"] = missingPath }));
                Assert.IsFalse(invalidPath.Value<bool>("success"));
                StringAssert.Contains(missingPath, invalidPath.Value<string>("error"));
                LogAssert.NoUnexpectedReceived();
            }
            finally
            {
                SafeDeleteAsset(prefabPath);
            }
        }

        #endregion

        #region Test Helpers

        private static string CreateTestPrefab(string name)
        {
            EnsureFolder(TempDirectory);
            GameObject temp = GameObject.CreatePrimitive(PrimitiveType.Cube);
            temp.name = name;

            string path = Path.Combine(TempDirectory, name + ".prefab").Replace('\\', '/');
            PrefabUtility.SaveAsPrefabAsset(temp, path, out bool success);
            UnityEngine.Object.DestroyImmediate(temp);
            AssetDatabase.Refresh();

            if (!success)
                throw new Exception($"Failed to create test prefab at {path}");
            return path;
        }

        private static string CreateNestedTestPrefab(string name)
        {
            EnsureFolder(TempDirectory);
            GameObject root = new GameObject(name);
            GameObject child1 = new GameObject("Child1") { transform = { parent = root.transform } };
            GameObject child2 = new GameObject("Child2") { transform = { parent = root.transform } };
            GameObject grandchild = new GameObject("Grandchild") { transform = { parent = child1.transform } };

            string path = Path.Combine(TempDirectory, name + ".prefab").Replace('\\', '/');
            PrefabUtility.SaveAsPrefabAsset(root, path, out bool success);
            UnityEngine.Object.DestroyImmediate(root);
            AssetDatabase.Refresh();

            if (!success)
                throw new Exception($"Failed to create nested test prefab at {path}");
            return path;
        }

        private static string CreatePrefabWithComponents(string name, params Type[] componentTypes)
        {
            EnsureFolder(TempDirectory);
            GameObject temp = new GameObject(name);
            foreach (var t in componentTypes)
            {
                temp.AddComponent(t);
            }

            string path = Path.Combine(TempDirectory, name + ".prefab").Replace('\\', '/');
            PrefabUtility.SaveAsPrefabAsset(temp, path, out bool success);
            UnityEngine.Object.DestroyImmediate(temp);
            AssetDatabase.Refresh();

            if (!success)
                throw new Exception($"Failed to create test prefab at {path}");
            return path;
        }

        private static string CreateComplexTestPrefab(string name)
        {
            // Creates: Vehicle (root with BoxCollider)
            //   - FrontWheel (Cube with MeshRenderer, BoxCollider)
            //   - BackWheel (Cube with MeshRenderer, BoxCollider)
            //   - Turret (empty)
            //       - Barrel (Cylinder with MeshRenderer, CapsuleCollider)
            EnsureFolder(TempDirectory);

            GameObject root = new GameObject(name);
            root.AddComponent<BoxCollider>();

            GameObject frontWheel = GameObject.CreatePrimitive(PrimitiveType.Cube);
            frontWheel.name = "FrontWheel";
            frontWheel.transform.parent = root.transform;
            frontWheel.transform.localPosition = new Vector3(0, 0.5f, 1f);

            GameObject backWheel = GameObject.CreatePrimitive(PrimitiveType.Cube);
            backWheel.name = "BackWheel";
            backWheel.transform.parent = root.transform;
            backWheel.transform.localPosition = new Vector3(0, 0.5f, -1f);

            GameObject turret = new GameObject("Turret");
            turret.transform.parent = root.transform;
            turret.transform.localPosition = new Vector3(0, 1f, 0);

            GameObject barrel = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            barrel.name = "Barrel";
            barrel.transform.parent = turret.transform;
            barrel.transform.localPosition = new Vector3(0, 0, 1f);

            string path = Path.Combine(TempDirectory, name + ".prefab").Replace('\\', '/');
            PrefabUtility.SaveAsPrefabAsset(root, path, out bool success);
            UnityEngine.Object.DestroyImmediate(root);
            AssetDatabase.Refresh();

            if (!success)
                throw new Exception($"Failed to create complex test prefab at {path}");
            return path;
        }

        #endregion
    }
}

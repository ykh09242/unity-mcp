using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Editor.Tools.Prefabs;
using MCPForUnity.Runtime.Helpers;
using MCPForUnity.Runtime.PlayScenarios;
using MCPForUnityTests.Editor.Helpers;
using MCPForUnityTests.Editor.Tools.Fixtures;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace MCPForUnityTests.Editor.Tools
{
    [Parallelizable(ParallelScope.None)]
    public class PrefabLifecycleIntegrityTests
    {
        private readonly List<GameObject> ownedObjects = new List<GameObject>();
        private string assetRoot;
        private string folderGuid;
        private Scene ownedScene;
        private Object[] originalSelection;
        private Object originalActiveSelection;
        private bool capturedState;
        private readonly PrefabTestSceneFixture testScene = new PrefabTestSceneFixture();

        [OneTimeSetUp]
        public void PrepareRunnerBootstrap() => testScene.PrepareRunnerBootstrap();

        [OneTimeTearDown]
        public void RestoreRunnerBootstrap() => testScene.RestoreRunnerBootstrap();

        [SetUp]
        public void SetUp()
        {
            ownedScene = default;
            assetRoot = null;
            folderGuid = null;
            originalSelection = null;
            originalActiveSelection = null;
            capturedState = false;
            ownedObjects.Clear();
            originalSelection = Selection.objects;
            originalActiveSelection = Selection.activeObject;
            capturedState = true;
            string suffix = Guid.NewGuid().ToString("N");
            ownedScene = testScene.Create("McpPrefabLifecycleIntegrity_", suffix);
            assetRoot = "Assets/__McpPrefabLifecycleIntegrity_" + suffix;
            Assert.IsFalse(AssetDatabase.IsValidFolder(assetRoot));
            Assert.IsNull(AssetDatabase.LoadMainAssetAtPath(assetRoot));
            Assert.IsEmpty(AssetDatabase.AssetPathToGUID(assetRoot, AssetPathToGUIDOptions.OnlyExistingAssets));
            folderGuid = AssetDatabase.CreateFolder("Assets", "__McpPrefabLifecycleIntegrity_" + suffix);
            Assert.IsNotEmpty(folderGuid);
            Assert.AreEqual(folderGuid, AssetDatabase.AssetPathToGUID(assetRoot));
        }

        [TearDown]
        public void TearDown()
        {
            if (!capturedState)
                return;
            try
            {
                var stage = PrefabStageUtility.GetCurrentPrefabStage();
                if (stage != null && OwnsPath(stage.assetPath))
                {
                    // Discard only this fixture's temporary stage edits; never open a save/discard dialog.
                    Assert.AreEqual(folderGuid, AssetDatabase.AssetPathToGUID(assetRoot));
                    stage.ClearDirtiness();
                    StageUtility.GoToMainStage();
                    Assert.IsNull(PrefabStageUtility.GetCurrentPrefabStage());
                }
                foreach (GameObject go in ownedObjects)
                {
                    if (go == null || EditorUtility.IsPersistent(go))
                        continue;
                    Undo.ClearUndo(go);
                    Undo.ClearUndo(go.transform);
                    Object.DestroyImmediate(go);
                }
                ownedObjects.Clear();
                if (!string.IsNullOrEmpty(folderGuid))
                {
                    Assert.AreEqual(folderGuid, AssetDatabase.AssetPathToGUID(assetRoot));
                    Assert.IsFalse(PrefabStageUtility.GetCurrentPrefabStage() != null && OwnsPath(PrefabStageUtility.GetCurrentPrefabStage().assetPath));
                    Assert.IsTrue(AssetDatabase.DeleteAsset(assetRoot));
                }
            }
            finally
            {
                try
                {
                    testScene.Close();
                }
                finally
                {
                    Selection.objects = originalSelection ?? Array.Empty<Object>();
                    Selection.activeObject = originalActiveSelection;
                    capturedState = false;
                }
            }
        }

        private bool OwnsPath(string path)
        {
            return !string.IsNullOrEmpty(assetRoot) && path != null && path.StartsWith(assetRoot + "/", StringComparison.Ordinal);
        }

        private GameObject Source()
        {
            var go = new GameObject("PrefabLifecycle_" + Guid.NewGuid().ToString("N"));
            ownedObjects.Add(go);
            SceneManager.MoveGameObjectToScene(go, ownedScene);
            Assert.AreEqual(ownedScene, go.scene);
            Assert.AreEqual(ownedScene, SceneManager.GetActiveScene());
            return go;
        }

        [TestCase("")]
        [TestCase("   ")]
        public void EmptyModificationTargetCannotEditRoot(string target)
        {
            var root = Source();
            string path = PathFor("EmptyTarget");
            Assert.IsNotNull(PrefabUtility.SaveAsPrefabAsset(root, path));
            byte[] bytes = File.ReadAllBytes(path);
            Failure(
                Send(
                    "modify_contents",
                    new JObject
                    {
                        ["prefabPath"] = path,
                        ["target"] = target,
                        ["position"] = new JArray(9, 8, 7),
                    }
                )
            );
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
        }

        [TestCase(false, "Transform")]
        [TestCase(true, "Transform")]
        [TestCase(false, "BoxCollider")]
        [TestCase(true, "BoxCollider")]
        [TestCase(false, "Collider")]
        [TestCase(true, "Collider")]
        public void RejectedComponentRemoval_PreservesPrefabBytesAndGuid(bool child, string component)
        {
            GameObject root = Source();
            GameObject target = root;
            if (child)
            {
                target = new GameObject("Child");
                target.transform.SetParent(root.transform, false);
            }
            target.AddComponent<SafeEditRequiredComponent>();
            string path = PathFor("RemovalGuard");
            Assert.IsNotNull(PrefabUtility.SaveAsPrefabAsset(root, path));
            byte[] bytes = File.ReadAllBytes(path);
            string guid = AssetDatabase.AssetPathToGUID(path);
            var response = Send(
                "modify_contents",
                new JObject
                {
                    ["prefabPath"] = path,
                    ["target"] = child ? "Child" : null,
                    ["position"] = new JArray(9, 8, 7),
                    ["componentsToRemove"] = new JArray(component),
                }
            );
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));
            Assert.IsNotNull(target.GetComponent(component));
            Assert.AreEqual(Vector3.zero, target.transform.localPosition);
        }

        [TestCase(false, "BoxCollider", "ambiguous")]
        [TestCase(true, "Collider", "ambiguous")]
        [TestCase(false, "BoxCollider[2]", "out of range")]
        [TestCase(true, "BoxCollider[-1]", "Invalid component selector")]
        public void RejectedDuplicateComponentEditsPreserveCombinedChanges(bool remove, string selector, string expected)
        {
            var source = Source();
            source.AddComponent<BoxCollider>();
            source.AddComponent<BoxCollider>();
            string path = Seed(source, "DuplicateSelectors");
            byte[] before = Bytes(path);
            string guid = AssetDatabase.AssetPathToGUID(path);
            var request = new JObject { ["prefabPath"] = path, ["tag"] = "Player" };
            if (remove)
                request["componentsToRemove"] = new JArray(selector);
            else
                request["componentProperties"] = new JObject { [selector] = new JObject { ["isTrigger"] = true } };
            JObject result = Send("modify_contents", request);
            Failure(result);
            StringAssert.Contains(expected, result.Value<string>("error"));
            CollectionAssert.AreEqual(before, Bytes(path));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));
        }

        [Test]
        public void GenericPrefabModifyRejectsAmbiguityAndPersistsOnlyTheIndexedCollider()
        {
            var source = Source();
            source.AddComponent<BoxCollider>();
            source.AddComponent<BoxCollider>();
            string path = Seed(source, "GenericIndexedWrite");
            byte[] before = Bytes(path);
            var first = new JObject { ["isTrigger"] = true };
            var properties = new JObject
            {
                ["BoxCollider[0]"] = first,
                ["BoxCollider"] = new JObject { ["isTrigger"] = true },
            };
            var request = new JObject
            {
                ["action"] = "modify",
                ["path"] = path,
                ["properties"] = properties,
            };
            LogAssert.Expect(LogType.Error, new Regex("\\[ManageAsset\\] Action 'modify' failed.*ambiguous", RegexOptions.Singleline));
            var rejected = JObject.FromObject(ManageAsset.HandleCommand(request));
            Failure(rejected);
            StringAssert.Contains("BoxCollider[index]", (string)rejected["error"]);
            CollectionAssert.AreEqual(before, Bytes(path));
            var loaded = AssetDatabase.LoadAssetAtPath<GameObject>(path).GetComponents<BoxCollider>();
            Assert.AreEqual(2, loaded.Length);
            Assert.IsFalse(loaded[0].isTrigger);
            Assert.IsFalse(loaded[1].isTrigger);

            request["properties"] = new JObject { ["Collider[1]"] = new JObject { ["isTrigger"] = true } };
            Success(JObject.FromObject(ManageAsset.HandleCommand(request)));
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
            var contents = PrefabUtility.LoadPrefabContents(path);
            try
            {
                var colliders = contents.GetComponents<BoxCollider>();
                Assert.AreEqual(2, colliders.Length);
                Assert.IsFalse(colliders[0].isTrigger);
                Assert.IsTrue(colliders[1].isTrigger);
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(contents);
            }
        }

        [Test]
        public void IndexedPropertyPreviewAndWriteSelectOnlySecondCollider()
        {
            var source = Source();
            source.AddComponent<BoxCollider>();
            source.AddComponent<BoxCollider>();
            string path = Seed(source, "IndexedWrite");
            byte[] before = Bytes(path);
            var request = new JObject
            {
                ["prefabPath"] = path,
                ["previewOnly"] = true,
                ["previewScope"] = "components",
                ["componentProperties"] = new JObject { ["BoxCollider[1]"] = new JObject { ["isTrigger"] = true } },
            };
            var preview = Send("modify_contents", request);
            Success(preview);
            StringAssert.Contains("BoxCollider[1]", preview["data"]["preview"]["changes"].ToString());
            CollectionAssert.AreEqual(before, Bytes(path));
            request.Remove("previewOnly");
            request.Remove("previewScope");
            var saved = Send("modify_contents", request);
            Success(saved);
            JArray observed = (JArray)saved["data"]["verification"]["observed_values"];
            Assert.AreEqual(true, (bool)observed[2]["observed_values"][0]["matches_requested"], observed.ToString());
            var contents = PrefabUtility.LoadPrefabContents(path);
            try
            {
                var colliders = contents.GetComponents<BoxCollider>();
                Assert.AreEqual(2, colliders.Length);
                Assert.IsFalse(colliders[0].isTrigger);
                Assert.IsTrue(colliders[1].isTrigger);
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(contents);
            }
        }

        [Test]
        public void IndexedRemovalKeepsOriginalOccurrencesAcrossMultipleRemovals()
        {
            var source = Source();
            source.AddComponent<BoxCollider>().size = Vector3.one;
            source.AddComponent<BoxCollider>().size = Vector3.one * 2;
            source.AddComponent<BoxCollider>().size = Vector3.one * 3;
            string path = Seed(source, "IndexedRemoval");
            Success(
                Send(
                    "modify_contents",
                    new JObject
                    {
                        ["prefabPath"] = path,
                        ["componentsToRemove"] = new JArray("BoxCollider[0]", "Collider[2]"),
                        ["componentProperties"] = new JObject { ["BoxCollider[0]"] = new JObject { ["isTrigger"] = true } },
                    }
                )
            );
            var contents = PrefabUtility.LoadPrefabContents(path);
            try
            {
                var colliders = contents.GetComponents<BoxCollider>();
                Assert.AreEqual(1, colliders.Length);
                Assert.AreEqual(Vector3.one * 2, colliders[0].size);
                Assert.IsTrue(colliders[0].isTrigger);
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(contents);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void DuplicateDisallowedComponent_PreservesPrefabBytesAndGuid(bool createChild)
        {
            GameObject root = Source();
            string path = PathFor("DuplicateGuard");
            Assert.IsNotNull(PrefabUtility.SaveAsPrefabAsset(root, path));
            byte[] bytes = File.ReadAllBytes(path);
            string guid = AssetDatabase.AssetPathToGUID(path);
            var request = new JObject { ["prefabPath"] = path, ["position"] = new JArray(9, 8, 7) };
            var additions = new JArray("MCPForUnityTests.Editor.Tools.LifecycleSingleComponent", "MCPForUnityTests.Editor.Tools.LifecycleSingleComponent");
            if (createChild)
                request["create_child"] = new JObject { ["name"] = "Child", ["components_to_add"] = additions };
            else
                request["componentsToAdd"] = additions;
            var response = Send("modify_contents", request);
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ColliderReplacementPreservesDependenciesAndPhysicsCompatibility(bool required)
        {
            var source = Source();
            if (required)
            {
                source.AddComponent<SafeEditRequiredComponent>();
                source.GetComponent<BoxCollider>().size = Vector3.one * 4;
            }
            else
                source.AddComponent<BoxCollider2D>();
            string path = Seed(source, "ColliderReplacement");
            var request = new JObject
            {
                ["prefabPath"] = path,
                ["componentsToRemove"] = new JArray(required ? "BoxCollider" : "BoxCollider2D"),
                ["componentsToAdd"] = new JArray(
                    new JObject
                    {
                        ["typeName"] = "BoxCollider",
                        ["properties"] = new JObject { ["isTrigger"] = true },
                    }
                ),
                ["previewOnly"] = true,
            };
            byte[] before = Bytes(path);
            var preview = Send("modify_contents", request);
            Success(preview);
            Assert.IsFalse((bool)preview["data"]["saved"]);
            CollectionAssert.AreEqual(before, Bytes(path));
            request.Remove("previewOnly");
            Success(Send("modify_contents", request));
            var contents = PrefabUtility.LoadPrefabContents(path);
            try
            {
                if (required)
                    Assert.IsNotNull(contents.GetComponent<SafeEditRequiredComponent>());
                Assert.IsNull(contents.GetComponent<BoxCollider2D>());
                var colliders = contents.GetComponents<BoxCollider>();
                Assert.AreEqual(1, colliders.Length);
                Assert.IsTrue(colliders[0].isTrigger);
                Assert.AreEqual(Vector3.one, colliders[0].size);
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(contents);
            }
        }

        [Test]
        public void SingletonComponentReplacementPreviewsAndPersistsNewInstanceSettings()
        {
            var source = Source();
            var original = source.AddComponent<PlayScenarioTarget>();
            original.TargetId = "original";
            original.enabled = false;
            string path = Seed(source, "SingletonReplacement");
            string type = typeof(PlayScenarioTarget).FullName;
            var properties = new JObject { ["TargetId"] = "replacement" };
            var request = new JObject
            {
                ["prefabPath"] = path,
                ["componentsToRemove"] = new JArray(type),
                ["componentsToAdd"] = new JArray(new JObject { ["typeName"] = type, ["properties"] = properties }),
                ["previewOnly"] = true,
            };
            byte[] before = Bytes(path);
            var preview = Send("modify_contents", request);
            Success(preview);
            Assert.IsFalse((bool)preview["data"]["saved"]);
            CollectionAssert.AreEqual(before, Bytes(path));
            request.Remove("previewOnly");
            properties["unknownReplacementField"] = 1;
            Failure(Send("modify_contents", request));
            CollectionAssert.AreEqual(before, Bytes(path));
            Assert.AreEqual("original", AssetDatabase.LoadAssetAtPath<GameObject>(path).GetComponent<PlayScenarioTarget>().TargetId);
            properties.Remove("unknownReplacementField");
            Success(Send("modify_contents", request));
            var contents = PrefabUtility.LoadPrefabContents(path);
            try
            {
                var components = contents.GetComponents<PlayScenarioTarget>();
                Assert.AreEqual(1, components.Length);
                Assert.AreEqual("replacement", components[0].TargetId);
                Assert.IsTrue(components[0].enabled);
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(contents);
            }
        }

        [TestCase("{components_to_ad:['Light']}", "components_to_ad")]
        [TestCase("{components_to_add:[{typeName:'Rigidbody',mass:3}]}", "mass")]
        [TestCase("{componentsToAdd:[{type_name:'Light',typeName:'Rigidbody'}]}", "type_name")]
        public void InvalidSecondChildPreservesPrefabBeforeValidAliasReload(string invalidChild, string key)
        {
            string path = PathFor("ChildAliases");
            Assert.IsNotNull(PrefabUtility.SaveAsPrefabAsset(Source(), path));
            var before = File.ReadAllBytes(path);
            string guid = AssetDatabase.AssetPathToGUID(path);
            var child = JObject.Parse(invalidChild);
            child["name"] = "Second";
            var request = new JObject { ["prefabPath"] = path, ["create_child"] = new JArray(new JObject { ["name"] = "First" }, child) };
            foreach (bool preview in new[] { true, false })
            {
                request["previewOnly"] = preview;
                var response = Send("modify_contents", request);
                Failure(response);
                StringAssert.Contains(key, response.Value<string>("error"));
                CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
                Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));
            }
            request["create_child"][1] = JObject.Parse("{name:'Second',components_to_add:[{type_name:'Light',typeName:'Light',properties:{intensity:3}}]}");
            Success(Send("modify_contents", request));
            var contents = PrefabUtility.LoadPrefabContents(path);
            try
            {
                Assert.IsNotNull(contents.transform.Find("First"));
                var lights = contents.transform.Find("Second").GetComponents<Light>();
                Assert.AreEqual(1, lights.Length);
                Assert.AreEqual(3f, lights[0].intensity);
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(contents);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void AddedComponentProperties_PersistOnExactInstances(bool createChild)
        {
            string path = PathFor("AddedProperties");
            Assert.IsNotNull(PrefabUtility.SaveAsPrefabAsset(Source(), path));
            string referencedPath = PathFor("Reference");
            GameObject referenced = PrefabUtility.SaveAsPrefabAsset(Source(), referencedPath);
            Assert.IsNotNull(referenced);
            string probeType = typeof(PrefabPreviewLifecycleProbe).FullName;
            var additions = new JArray(
                new JObject
                {
                    ["typeName"] = "Light",
                    ["properties"] = new JObject { ["intensity"] = 3.25f },
                },
                probeType,
                new JObject
                {
                    ["typeName"] = probeType,
                    ["properties"] = new JObject
                    {
                        ["Reference"] = new JObject { ["guid"] = AssetDatabase.AssetPathToGUID(referencedPath), ["component"] = "Transform" },
                    },
                }
            );
            Success(Send("modify_contents", AdditionRequest(path, additions, createChild)));

            GameObject contents = PrefabUtility.LoadPrefabContents(path);
            try
            {
                GameObject target = createChild ? contents.transform.Find("Child").gameObject : contents;
                Assert.AreEqual(3.25f, target.GetComponent<Light>().intensity, 0.001f);
                var probes = target.GetComponents<PrefabPreviewLifecycleProbe>();
                Assert.AreEqual(2, probes.Length);
                Assert.IsNull(probes[0].Reference);
                Assert.AreEqual(referenced.transform, probes[1].Reference);
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(contents);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void AddedComponentSetterFailure_DiscardsDraft(bool createChild)
        {
            string path = PathFor("SetterFailure");
            Assert.IsNotNull(PrefabUtility.SaveAsPrefabAsset(Source(), path));
            byte[] before = Bytes(path);
            int previews = EditorSceneManager.previewSceneCount;
            var additions = new JArray(
                "Light",
                new JObject
                {
                    ["typeName"] = typeof(VerificationProbe).FullName,
                    ["properties"] = new JObject { ["Throwing"] = 1 },
                }
            );
            JObject response = Send("modify_contents", AdditionRequest(path, additions, createChild));
            Failure(response);
            StringAssert.Contains("Throwing", response.Value<string>("error"));
            CollectionAssert.AreEqual(before, Bytes(path));
            Assert.AreEqual(previews, EditorSceneManager.previewSceneCount);
        }

        private static JObject AdditionRequest(string path, JArray additions, bool createChild)
        {
            var request = new JObject { ["prefabPath"] = path, ["position"] = new JArray(1, 2, 3) };
            if (createChild)
                request["create_child"] = new JObject { ["name"] = "Child", ["components_to_add"] = additions };
            else
                request["componentsToAdd"] = additions;
            return request;
        }

        private string PathFor(string name)
        {
            return assetRoot + "/" + name + ".prefab";
        }

        private static JObject Send(string action, JObject options = null)
        {
            options = options ?? new JObject();
            options["action"] = action;
            return JObject.FromObject(ManagePrefabs.HandleCommand(options));
        }

        private JObject Create(GameObject source, string path, JObject options = null)
        {
            options = options ?? new JObject();
            options["target"] = source.name;
            options["prefabPath"] = path;
            return Send("create_from_gameobject", options);
        }

        private static void Success(JObject response)
        {
            Assert.IsTrue((bool)response["success"], response.ToString());
        }

        private static void Failure(JObject response)
        {
            Assert.IsFalse((bool)response["success"], response.ToString());
        }

        private string Seed(GameObject source, string name)
        {
            string path = PathFor(name);
            GameObject asset = PrefabUtility.SaveAsPrefabAssetAndConnect(source, path, InteractionMode.AutomatedAction, out bool saved);
            Assert.IsTrue(saved);
            Assert.IsNotNull(asset);
            Assert.IsTrue(EditorUtility.IsPersistent(asset));
            Assert.AreNotSame(source, asset);
            return path;
        }

        private static byte[] Bytes(string path)
        {
            Assert.IsTrue(path.StartsWith("Assets/", StringComparison.Ordinal));
            return File.ReadAllBytes(System.IO.Path.Combine(Application.dataPath, path.Substring("Assets/".Length)));
        }

        [TestCase("false")]
        [TestCase("true")]
        [TestCase("0")]
        [TestCase("1.5")]
        [TestCase("{}")]
        [TestCase("[]")]
        public void CreateRawPrefabPathRejectsBeforeSceneLookup(string json)
        {
            // A unique absent source keeps the baseline from reaching allocation or asset saving.
            string target = "MissingPrefabAdmissionSource_" + Guid.NewGuid().ToString("N");
            JObject request = ParseCommand(new JObject { ["target"] = target, ["prefabPath"] = JToken.Parse(json) });
            JObject result = Send("create_from_gameobject", request);
            Failure(result);
            Assert.AreEqual("'prefabPath' must be a string.", result.Value<string>("error"));
            LogAssert.NoUnexpectedReceived();
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CreatePathPreflightPreservesSceneIdsAndDefaultFlags(bool stringId)
        {
            JToken target = stringId ? (JToken)new JValue("-123") : new JValue(-123);
            JObject request = ParseCommand(new JObject { ["target"] = target, ["prefabPath"] = PathFor("PreflightOnly") });
            MethodInfo method = typeof(ManagePrefabs).GetMethod("ValidateCreatePrefabParams", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(method);
            var result = ((bool valid, string error, string target, string path, bool inactive, bool overwrite, bool unlink))
                method.Invoke(null, new object[] { request });
            Assert.IsTrue(result.valid, result.error);
            Assert.AreEqual("-123", result.target);
            Assert.AreEqual(PathFor("PreflightOnly"), result.path);
            Assert.IsFalse(result.inactive || result.overwrite || result.unlink);
            Assert.IsNull(AssetDatabase.LoadMainAssetAtPath(result.path));
        }

        [Test]
        public void CreateMissingTargetRetainsPriorityOverRawPath()
        {
            JObject result = Send(
                "create_from_gameobject",
                new JObject
                {
                    ["target"] = JValue.CreateNull(),
                    ["name"] = "Ignored",
                    ["prefabPath"] = false,
                }
            );
            Failure(result);
            Assert.AreEqual("'target' parameter is required for create_from_gameobject.", result.Value<string>("error"));
            LogAssert.NoUnexpectedReceived();
        }

        [TestCase("target", "false")]
        [TestCase("target", "0")]
        [TestCase("target", "{}")]
        [TestCase("name", "false")]
        [TestCase("name", "0")]
        [TestCase("name", "[]")]
        [TestCase("parent", "false")]
        [TestCase("parent", "1.5")]
        public void ModifyRawInternalStringsRejectBeforeLoadingAnAsset(string field, string json)
        {
            // The owned missing destination also prevents baseline from saving a real prefab.
            string path = PathFor("MissingAdmissionProbe");
            Assert.IsNull(AssetDatabase.LoadMainAssetAtPath(path));
            JObject request = ParseCommand(new JObject { ["prefabPath"] = path, [field] = JToken.Parse(json) });
            JObject result = Send("modify_contents", request);
            Failure(result);
            string expected =
                json == "{}" ? "A prefab hierarchy target requires hierarchyKey and revision from get_hierarchy." : $"'{field}' must be a string.";
            Assert.AreEqual(expected, result.Value<string>("error"));
            Assert.IsNull(AssetDatabase.LoadMainAssetAtPath(path));
            LogAssert.NoUnexpectedReceived();
        }

        [TestCase("createChild", "name", "false")]
        [TestCase("create_child", "name", "0")]
        [TestCase("createChild", "parent", "false")]
        [TestCase("create_child", "parent", "{}")]
        [TestCase("deleteChild", "name", "false")]
        [TestCase("delete_child", "name", "[]")]
        public void NestedRawInternalStringsRejectBeforeLoadingAnAsset(string key, string field, string json)
        {
            string path = PathFor("MissingNestedAdmissionProbe");
            JObject request = ParseCommand(
                new JObject
                {
                    ["prefabPath"] = path,
                    [key] = new JObject { ["name"] = "Child", [field] = JToken.Parse(json) },
                }
            );
            JObject result = Send("modify_contents", request);
            Failure(result);
            string operation = key.StartsWith("create", StringComparison.Ordinal) ? "create_child" : "delete_child";
            Assert.AreEqual($"'{operation}.{field}' must be a string.", result.Value<string>("error"));
            Assert.IsNull(AssetDatabase.LoadMainAssetAtPath(path));
            LogAssert.NoUnexpectedReceived();
        }

        [TestCase("createChild", "create_child")]
        [TestCase("deleteChild", "delete_child")]
        public void InternalStringPreflightUsesOnlySelectedNestedAlias(string primary, string fallback)
        {
            var input = new JObject
            {
                [primary] = new JObject { ["name"] = "Child" },
                [fallback] = new JObject { ["name"] = false },
            };
            Assert.IsNull(StringPreflight(input));
            input[primary] = JValue.CreateNull();
            Assert.IsNull(StringPreflight(input), "Explicit null masks fallback; existing operation shape errors remain responsible for null.");
            input.Remove(primary);
            Assert.IsNotNull(StringPreflight(input));
        }

        [TestCase("createChild")]
        [TestCase("delete_child")]
        public void InternalStringPreflightRejectsLaterRawArrayNameWithoutChangingInput(string key)
        {
            var input = new JObject { [key] = new JArray(new JObject { ["name"] = "First" }, new JObject { ["name"] = false }) };
            string before = input.ToString(Formatting.None);
            Assert.IsNotNull(StringPreflight(input));
            Assert.AreEqual(before, input.ToString(Formatting.None));
        }

        [TestCase("ko-KR", "2026-10-09T12:34:56Z", JTokenType.Date)]
        [TestCase("en-US", "2026-10-09T12:34:56Z", JTokenType.Date)]
        [TestCase("de-DE", "2026-10-09T12:34:56+09:00", JTokenType.Date)]
        [TestCase("en-US", "2026-10-09", JTokenType.String)]
        public void ActualCommandDateStringsRetainInternalNameConversion(string culture, string wireName, JTokenType expected)
        {
            CultureInfo original = CultureInfo.CurrentCulture,
                originalUi = CultureInfo.CurrentUICulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
                JObject input = ParseCommand(
                    new JObject
                    {
                        ["name"] = wireName,
                        ["createChild"] = new JObject { ["name"] = wireName },
                    }
                );
                Assert.AreEqual(expected, input["name"].Type);
                string before = input["name"].ToString();
                Assert.IsNull(StringPreflight(input));
                Assert.AreEqual(before, input["name"].ToString());
            }
            finally
            {
                CultureInfo.CurrentCulture = original;
                CultureInfo.CurrentUICulture = originalUi;
            }
        }

        [TestCase("null")]
        [TestCase("\"\"")]
        [TestCase("\" \"")]
        [TestCase("\"False\"")]
        [TestCase("\"0\"")]
        public void InternalStringPreflightPreservesNullEmptyWhitespaceAndNumericStrings(string json)
        {
            var input = new JObject
            {
                ["target"] = JToken.Parse(json),
                ["name"] = JToken.Parse(json),
                ["parent"] = JToken.Parse(json),
            };
            string before = input.ToString(Formatting.None);
            Assert.IsNull(StringPreflight(input));
            Assert.AreEqual(before, input.ToString(Formatting.None));
            Assert.IsNull(StringPreflight(new JObject()));
        }

        [Test]
        public void MissingPrefabPathRetainsPriorityOverRawName()
        {
            JObject result = Send("modify_contents", new JObject { ["name"] = false });
            Failure(result);
            Assert.AreEqual("'prefabPath' parameter is required for modify_contents.", result.Value<string>("error"));
            LogAssert.NoUnexpectedReceived();
        }

        private static string StringPreflight(JObject input)
        {
            MethodInfo method = typeof(ManagePrefabs).GetMethod("ValidateModificationStringTokens", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(method);
            return (string)method.Invoke(null, new object[] { input });
        }

        private static JObject ParseCommand(JObject input) =>
            JsonConvert.DeserializeObject<Command>(new JObject { ["type"] = "manage_prefabs", ["params"] = input }.ToString(Formatting.None)).@params;

        [TestCase(false)]
        [TestCase(true)]
        public void CreateReturnsAndSelectsTheConnectedSceneSource(bool previouslyConnected)
        {
            GameObject source = Source();
            var child = new GameObject("OwnedChild");
            child.transform.SetParent(source.transform, false);
            if (previouslyConnected)
                Seed(source, "Original");
            string path = PathFor("Created");

            JObject response = Create(source, path, new JObject { ["unlinkIfInstance"] = previouslyConnected });

            Success(response);
            GameObject asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            Assert.IsNotNull(asset);
            Assert.IsTrue(EditorUtility.IsPersistent(asset));
            Assert.IsFalse(EditorUtility.IsPersistent(source));
            Assert.AreNotEqual(asset.GetInstanceIDCompat(), source.GetInstanceIDCompat());
            Assert.AreEqual(source.GetInstanceIDCompat(), (int)response["data"]["instanceId"]);
            Assert.AreEqual(source.name, (string)response["data"]["instanceName"]);
            Assert.AreEqual(source.GetComponents<Component>().Length, (int)response["data"]["componentCount"]);
            Assert.AreEqual(1, (int)response["data"]["childCount"]);
            Assert.AreEqual(previouslyConnected, (bool)response["data"]["wasUnlinked"]);
            Assert.AreSame(source, Selection.activeGameObject);
            Assert.AreEqual(path, PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(source));
        }

        [Test]
        public void ExistingConnectionWithoutUnlinkIsRejectedAndRetained()
        {
            GameObject source = Source();
            string original = Seed(source, "Original");
            Selection.activeGameObject = source;
            string requested = PathFor("Rejected");

            Failure(Create(source, requested, new JObject { ["unlinkIfInstance"] = false }));

            Assert.IsNull(AssetDatabase.LoadMainAssetAtPath(requested));
            Assert.AreEqual(original, PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(source));
            Assert.AreSame(source, Selection.activeGameObject);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ExistingDestinationKeepsUniqueOrOverwritePolicy(bool overwrite)
        {
            string path = Seed(Source(), "Existing");
            string guid = AssetDatabase.AssetPathToGUID(path);
            byte[] original = Bytes(path);
            GameObject source = Source();

            JObject response = Create(source, path, new JObject { ["allowOverwrite"] = overwrite });

            Success(response);
            string resultPath = (string)response["data"]["prefabPath"];
            Assert.AreEqual(overwrite, (bool)response["data"]["wasReplaced"]);
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));
            if (overwrite)
                Assert.AreEqual(path, resultPath);
            else
            {
                Assert.AreNotEqual(path, resultPath);
                CollectionAssert.AreEqual(original, Bytes(path));
            }
            Assert.AreEqual(source.GetInstanceIDCompat(), (int)response["data"]["instanceId"]);
            Assert.AreSame(source, Selection.activeGameObject);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void UnimportedDestinationIsPreservedBeforeUnlink(bool metaOnly)
        {
            GameObject source = Source();
            string original = Seed(source, "Connection");
            string path = PathFor("Unimported");
            string occupied = metaOnly ? path + ".meta" : path;
            byte[] sentinel = { 23, 41, 59 };
            File.WriteAllBytes(occupied, sentinel);
            Failure(Create(source, path, new JObject { ["allowOverwrite"] = false, ["unlinkIfInstance"] = true }));
            CollectionAssert.AreEqual(sentinel, File.ReadAllBytes(occupied));
            Assert.IsFalse(File.Exists(metaOnly ? path : path + ".meta"));
            Assert.AreEqual(original, PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(source));
        }

        [Test]
        public void DestinationClaimedDuringMaterialPreparationIsPreserved()
        {
            GameObject source = Source();
            string original = Seed(source, "Connection");
            var renderer = source.AddComponent<MeshRenderer>();
            var material = new Material(Shader.Find("Hidden/InternalErrorShader"));
            renderer.sharedMaterial = material;
            string path = PathFor("Claimed");
            byte[] sentinel = { 67, 79, 97 };
            void ClaimDestination(string message, string stack, LogType type)
            {
                if (message.Contains("runtime material(s) before prefab save"))
                    File.WriteAllBytes(path, sentinel);
            }
            Application.logMessageReceived += ClaimDestination;
            try
            {
                Failure(Create(source, path, new JObject { ["allowOverwrite"] = false, ["unlinkIfInstance"] = true }));
                CollectionAssert.AreEqual(sentinel, File.ReadAllBytes(path));
                Assert.AreEqual(original, PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(source));
                Assert.AreSame(material, renderer.sharedMaterial);
                Assert.IsFalse(AssetDatabase.IsValidFolder(assetRoot + "/Materials"));
            }
            finally
            {
                Application.logMessageReceived -= ClaimDestination;
                Object.DestroyImmediate(material);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void InactiveSourceRetainsExplicitSearchPolicy(bool includeInactive)
        {
            GameObject source = Source();
            source.SetActive(false);
            string path = PathFor("Inactive");

            JObject response = Create(source, path, new JObject { ["searchInactive"] = includeInactive });

            Assert.AreEqual(includeInactive, (bool)response["success"], response.ToString());
            Assert.IsFalse(source.activeSelf);
            Assert.AreEqual(includeInactive, AssetDatabase.LoadMainAssetAtPath(path) != null);
        }

        [Test]
        public void MissingSourceDoesNotCreateAnAssetOrChangeSelection()
        {
            GameObject selected = Source();
            Selection.activeGameObject = selected;
            string path = PathFor("Missing");

            Failure(Send("create_from_gameobject", new JObject { ["target"] = "Missing_" + Guid.NewGuid().ToString("N"), ["prefabPath"] = path }));

            Assert.IsNull(AssetDatabase.LoadMainAssetAtPath(path));
            Assert.AreSame(selected, Selection.activeGameObject);
        }

        [Test]
        public void HeadlessNoOpPreservesPrefabBytesAndPreviewScenes()
        {
            string path = Seed(Source(), "NoOp");
            byte[] original = Bytes(path);
            string guid = AssetDatabase.AssetPathToGUID(path);
            int previewScenes = EditorSceneManager.previewSceneCount;

            Success(Send("modify_contents", new JObject { ["prefabPath"] = path }));

            CollectionAssert.AreEqual(original, Bytes(path));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));
            Assert.AreEqual(previewScenes, EditorSceneManager.previewSceneCount);
        }

        [Test]
        public void HeadlessUnchangedRootNameAllowsOtherEdits()
        {
            string path = Seed(Source(), "RootName");
            var request = new JObject
            {
                ["prefabPath"] = path,
                ["target"] = "RootName",
                ["name"] = "RootName",
            };
            byte[] original = Bytes(path);
            JObject result = Send("modify_contents", request);
            Success(result);
            Assert.IsFalse((bool)result["data"]["modified"]);
            CollectionAssert.AreEqual(original, Bytes(path));

            request["tag"] = "Player";
            Success(Send("modify_contents", request));
            Assert.AreEqual("Player", AssetDatabase.LoadAssetAtPath<GameObject>(path).tag);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void HeadlessRootRenameRejectsCombinedEdits(bool preview)
        {
            string path = Seed(Source(), "RootName");
            byte[] original = Bytes(path);
            string guid = AssetDatabase.AssetPathToGUID(path);
            JObject result = Send(
                "modify_contents",
                new JObject
                {
                    ["prefabPath"] = path,
                    ["name"] = "OtherName",
                    ["tag"] = "Player",
                    ["previewOnly"] = preview,
                }
            );
            Failure(result);
            StringAssert.Contains("root", result.Value<string>("error"));
            CollectionAssert.AreEqual(original, Bytes(path));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));
            var reloaded = PrefabUtility.LoadPrefabContents(path);
            try
            {
                Assert.AreEqual("RootName", reloaded.name);
                Assert.AreEqual("Untagged", reloaded.tag);
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(reloaded);
            }
        }

        [Test]
        public void MalformedHeadlessScalarDoesNotPersistAndUnloadsContents()
        {
            string path = Seed(Source(), "Scalar");
            byte[] original = Bytes(path);
            string guid = AssetDatabase.AssetPathToGUID(path);
            int previewScenes = EditorSceneManager.previewSceneCount;

            JObject response = Send(
                "modify_contents",
                new JObject
                {
                    ["prefabPath"] = path,
                    ["tag"] = "Player",
                    ["setActive"] = "not-a-bool",
                }
            );
            Failure(response);
            StringAssert.Contains("Invalid parameter 'setActive': expected Boolean", response.Value<string>("error"));

            CollectionAssert.AreEqual(original, Bytes(path));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));
            Assert.AreEqual(previewScenes, EditorSceneManager.previewSceneCount);
            LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void InvalidHeadlessChildComponentDoesNotPersistAndUnloadsContents()
        {
            string path = Seed(Source(), "Child");
            byte[] original = Bytes(path);
            int previewScenes = EditorSceneManager.previewSceneCount;

            Failure(
                Send(
                    "modify_contents",
                    new JObject
                    {
                        ["prefabPath"] = path,
                        ["create_child"] = new JObject
                        {
                            ["name"] = "Temporary",
                            ["components_to_add"] = new JArray("Missing_" + Guid.NewGuid().ToString("N")),
                        },
                    }
                )
            );

            CollectionAssert.AreEqual(original, Bytes(path));
            Assert.AreEqual(previewScenes, EditorSceneManager.previewSceneCount);
        }

        [TestCase("position", "[1,2]", false)]
        [TestCase("rotation", "[1,2,3,4]", false)]
        [TestCase("scale", "{\"x\":1,\"y\":2}", false)]
        [TestCase("position", "true", false)]
        [TestCase("position", "[true,2,3]", false)]
        [TestCase("position", "[\"NaN\",2,3]", false)]
        [TestCase("position", "[1,null,3]", false)]
        [TestCase("position", "[1,2]", true)]
        [TestCase("rotation", "[1,2,3,4]", true)]
        [TestCase("scale", "{\"x\":1,\"y\":2}", true)]
        [TestCase("position", "[true,2,3]", true)]
        [TestCase("position", "[\"Infinity\",2,3]", true)]
        public void MalformedHeadlessVectorDoesNotPersistAndUnloadsContents(string field, string json, bool child)
        {
            var changes = new JObject { [field] = JToken.Parse(json) };
            if (child)
                changes["name"] = "Temporary";
            AssertHeadlessRejectedWithoutSaving(child ? new JObject { ["createChild"] = changes } : changes);
        }

        [TestCase("componentsToAdd", "{}", false)]
        [TestCase("componentsToAdd", "[{}]", false)]
        [TestCase("componentsToAdd", "[123]", false)]
        [TestCase("componentsToRemove", "{}", false)]
        [TestCase("componentsToRemove", "[{}]", false)]
        [TestCase("componentProperties", "[]", false)]
        [TestCase("componentProperties", "{\"Transform\":[]}", false)]
        [TestCase("componentsToAdd", "{}", true)]
        [TestCase("components_to_add", "{}", true)]
        public void MalformedHeadlessCollectionDoesNotPersistAndUnloadsContents(string field, string json, bool child)
        {
            var changes = new JObject { [field] = JToken.Parse(json) };
            if (child)
                changes["name"] = "Temporary";
            AssertHeadlessRejectedWithoutSaving(child ? new JObject { ["createChild"] = changes } : changes);
        }

        private void AssertHeadlessRejectedWithoutSaving(JObject changes)
        {
            string path = Seed(Source(), "Malformed");
            byte[] original = Bytes(path);
            int previewScenes = EditorSceneManager.previewSceneCount;
            changes["prefabPath"] = path;
            changes["tag"] = "Player";
            bool previousIgnore = LogAssert.ignoreFailingMessages;
            try
            {
                LogAssert.ignoreFailingMessages = true;
                Failure(Send("modify_contents", changes));
                CollectionAssert.AreEqual(original, Bytes(path));
                Assert.AreEqual(previewScenes, EditorSceneManager.previewSceneCount);
            }
            finally
            {
                LogAssert.ignoreFailingMessages = previousIgnore;
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void HeadlessOptionalNullVectorsAndCollectionsRemainNoOps(bool child)
        {
            string path = Seed(Source(), "OptionalNull");
            var optional = new JObject
            {
                ["position"] = JValue.CreateNull(),
                ["rotation"] = JValue.CreateNull(),
                ["scale"] = JValue.CreateNull(),
                ["componentsToAdd"] = JValue.CreateNull(),
            };
            var changes = child ? new JObject { ["createChild"] = optional } : optional;
            if (child)
                optional["name"] = "NullChild";
            changes["prefabPath"] = path;
            Success(Send("modify_contents", changes));
            var saved = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            Transform target = child ? saved.transform.Find("NullChild") : saved.transform;
            Assert.IsNotNull(target);
            Assert.AreEqual(Vector3.zero, target.localPosition);
            Assert.AreEqual(Vector3.one, target.localScale);
        }

        [Test]
        public void OccupiedPrefabDirectoryIsRejectedBeforeUnlinkOrMaterialPersistence()
        {
            GameObject source = Source();
            string originalPath = Seed(source, "OriginalConnection");
            var renderer = source.AddComponent<MeshRenderer>();
            var runtimeMaterial = new Material(Shader.Find("Hidden/InternalErrorShader"));
            renderer.sharedMaterial = runtimeMaterial;
            string destination = PathFor("Occupied");
            Assert.IsNotEmpty(AssetDatabase.CreateFolder(assetRoot, "Occupied.prefab"));
            string sentinel = Path.Combine(Application.dataPath, destination.Substring("Assets/".Length), "Retained.txt");
            File.WriteAllText(sentinel, "retained");
            string folderGuid = AssetDatabase.AssetPathToGUID(destination);
            byte[] original = Bytes(originalPath);
            Selection.activeGameObject = source;
            bool previousIgnore = LogAssert.ignoreFailingMessages;
            try
            {
                LogAssert.ignoreFailingMessages = true;
                Failure(Create(source, destination, new JObject { ["allowOverwrite"] = true, ["unlinkIfInstance"] = true }));
                Assert.AreEqual(originalPath, PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(source));
                Assert.AreSame(runtimeMaterial, renderer.sharedMaterial);
                Assert.IsFalse(AssetDatabase.IsValidFolder(assetRoot + "/Materials"));
                Assert.AreEqual(folderGuid, AssetDatabase.AssetPathToGUID(destination));
                Assert.AreEqual("retained", File.ReadAllText(sentinel));
                CollectionAssert.AreEqual(original, Bytes(originalPath));
                Assert.AreSame(source, Selection.activeGameObject);
            }
            finally
            {
                LogAssert.ignoreFailingMessages = previousIgnore;
                Object.DestroyImmediate(runtimeMaterial);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void HeadlessVectorObjectsAndNumericStringsRemainSupported(bool child)
        {
            string path = Seed(Source(), "VectorObject");
            var transform = new JObject
            {
                ["position"] = new JObject
                {
                    ["x"] = "0",
                    ["y"] = "2",
                    ["z"] = 3,
                },
                ["rotation"] = new JArray(0, 90, 0),
                ["scale"] = new JArray("1", "2", "3"),
            };
            var changes = child ? new JObject { ["createChild"] = transform } : transform;
            if (child)
                transform["name"] = "VectorChild";
            changes["prefabPath"] = path;
            Success(Send("modify_contents", changes));
            var saved = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            Transform target = child ? saved.transform.Find("VectorChild") : saved.transform;
            Assert.IsNotNull(target);
            Assert.AreEqual(new Vector3(0, 2, 3), target.localPosition);
            Assert.AreEqual(new Vector3(1, 2, 3), target.localScale);
            Assert.Less(Quaternion.Angle(Quaternion.Euler(0, 90, 0), target.localRotation), 0.01f);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void InvalidGeneratedMaterialPathIsRejectedBeforeUnlinkOrMaterialPersistence(bool laterRenderer)
        {
            GameObject source = Source();
            string originalPath = Seed(source, "OriginalMaterialConnection");
            var renderer = source.AddComponent<MeshRenderer>();
            var runtimeMaterial = new Material(Shader.Find("Hidden/InternalErrorShader"));
            renderer.sharedMaterial = runtimeMaterial;
            if (laterRenderer)
            {
                var child = new GameObject("Bad?Renderer", typeof(MeshRenderer));
                child.transform.SetParent(source.transform, false);
                child.GetComponent<MeshRenderer>().sharedMaterial = runtimeMaterial;
            }
            else
                source.name = "Bad?Renderer";
            string destination = assetRoot + "/New/Nested/Created.prefab";
            byte[] original = Bytes(originalPath);
            bool previousIgnore = LogAssert.ignoreFailingMessages;
            try
            {
                LogAssert.ignoreFailingMessages = true;
                Failure(Create(source, destination, new JObject { ["unlinkIfInstance"] = true }));
                Assert.AreEqual(originalPath, PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(source));
                Assert.AreSame(runtimeMaterial, renderer.sharedMaterial);
                Assert.IsFalse(AssetDatabase.IsValidFolder(assetRoot + "/New"));
                CollectionAssert.AreEqual(original, Bytes(originalPath));
            }
            finally
            {
                LogAssert.ignoreFailingMessages = previousIgnore;
                Object.DestroyImmediate(runtimeMaterial);
            }
        }

        [Test]
        public void MaterialFolderOccupiedByFileIsRejectedBeforeUnlinkOrMaterialPersistence()
        {
            GameObject source = Source();
            string originalPath = Seed(source, "OriginalFolderConnection");
            var renderer = source.AddComponent<MeshRenderer>();
            var runtimeMaterial = new Material(Shader.Find("Hidden/InternalErrorShader"));
            renderer.sharedMaterial = runtimeMaterial;
            string destination = PathFor("RejectedMaterialFolder");
            string occupiedPath = Path.Combine(Application.dataPath, assetRoot.Substring("Assets/".Length), "Materials");
            File.WriteAllText(occupiedPath, "retained");
            byte[] original = Bytes(originalPath);
            try
            {
                Failure(Create(source, destination, new JObject { ["unlinkIfInstance"] = true }));
                Assert.AreEqual(originalPath, PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(source));
                Assert.AreSame(runtimeMaterial, renderer.sharedMaterial);
                Assert.AreEqual("retained", File.ReadAllText(occupiedPath));
                Assert.IsFalse(Directory.Exists(occupiedPath));
                Assert.IsNull(AssetDatabase.LoadMainAssetAtPath(destination));
                CollectionAssert.AreEqual(original, Bytes(originalPath));
            }
            finally
            {
                Object.DestroyImmediate(runtimeMaterial);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void OwnedStageCloseVerifiesMainStageAndOptionalSave(bool save)
        {
            GameObject source = Source();
            var child = new GameObject("OwnedStageChild");
            child.transform.SetParent(source.transform, false);
            string path = Seed(source, "Stage");
            Success(Send("open_prefab_stage", new JObject { ["prefabPath"] = path }));
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            Assert.IsNotNull(stage);
            Assert.AreEqual(path, stage.assetPath);
            if (save)
            {
                stage.prefabContentsRoot.transform.GetChild(0).localPosition = new Vector3(1, 2, 3);
                EditorSceneManager.MarkSceneDirty(stage.scene);
            }
            else
            {
                Assert.IsFalse(stage.scene.isDirty, "The no-save close fixture requires a clean owned stage.");
            }

            Success(Send("close_prefab_stage", new JObject { ["saveBeforeClose"] = save }));

            Assert.IsNull(PrefabStageUtility.GetCurrentPrefabStage());
            if (save)
                Assert.AreEqual(new Vector3(1, 2, 3), AssetDatabase.LoadAssetAtPath<GameObject>(path).transform.GetChild(0).localPosition);
            LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void AlreadyMainStageCloseRemainsSuccessful()
        {
            Assert.IsNull(PrefabStageUtility.GetCurrentPrefabStage());
            Success(Send("close_prefab_stage", new JObject { ["saveBeforeClose"] = true }));
            Assert.IsNull(PrefabStageUtility.GetCurrentPrefabStage());
        }

        [Test]
        public void MissingStageSaveRemainsAnError()
        {
            Assert.IsNull(PrefabStageUtility.GetCurrentPrefabStage());
            Failure(Send("save_prefab_stage"));
            Assert.IsNull(PrefabStageUtility.GetCurrentPrefabStage());
        }
    }
}

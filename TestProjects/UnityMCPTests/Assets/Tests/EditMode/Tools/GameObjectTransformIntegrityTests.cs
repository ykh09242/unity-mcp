using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using MCPForUnity.Editor.Tools.GameObjects;
using MCPForUnity.Runtime.Helpers;
using MCPForUnityTests.Editor.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MCPForUnityTests.Editor.Tools
{
    public class GameObjectTransformIntegrityTests
    {
        private readonly List<GameObject> objects = new List<GameObject>();
        private readonly PrefabTestSceneFixture sceneFixture = new PrefabTestSceneFixture();
        private string assetRoot;
        private string assetRootGuid;
        private Scene activeScene;
        private Scene targetScene;
        private GameObject target;
        private GameObject reference;

        [OneTimeSetUp]
        public void OneTimeSetUp() => sceneFixture.PrepareRunnerBootstrap();

        [OneTimeTearDown]
        public void OneTimeTearDown() => sceneFixture.RestoreRunnerBootstrap();

        [SetUp]
        public void SetUp()
        {
            assetRoot = null;
            assetRootGuid = null;
            targetScene = default;
            activeScene = sceneFixture.Create("McpTransformIntegrity_", Guid.NewGuid().ToString("N"));
            assetRoot = "Assets/__McpTransformIntegrity_" + Guid.NewGuid().ToString("N");
            Assert.IsFalse(AssetDatabase.IsValidFolder(assetRoot));
            assetRootGuid = AssetDatabase.CreateFolder("Assets", assetRoot.Substring("Assets/".Length));
            Assert.IsNotEmpty(assetRootGuid);
            // Save only our owned empty scene before opening the second scene additively.
            Assert.IsTrue(EditorSceneManager.SaveScene(activeScene, assetRoot + "/" + activeScene.name + ".unity"));
            targetScene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            SceneManager.SetActiveScene(targetScene);
            target = Owned("Target", targetScene);
            reference = Owned("Reference", targetScene);
            reference.transform.position = new Vector3(10, 20, 30);
            Assert.AreSame(target, ManageGameObjectCommon.FindObjectInternal(target.GetInstanceIDCompat().ToString(), "by_id"));
            Assert.AreSame(reference, ManageGameObjectCommon.FindObjectInternal(reference.GetInstanceIDCompat().ToString(), "by_id"));
            ClearOwnedSceneDirtiness(activeScene);
            ClearOwnedSceneDirtiness(targetScene);
        }

        private static void ClearOwnedSceneDirtiness(Scene scene)
        {
            var clear = typeof(EditorSceneManager).GetMethod("ClearSceneDirtiness", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(clear, "The test requires the Editor scene dirtiness reset API.");
            clear.Invoke(null, new object[] { scene });
        }

        private GameObject Owned(string label, Scene scene)
        {
            var go = new GameObject("TransformIntegrity_" + label + "_" + Guid.NewGuid().ToString("N"));
            objects.Add(go);
            SceneManager.MoveGameObjectToScene(go, scene);
            return go;
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var go in objects)
            {
                if (go == null)
                    continue;
                Undo.ClearUndo(go.transform);
                Undo.ClearUndo(go);
                UnityEngine.Object.DestroyImmediate(go);
            }
            objects.Clear();
            if (targetScene.IsValid() && targetScene.isLoaded)
                EditorSceneManager.CloseScene(targetScene, true);
            sceneFixture.Close();
            if (!string.IsNullOrEmpty(assetRootGuid))
            {
                StringAssert.StartsWith("Assets/__McpTransformIntegrity_", assetRoot);
                Assert.AreEqual(assetRootGuid, AssetDatabase.AssetPathToGUID(assetRoot));
                Assert.IsTrue(AssetDatabase.DeleteAsset(assetRoot));
            }
        }

        private JObject Send(string action, JObject options)
        {
            options["action"] = action;
            options["target"] = target.GetInstanceIDCompat().ToString();
            options["searchMethod"] = "by_id";
            return JObject.FromObject(ManageGameObject.HandleCommand(options));
        }

        [Test]
        public void NestedLocalPosition_WritebackSupportsUndoRedo()
        {
            target.transform.localPosition = new Vector3(1, 2, 3);
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            var result = GameObjectComponentHelpers.SetComponentPropertiesInternal(
                target,
                "Transform",
                new JObject { ["localPosition.x"] = 7f },
                target.transform
            );
            Assert.IsNull(result);
            Assert.AreEqual(new Vector3(7, 2, 3), target.transform.localPosition);
            Undo.FlushUndoRecordObjects();
            Undo.CollapseUndoOperations(group);
            Undo.PerformUndo();
            Assert.AreEqual(new Vector3(1, 2, 3), target.transform.localPosition);
            Undo.PerformRedo();
            Assert.AreEqual(new Vector3(7, 2, 3), target.transform.localPosition);
        }

        [Test]
        public void NestedSharedMeshVertices_WritesNativeArrayBackAndSupportsUndoRedo()
        {
            var mesh = new Mesh { vertices = new[] { new Vector3(1, 2, 3) } };
            var filter = target.AddComponent<MeshFilter>();
            filter.sharedMesh = mesh;
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            try
            {
                var result = GameObjectComponentHelpers.SetComponentPropertiesInternal(
                    target,
                    "MeshFilter",
                    new JObject { ["sharedMesh.vertices[0].x"] = 7f },
                    filter
                );
                Assert.IsNull(result);
                Assert.AreEqual(new Vector3(7, 2, 3), mesh.vertices[0]);
                Assert.AreSame(mesh, filter.sharedMesh);
                Undo.FlushUndoRecordObjects();
                Undo.CollapseUndoOperations(group);
                Undo.PerformUndo();
                Assert.AreEqual(new Vector3(1, 2, 3), mesh.vertices[0]);
                Undo.PerformRedo();
                Assert.AreEqual(new Vector3(7, 2, 3), mesh.vertices[0]);
            }
            finally
            {
                Undo.ClearUndo(mesh);
                Undo.ClearUndo(filter);
                filter.sharedMesh = null;
                UnityEngine.Object.DestroyImmediate(mesh);
            }
        }

        [Test]
        public void NestedSharedMaterial_UndoRedoRestoresActualOwnerForBothRenderers()
        {
            var shader = Shader.Find("Standard");
            Assert.IsNotNull(shader);
            var material = new Material(shader);
            AssetDatabase.CreateAsset(material, assetRoot + "/Shared.mat");
            Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(material, out string guid, out long localId));
            Assert.IsTrue(material.HasProperty("_Color"));
            var first = target.AddComponent<MeshRenderer>();
            var second = reference.AddComponent<MeshRenderer>();
            first.sharedMaterial = material;
            second.sharedMaterial = material;
            Color before = material.color;
            Color after = before == Color.red ? Color.blue : Color.red;
            void AssertSharedMaterial(Color expected)
            {
                foreach (var renderer in new[] { first, second })
                {
                    var shared = renderer.sharedMaterial;
                    Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(shared, out string currentGuid, out long currentId), renderer.name);
                    Assert.AreEqual(guid, currentGuid, renderer.name);
                    Assert.AreEqual(localId, currentId, renderer.name);
                    Assert.AreEqual(expected, shared.color, renderer.name);
                }
            }
            AssertSharedMaterial(before);
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            try
            {
                var result = GameObjectComponentHelpers.SetComponentPropertiesInternal(
                    target,
                    "MeshRenderer",
                    new JObject
                    {
                        ["sharedMaterial.color"] = new JObject
                        {
                            ["r"] = after.r,
                            ["g"] = after.g,
                            ["b"] = after.b,
                            ["a"] = after.a,
                        },
                    },
                    first
                );
                Assert.IsNull(result);
                AssertSharedMaterial(after);
                Undo.FlushUndoRecordObjects();
                Undo.CollapseUndoOperations(group);
                Undo.PerformUndo();
                AssertSharedMaterial(before);
                Undo.PerformRedo();
                AssertSharedMaterial(after);
            }
            finally
            {
                Undo.ClearUndo(material);
                Undo.ClearUndo(first);
                Undo.ClearUndo(second);
            }
        }

        private JObject Snapshot()
        {
            return new JObject
            {
                ["name"] = target.name,
                ["parent"] = target.transform.parent == null ? 0 : target.transform.parent.GetInstanceIDCompat(),
                ["active"] = target.activeSelf,
                ["tag"] = target.tag,
                ["layer"] = target.layer,
                ["static"] = (int)GameObjectUtility.GetStaticEditorFlags(target),
                ["position"] = new JArray(target.transform.localPosition.x, target.transform.localPosition.y, target.transform.localPosition.z),
                ["rotation"] = new JArray(target.transform.localEulerAngles.x, target.transform.localEulerAngles.y, target.transform.localEulerAngles.z),
                ["scale"] = new JArray(target.transform.localScale.x, target.transform.localScale.y, target.transform.localScale.z),
                ["goDirty"] = EditorUtility.GetDirtyCount(target),
                ["transformDirty"] = EditorUtility.GetDirtyCount(target.transform),
                ["targetSceneDirty"] = targetScene.isDirty,
                ["activeSceneDirty"] = activeScene.isDirty,
            };
        }

        [TestCase("rename")]
        [TestCase("parent")]
        [TestCase("active")]
        [TestCase("transform")]
        public void InvalidStatic_PreservesEarlierRequestedFields(string earlierField)
        {
            var options = new JObject { ["isStatic"] = "bad" };
            if (earlierField == "rename")
                options["name"] = target.name + "Renamed";
            if (earlierField == "parent")
                options["parent"] = reference.GetInstanceIDCompat();
            if (earlierField == "active")
                options["setActive"] = false;
            if (earlierField == "transform")
                options["position"] = new JArray(1, 2, 3);
            string previousReferenceName = reference.name;
            Undo.IncrementCurrentGroup();
            Undo.RecordObject(reference, "Rename reference before rejected edit");
            reference.name = previousReferenceName + "Renamed";
            Undo.FlushUndoRecordObjects();
            Undo.IncrementCurrentGroup();
            ClearOwnedSceneDirtiness(targetScene);
            var before = Snapshot();
            var response = Send("modify", options);
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("isStatic", response.Value<string>("error"));
            var actual = Snapshot();
            Assert.IsTrue(JToken.DeepEquals(before, actual), $"Rejected edit changed state. Before: {before} After: {actual}");
            Assert.AreEqual(previousReferenceName + "Renamed", reference.name);
            Undo.PerformUndo();
            Assert.AreEqual(previousReferenceName, reference.name, "The preceding user edit must still be the next Undo step.");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void StaticBoolean_PreservesExistingConversion(bool value)
        {
            GameObjectUtility.SetStaticEditorFlags(target, StaticEditorFlags.BatchingStatic);
            var response = Send("modify", new JObject { ["isStatic"] = value });
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(value ? (StaticEditorFlags)~0 : 0, GameObjectUtility.GetStaticEditorFlags(target));
        }

        [Test]
        public void StaticNull_PreservesSeededFlags()
        {
            GameObjectUtility.SetStaticEditorFlags(target, StaticEditorFlags.BatchingStatic);
            var response = Send("modify", new JObject { ["isStatic"] = JValue.CreateNull() });
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(StaticEditorFlags.BatchingStatic, GameObjectUtility.GetStaticEditorFlags(target));
        }

        [Test]
        public void MissingMovement_PreservesTransformAndDirtiness()
        {
            var before = Snapshot();
            var response = Send("move_relative", new JObject { ["reference_object"] = reference.GetInstanceIDCompat() });
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.IsTrue(JToken.DeepEquals(before, Snapshot()));
        }

        [TestCase("modify")]
        [TestCase("move_relative")]
        public void TransformMutation_DirtiesTargetSceneOnly(string action)
        {
            SceneManager.MoveGameObjectToScene(reference, activeScene);
            SceneManager.SetActiveScene(activeScene);
            string targetPath = "/" + target.name;
            Assert.AreSame(target, ManageGameObjectCommon.FindObjectInternal(targetPath, "by_path"), "The cross-scene target must resolve before mutation.");
            Assert.AreSame(
                reference,
                ManageGameObjectCommon.FindObjectInternal(reference.GetInstanceIDCompat(), "by_id_or_name_or_path"),
                "The movement reference must resolve in the active scene."
            );
            ClearOwnedSceneDirtiness(activeScene);
            ClearOwnedSceneDirtiness(targetScene);
            var options =
                action == "modify"
                    ? new JObject { ["position"] = new JArray(1, 2, 3) }
                    : new JObject
                    {
                        ["reference_object"] = reference.GetInstanceIDCompat(),
                        ["direction"] = "right",
                        ["distance"] = 2,
                    };
            options["action"] = action;
            options["target"] = targetPath;
            options["searchMethod"] = "by_path";
            var response = JObject.FromObject(ManageGameObject.HandleCommand(options));
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(action == "modify" ? new Vector3(1, 2, 3) : new Vector3(12, 20, 30), target.transform.position);
            Assert.IsTrue(targetScene.isDirty);
            Assert.IsFalse(activeScene.isDirty);
        }

        [TestCase("by_name")]
        [TestCase("by_path")]
        public void LookAt_SecondaryReferenceIndependentOfMainId(string secondaryMethod)
        {
            string secondary = reference.name;
            if (secondaryMethod == "by_path")
            {
                var root = Owned("Root", targetScene);
                reference.transform.SetParent(root.transform, true);
                secondary = "/" + root.name + "/" + reference.name;
            }
            var response = Send("look_at", new JObject { ["look_at_target"] = secondary });
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.Less(Vector3.Angle(target.transform.forward, reference.transform.position - target.transform.position), 0.01f);
        }

        [Test]
        public void LookAt_ExistingNumericNameSelectorTakesPrecedence()
        {
            string numericName = reference.GetInstanceIDCompat().ToString();
            Assert.IsNull(GameObject.Find(numericName), "Numeric-name collision must be owned by this test.");
            var named = Owned("Numeric", targetScene);
            named.name = numericName;
            named.transform.position = new Vector3(-10, 0, 0);
            var response = JObject.FromObject(
                ManageGameObject.HandleCommand(
                    new JObject
                    {
                        ["action"] = "look_at",
                        ["target"] = target.name,
                        ["searchMethod"] = "by_name",
                        ["look_at_target"] = numericName,
                    }
                )
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.Less(Vector3.Angle(target.transform.forward, named.transform.position - target.transform.position), 0.01f);
        }

        [Test]
        public void LookAt_MissingReferencePreservesRotation()
        {
            var before = Snapshot();
            var response = Send("look_at", new JObject { ["look_at_target"] = "Missing_" + Guid.NewGuid().ToString("N") });
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.IsTrue(JToken.DeepEquals(before, Snapshot()));
        }

        [TestCase("tr-TR", "action", true)]
        [TestCase("tr-TR", "selector", true)]
        [TestCase("tr-TR", "direction", true)]
        [TestCase("tr-TR", "direction", false)]
        [TestCase("tr-TR", "lowercase", true)]
        [TestCase("az-Latn-AZ", "action", true)]
        [TestCase("az-Latn-AZ", "selector", true)]
        [TestCase("az-Latn-AZ", "direction", true)]
        [TestCase("az-Latn-AZ", "direction", false)]
        [TestCase("az-Latn-AZ", "lowercase", true)]
        [TestCase("", "direction", true)]
        public void ProtocolIdentifiers_AreIndependentOfCurrentCulture(string culture, string identifier, bool worldSpace)
        {
            var originalCulture = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
                reference.transform.rotation = Quaternion.Euler(0, 90, 0);
                var response = JObject.FromObject(
                    ManageGameObject.HandleCommand(
                        new JObject
                        {
                            ["action"] = identifier == "action" ? "MOVE_RELATIVE" : "move_relative",
                            ["target"] = target.GetInstanceIDCompat(),
                            ["searchMethod"] = identifier == "selector" ? "BY_ID" : "by_id",
                            ["reference_object"] = reference.GetInstanceIDCompat(),
                            ["direction"] = identifier == "direction" ? "RIGHT" : "right",
                            ["distance"] = 2,
                            ["world_space"] = worldSpace,
                        }
                    )
                );
                Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                var axis = worldSpace ? Vector3.right : reference.transform.right;
                Assert.AreEqual(reference.transform.position + axis * 2, target.transform.position);
            }
            finally
            {
                CultureInfo.CurrentCulture = originalCulture;
            }
        }

        [TestCase("first", 1)]
        [TestCase("all", 3)]
        [TestCase("empty", 0)]
        public void MatchCollection_EnumeratesOnlyRequestedMatches(string mode, int expectedVisits)
        {
            var candidates = mode == "empty" ? new GameObject[0] : new[] { target, target, reference };
            int visited = 0;
            IEnumerable<GameObject> CountedMatches()
            {
                foreach (var candidate in candidates)
                {
                    visited++;
                    yield return candidate;
                }
            }
            var results = new List<GameObject>();
            ManageGameObjectCommon.AddMatches(results, CountedMatches(), mode == "all");
            Assert.AreEqual(expectedVisits, visited);
            var expected = mode == "first" ? new[] { target } : candidates;
            CollectionAssert.AreEqual(expected, results);
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        public void NameLookup_PreservesFirstAllAndInactiveSelection(bool findAll, bool inactiveFirst)
        {
            reference.name = target.name;
            target.transform.SetSiblingIndex(0);
            reference.transform.SetSiblingIndex(1);
            target.SetActive(!inactiveFirst);
            var results = ManageGameObjectCommon.FindObjectsInternal(target.name, "by_name", findAll);
            var expected = findAll ? new[] { target, reference } : new[] { inactiveFirst ? reference : target };
            CollectionAssert.AreEqual(expected, results);
        }

        [TestCase(null)]
        [TestCase("by_id")]
        [TestCase("by_name")]
        public void NumericStringTarget_UsesDocumentedSelector(string method)
        {
            string id = target.GetInstanceIDCompat().ToString();
            Assert.IsNull(GameObject.Find(id), "Numeric-name collision must be owned by this test.");
            var named = Owned("Numeric", targetScene);
            named.name = id;
            var options = new JObject
            {
                ["action"] = "modify",
                ["target"] = id,
                ["setActive"] = false,
            };
            if (method != null)
                options["searchMethod"] = method;
            var response = JObject.FromObject(ManageGameObject.HandleCommand(options));
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(method == "by_name", target.activeSelf);
            Assert.AreEqual(method != "by_name", named.activeSelf);
        }

        [Test]
        public void MissingNumericId_DoesNotFallBackToNumericName()
        {
            var removed = Owned("Removed", targetScene);
            int missingId = removed.GetInstanceIDCompat();
            UnityEngine.Object.DestroyImmediate(removed);
            Assert.IsNull(GameObject.Find(missingId.ToString()), "Numeric-name collision must be owned by this test.");
            var named = Owned("Numeric", targetScene);
            Assert.AreNotEqual(missingId, named.GetInstanceIDCompat(), "The removed ID must not have been reused.");
            named.name = missingId.ToString();
            var response = JObject.FromObject(
                ManageGameObject.HandleCommand(
                    new JObject
                    {
                        ["action"] = "modify",
                        ["target"] = missingId.ToString(),
                        ["setActive"] = false,
                    }
                )
            );
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.IsTrue(named.activeSelf);
        }

        [Test]
        public void KnownId_CanReactivateInactiveTarget()
        {
            target.SetActive(false);
            var response = Send("modify", new JObject { ["setActive"] = true });
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.IsTrue(target.activeSelf);
        }

        [TestCase("modify")]
        [TestCase("duplicate")]
        [TestCase("move_relative")]
        [TestCase("look_at")]
        public void InactiveTarget_ExactIdSupportsEditsWithinActiveScene(string action)
        {
            AssertInactiveTargetEdit(action);
        }

        [TestCase("modify")]
        [TestCase("duplicate")]
        [TestCase("move_relative")]
        [TestCase("look_at")]
        public void InactiveTarget_ExactIdSupportsEditsOutsideActiveScene(string action)
        {
            SceneManager.MoveGameObjectToScene(target, activeScene);
            Assert.AreNotEqual(SceneManager.GetActiveScene(), target.scene);
            AssertInactiveTargetEdit(action);
        }

        private void AssertInactiveTargetEdit(string action)
        {
            string originalName = target.name;
            var control = Owned("Control", SceneManager.GetActiveScene());
            control.name = originalName;
            var controlPosition = new Vector3(-2, 4, 8);
            control.transform.position = controlPosition;
            var offset = new Vector3(1, 2, 3);
            var lookAt = new Vector3(4, 5, 6);
            target.SetActive(false);
            int rootsBefore = target.scene.rootCount;
            var selected = Selection.objects;
            var activeSelection = Selection.activeObject;
            JObject response;
            try
            {
                var args = new JObject();
                if (action == "modify" || action == "duplicate")
                    args["newName"] = "RenamedInactive";
                if (action == "move_relative" || action == "duplicate")
                    args["offset"] = new JArray(1, 2, 3);
                if (action == "move_relative")
                    args["reference_object"] = reference.GetInstanceIDCompat();
                if (action == "look_at")
                    args["look_at_target"] = new JArray(4, 5, 6);
                response = Send(action, args);
            }
            finally
            {
                Selection.objects = selected;
                Selection.activeObject = activeSelection;
            }
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.IsFalse(target.activeSelf);
            Assert.AreEqual(originalName, control.name);
            Assert.AreEqual(controlPosition, control.transform.position);
            Assert.AreEqual(Quaternion.identity, control.transform.rotation);
            Assert.AreEqual(rootsBefore + (action == "duplicate" ? 1 : 0), target.scene.rootCount);
            if (action == "modify")
                Assert.AreEqual("RenamedInactive", target.name);
            else if (action == "duplicate")
            {
                Assert.AreEqual(target.GetInstanceIDCompat(), response["data"].Value<int>("originalId"));
                int duplicateId = response["data"]["duplicatedObject"].Value<int>("instanceID");
                var clone = Array.Find(target.scene.GetRootGameObjects(), go => go.GetInstanceIDCompat() == duplicateId);
                Assert.IsNotNull(clone, "The duplicate must exist in the source object's scene.");
                Assert.AreNotEqual(target.GetInstanceIDCompat(), duplicateId);
                Assert.IsFalse(clone.activeSelf);
                Assert.AreEqual("RenamedInactive", clone.name);
                Assert.AreEqual(target.transform.position + offset, clone.transform.position);
                Assert.AreEqual(originalName, target.name);
                objects.Add(clone);
            }
            else if (action == "move_relative")
                Assert.AreEqual(reference.transform.position + offset, target.transform.position);
            else if (action == "look_at")
                Assert.Less(Vector3.Distance(target.transform.forward, (lookAt - target.transform.position).normalized), 0.00001f);
        }

        [Test]
        public void InactiveTarget_NameLookupRetainsActiveOnlyDefault()
        {
            target.SetActive(false);
            var response = JObject.FromObject(
                ManageGameObject.HandleCommand(
                    new JObject
                    {
                        ["action"] = "modify",
                        ["target"] = target.name,
                        ["newName"] = "ShouldNotRename",
                    }
                )
            );
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
        }

        [TestCase("false")]
        [TestCase("0")]
        [TestCase("[1,2]")]
        [TestCase("{}")]
        [TestCase("{\"x\":1,\"y\":2}")]
        public void MoveMalformedOffsetDoesNotFallBackToDirection(string json)
        {
            var before = Snapshot();
            var response = Send(
                "move_relative",
                new JObject
                {
                    ["reference_object"] = reference.GetInstanceIDCompat(),
                    ["direction"] = "right",
                    ["offset"] = JToken.Parse(json),
                }
            );
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("offset", response.Value<string>("error"));
            Assert.IsTrue(JToken.DeepEquals(before, Snapshot()));
        }

        [TestCase("\"diagonal\"", true)]
        [TestCase("\"diagonal\"", false)]
        [TestCase("false", true)]
        [TestCase("0", false)]
        [TestCase("[]", true)]
        [TestCase("{}", false)]
        public void MoveUnknownConsumedDirectionRejectsBeforeTransformAndDirtyChanges(string direction, bool world)
        {
            var before = Snapshot();
            var response = Send(
                "move_relative",
                new JObject
                {
                    ["reference_object"] = reference.GetInstanceIDCompat(),
                    ["direction"] = JToken.Parse(direction),
                    ["world_space"] = world,
                }
            );
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("Unknown direction", response.Value<string>("error"));
            Assert.IsTrue(JToken.DeepEquals(before, Snapshot()));
        }

        [TestCase("\"diagonal\"")]
        [TestCase("false")]
        [TestCase("0")]
        [TestCase("[]")]
        [TestCase("{}")]
        public void MoveCustomOffsetContinuesToIgnoreDirection(string direction)
        {
            var response = Send(
                "move_relative",
                new JObject
                {
                    ["reference_object"] = reference.GetInstanceIDCompat(),
                    ["direction"] = JToken.Parse(direction),
                    ["offset"] = new JArray(0, 0, 0),
                }
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(reference.transform.position, target.transform.position);
        }

        [TestCase("[1,2]")]
        [TestCase("{}")]
        [TestCase("{\"x\":1,\"y\":2}")]
        [TestCase("false")]
        [TestCase("0.5")]
        public void LookAtMalformedReferenceDoesNotSelectCoercedSceneName(string json)
        {
            var token = JToken.Parse(json);
            var colliding = Owned(token.ToString(), targetScene);
            colliding.name = token.ToString();
            colliding.transform.position = new Vector3(5, 6, 7);
            ClearOwnedSceneDirtiness(targetScene);
            var before = Snapshot();
            var response = Send("look_at", new JObject { ["look_at_target"] = token });
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.IsTrue(JToken.DeepEquals(before, Snapshot()));
        }

        [Test]
        public void LookAtSecondaryNameDoesNotInheritPrimaryTagSelector()
        {
            target.tag = "Player";
            var named = Owned("NamedPlayer", targetScene);
            named.name = "Player";
            named.transform.position = target.transform.position + Vector3.right * 10;
            var response = JObject.FromObject(
                ManageGameObject.HandleCommand(
                    new JObject
                    {
                        ["action"] = "look_at",
                        ["target"] = "Player",
                        ["searchMethod"] = "by_tag",
                        ["look_at_target"] = "Player",
                    }
                )
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            CollectionAssert.AreEqual(new float[] { 10, 0, 0 }, response["data"]["lookAtPosition"].ToObject<float[]>());
            Assert.That(Vector3.Dot(target.transform.forward, Vector3.right), Is.GreaterThan(0.999f));
        }

        [Test]
        public void LookAtJsonLookingStringStillSelectsSceneName()
        {
            var named = Owned("JsonName", targetScene);
            named.name = "[1,2]";
            named.transform.position = new Vector3(5, 6, 7);
            var response = Send("look_at", new JObject { ["look_at_target"] = named.name });
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            CollectionAssert.AreEqual(new float[] { 5, 6, 7 }, response["data"]["lookAtPosition"].ToObject<float[]>());
        }

        [TestCase("ko-KR")]
        [TestCase("en-US")]
        public void LookAtParsedDateReferenceRetainsLegacyStringLookup(string culture)
        {
            var previous = CultureInfo.CurrentCulture;
            var previousUi = CultureInfo.CurrentUICulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
                var command = Newtonsoft.Json.JsonConvert.DeserializeObject<MCPForUnity.Editor.Models.Command>(
                    new JObject
                    {
                        ["type"] = "manage_gameobject",
                        ["params"] = new JObject
                        {
                            ["action"] = "look_at",
                            ["target"] = target.GetInstanceIDCompat(),
                            ["searchMethod"] = "by_id",
                            ["look_at_target"] = "2026-10-09T11:12:13Z",
                        },
                    }.ToString()
                );
                Assert.AreEqual(JTokenType.Date, command.@params["look_at_target"].Type);
                var named = Owned("ParsedDate", targetScene);
                named.name = command.@params["look_at_target"].ToString();
                named.transform.position = new Vector3(5, 6, 7);
                var response = JObject.FromObject(ManageGameObject.HandleCommand(command.@params));
                Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                CollectionAssert.AreEqual(new float[] { 5, 6, 7 }, response["data"]["lookAtPosition"].ToObject<float[]>());
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
                CultureInfo.CurrentUICulture = previousUi;
            }
        }

        [TestCase("position", "local")]
        [TestCase("position", "world")]
        [TestCase("rotation", "local")]
        [TestCase("rotation", "world")]
        [TestCase("scale", "local")]
        public void SmallExplicitTransformChangesPersistAndUndoInOneStep(string field, string space)
        {
            string path = assetRoot + "/PreciseTransform.unity";
            string targetName = target.name;
            bool rotation = field == "rotation";
            bool scale = field == "scale";
            float initial = scale ? 1f : 0f;
            float requested = rotation ? 0.1f : initial + 0.000001f;
            float Measure(Transform transform) =>
                rotation ? Mathf.Abs(transform.localRotation.y)
                : scale ? transform.localScale.x
                : transform.localPosition.x;
            var request = new JObject { ["space"] = space, [field] = rotation ? new JArray(0, requested, 0) : new JArray(requested, initial, initial) };
            float expected = rotation ? Mathf.Abs(Quaternion.Euler(0, requested, 0).y) : requested;
            Assert.IsTrue(EditorSceneManager.SaveScene(targetScene, path));
            var changed = Send("modify", request);
            Assert.IsTrue(changed.Value<bool>("success"), changed.ToString());
            Assert.AreEqual(expected, Measure(target.transform), 1e-10f);
            Assert.IsTrue(targetScene.isDirty);
            Assert.IsTrue(EditorSceneManager.SaveScene(targetScene));

            Undo.PerformUndo();
            Assert.AreEqual(initial, Measure(target.transform), 1e-10f);
            Undo.PerformRedo();
            Assert.AreEqual(expected, Measure(target.transform), 1e-10f);

            SceneManager.SetActiveScene(activeScene);
            Assert.IsTrue(EditorSceneManager.CloseScene(targetScene, true));
            targetScene = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
            var restored = Array.Find(targetScene.GetRootGameObjects(), obj => obj.name == targetName);
            Assert.IsNotNull(restored);
            Assert.AreEqual(expected, Measure(restored.transform), 1e-10f);
        }

        [Test]
        public void RepeatingWorldRotationUnderRotatedParentPreservesCleanScene()
        {
            reference.transform.rotation = Quaternion.Euler(-37f, 24f, 63f);
            target.transform.SetParent(reference.transform, false);
            var request = new JObject { ["space"] = "world", ["rotation"] = new JArray(13.1f, -51.7f, 32.3f) };
            var first = Send("modify", request);
            Assert.IsTrue(first.Value<bool>("success"), first.ToString());
            Assert.IsTrue(EditorSceneManager.SaveScene(targetScene, assetRoot + "/ParentedWorldRotation.unity"));
            Quaternion stored = target.transform.localRotation;
            var repeated = Send("modify", request);
            Assert.IsTrue(repeated.Value<bool>("success"), repeated.ToString());
            StringAssert.Contains("No modifications applied", repeated.Value<string>("message"));
            Assert.IsFalse(targetScene.isDirty);
            CollectionAssert.AreEqual(
                new[] { stored.x, stored.y, stored.z, stored.w },
                new[] { target.transform.localRotation.x, target.transform.localRotation.y, target.transform.localRotation.z, target.transform.localRotation.w }
            );
        }

        [Test]
        public void IdenticalTransformAndEquivalentQuaternionSignPreserveCleanScene()
        {
            target.transform.localRotation = new Quaternion(0, 0, 0, -1);
            Assert.IsTrue(EditorSceneManager.SaveScene(targetScene, assetRoot + "/UnchangedTransform.unity"));
            float sign = target.transform.localRotation.w;
            var unchanged = Send(
                "modify",
                new JObject
                {
                    ["position"] = new JArray(0, 0, 0),
                    ["rotation"] = new JArray(0, 0, 0),
                    ["scale"] = new JArray(1, 1, 1),
                }
            );
            Assert.IsTrue(unchanged.Value<bool>("success"), unchanged.ToString());
            StringAssert.Contains("No modifications applied", unchanged.Value<string>("message"));
            Assert.AreEqual(sign, target.transform.localRotation.w);
            Assert.IsFalse(targetScene.isDirty);
        }

        [Test]
        public void MalformedVector_RejectsBeforeMutation()
        {
            var before = Snapshot();
            var response = Send("modify", new JObject { ["position"] = new JArray(1, "bad", 3) });
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.IsTrue(JToken.DeepEquals(before, Snapshot()));
        }
    }
}

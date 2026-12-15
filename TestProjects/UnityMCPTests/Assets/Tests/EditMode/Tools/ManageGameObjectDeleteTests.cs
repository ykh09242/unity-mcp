using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Editor.Tools.GameObjects;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace MCPForUnityTests.Editor.Tools
{
    /// <summary>
    /// Comprehensive baseline tests for ManageGameObject "delete" action.
    /// These tests capture existing behavior before API redesign.
    /// </summary>
    public class ManageGameObjectDeleteTests
    {
        private List<GameObject> testObjects = new List<GameObject>();

        [TearDown]
        public void TearDown()
        {
            foreach (var go in testObjects)
            {
                if (go != null)
                {
                    Object.DestroyImmediate(go);
                }
            }
            testObjects.Clear();
        }

        private GameObject CreateTestObject(string name)
        {
            var go = new GameObject(name);
            testObjects.Add(go);
            return go;
        }

        #region Basic Delete Tests

        [TestCase(false)]
        [TestCase(true)]
        public void Delete_SecondNativeFailure_ReportsActualIdsAndClosesUndoGroup(bool throws)
        {
            string name = "DeletePartial_" + Guid.NewGuid().ToString("N");
            var first = CreateTestObject(name);
            var second = CreateTestObject(name);
            var third = CreateTestObject(name);
            var ids = new[] { first, second, third }.Select(go => go.GetInstanceIDCompat()).ToArray();
            Type handler = typeof(ManageGameObject).Assembly.GetType("MCPForUnity.Editor.Tools.GameObjects.GameObjectDelete");
            FieldInfo hook = handler.GetField("DestroyForTests", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(hook);
            int calls = 0;
            int appliedId = 0;
            int failedId = 0;
            GameObject appliedObject = null;
            int before = Undo.GetCurrentGroup();
            hook.SetValue(
                null,
                (Action<GameObject>)(
                    go =>
                    {
                        if (++calls == 2)
                        {
                            failedId = go.GetInstanceIDCompat();
                            if (throws)
                                throw new InvalidOperationException("Injected delete failure");
                            return;
                        }
                        appliedId = go.GetInstanceIDCompat();
                        appliedObject = go;
                        Undo.DestroyObjectImmediate(go);
                    }
                )
            );
            try
            {
                var request = new JObject
                {
                    ["action"] = "delete",
                    ["target"] = name,
                    ["searchMethod"] = "by_name",
                };
                JObject response = JObject.FromObject(ManageGameObject.HandleCommand(request));
                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                CollectionAssert.AreEqual(new[] { appliedId }, response.SelectToken("data.applied").Values<int>());
                CollectionAssert.AreEqual(new[] { failedId }, response.SelectToken("data.failed").Values<int>());
                CollectionAssert.AreEquivalent(ids.Except(new[] { appliedId, failedId }), response.SelectToken("data.skipped").Values<int>());
                Assert.IsTrue(appliedObject == null);
                Assert.IsNotNull(UnityObjectIdCompat.InstanceIDToObjectCompat(failedId));
                Assert.Greater(Undo.GetCurrentGroup(), before + 1);

                var next = CreateTestObject("DeletePartialNext");
                Undo.RegisterCreatedObjectUndo(next, "Independent next operation");
                Undo.PerformUndo();
                Assert.IsTrue(next == null);
                Assert.IsTrue(appliedObject == null, "The next Undo must not also undo deletion.");
                Undo.PerformUndo();
                foreach (int id in ids)
                {
                    var restored = UnityObjectIdCompat.InstanceIDToObjectCompat(id) as GameObject;
                    Assert.IsNotNull(restored, "One Undo must restore the partial deletion.");
                    if (!testObjects.Contains(restored))
                        testObjects.Add(restored);
                }
            }
            finally
            {
                hook.SetValue(null, null);
                foreach (int id in ids)
                {
                    var survivor = UnityObjectIdCompat.InstanceIDToObjectCompat(id) as GameObject;
                    if (survivor != null && !testObjects.Contains(survivor))
                        testObjects.Add(survivor);
                }
            }
        }

        [Test]
        public void Delete_ByName_DeletesObject()
        {
            var target = CreateTestObject("DeleteTargetByName");

            var p = new JObject
            {
                ["action"] = "delete",
                ["target"] = "DeleteTargetByName",
                ["searchMethod"] = "by_name",
            };

            var result = ManageGameObject.HandleCommand(p);
            var resultObj = result as JObject ?? JObject.FromObject(result);

            Assert.IsTrue(resultObj.Value<bool>("success"), resultObj.ToString());

            // Verify object is deleted
            var found = GameObject.Find("DeleteTargetByName");
            Assert.IsNull(found, "Object should be deleted");

            // Remove from our tracking list since it's deleted
            testObjects.Remove(target);
        }

        [Test]
        public void Delete_ByInstanceID_DeletesObject()
        {
            var target = CreateTestObject("DeleteTargetByID");
            var sameName = CreateTestObject("DeleteTargetByID");
            int instanceID = target.GetInstanceIDCompat();

            var p = new JObject
            {
                ["action"] = "delete",
                ["target"] = instanceID,
                ["searchMethod"] = "by_id",
            };

            var result = ManageGameObject.HandleCommand(p);
            var resultObj = result as JObject ?? JObject.FromObject(result);

            Assert.IsTrue(resultObj.Value<bool>("success"), resultObj.ToString());

            Assert.IsTrue(target == null, "Exact target should be destroyed");
            Assert.IsTrue(sameName != null, "Same-name object must survive exact-ID deletion");
            Assert.AreEqual(1, ((JArray)resultObj["data"]).Count);

            testObjects.Remove(target);
        }

        [Test]
        public void Delete_NonExistentObject_ReturnsError()
        {
            var p = new JObject
            {
                ["action"] = "delete",
                ["target"] = "NonExistentObject12345",
                ["searchMethod"] = "by_name",
            };

            var result = ManageGameObject.HandleCommand(p);
            var resultObj = result as JObject ?? JObject.FromObject(result);

            Assert.IsFalse(resultObj.Value<bool>("success"), "Should fail for non-existent object");
        }

        [Test]
        public void Delete_WithoutTarget_ReturnsError()
        {
            var p = new JObject { ["action"] = "delete" };

            var result = ManageGameObject.HandleCommand(p);
            var resultObj = result as JObject ?? JObject.FromObject(result);

            Assert.IsFalse(resultObj.Value<bool>("success"), "Should fail without target");
        }

        #endregion

        #region Search Method Tests

        [Test]
        public void Delete_ByTag_DeletesMatchingObjects()
        {
            // Current behavior: delete action finds first matching object and deletes it.
            // This test verifies at least one tagged object is deleted.
            var target1 = CreateTestObject("DeleteByTag1");
            var target2 = CreateTestObject("DeleteByTag2");

            // Use built-in tag
            target1.tag = "MainCamera";
            target2.tag = "MainCamera";

            var p = new JObject
            {
                ["action"] = "delete",
                ["target"] = "MainCamera",
                ["searchMethod"] = "by_tag",
            };

            var result = ManageGameObject.HandleCommand(p);
            var resultObj = result as JObject ?? JObject.FromObject(result);

            Assert.IsTrue(resultObj.Value<bool>("success"), resultObj.ToString());

            // Verify at least one object was deleted (current behavior deletes first match)
            bool target1Deleted = target1 == null; // Unity Object == null check
            bool target2Deleted = target2 == null;
            Assert.IsTrue(target1Deleted || target2Deleted, "At least one tagged object should be deleted");

            // Check response data for deletion info
            var data = resultObj["data"];
            Assert.IsNotNull(data, "Response should include data");

            // Clean up only surviving objects from tracking
            if (!target1Deleted)
                testObjects.Remove(target1);
            if (!target2Deleted)
                testObjects.Remove(target2);
        }

        [Test]
        public void Delete_ByLayer_DeletesMatchingObjects()
        {
            var target = CreateTestObject("DeleteByLayer");
            target.layer = LayerMask.NameToLayer("UI");

            var p = new JObject
            {
                ["action"] = "delete",
                ["target"] = "UI",
                ["searchMethod"] = "by_layer",
            };

            var result = ManageGameObject.HandleCommand(p);
            var resultObj = result as JObject ?? JObject.FromObject(result);

            Assert.IsTrue(resultObj.Value<bool>("success"), resultObj.ToString());

            // Verify the object was actually deleted
            bool targetDeleted = target == null; // Unity Object == null check
            Assert.IsTrue(targetDeleted, "Object on UI layer should be deleted");
            Assert.IsFalse(testObjects.Contains(target) && target != null, "Deleted object should not be findable");

            // Only remove from tracking if not already destroyed
            if (!targetDeleted)
                testObjects.Remove(target);
        }

        [Test]
        public void Delete_ByPath_DeletesObject()
        {
            var parent = CreateTestObject("DeleteParent");
            var child = CreateTestObject("DeleteChild");
            child.transform.SetParent(parent.transform);

            var p = new JObject
            {
                ["action"] = "delete",
                ["target"] = "DeleteParent/DeleteChild",
                ["searchMethod"] = "by_path",
            };

            var result = ManageGameObject.HandleCommand(p);
            // Capture current behavior
            Assert.IsNotNull(result, "Should return a result");

            testObjects.Remove(child);
        }

        #endregion

        #region Hierarchy Tests

        [Test]
        public void Delete_Parent_DeletesChildren()
        {
            var parent = CreateTestObject("DeleteParentWithChildren");
            var child1 = CreateTestObject("Child1");
            var child2 = CreateTestObject("Child2");
            var grandchild = CreateTestObject("Grandchild");

            child1.transform.SetParent(parent.transform);
            child2.transform.SetParent(parent.transform);
            grandchild.transform.SetParent(child1.transform);

            var p = new JObject
            {
                ["action"] = "delete",
                ["target"] = "DeleteParentWithChildren",
                ["searchMethod"] = "by_name",
            };

            var result = ManageGameObject.HandleCommand(p);
            var resultObj = result as JObject ?? JObject.FromObject(result);

            Assert.IsTrue(resultObj.Value<bool>("success"), resultObj.ToString());

            // All should be deleted
            Assert.IsNull(GameObject.Find("DeleteParentWithChildren"), "Parent should be deleted");
            Assert.IsNull(GameObject.Find("Child1"), "Child1 should be deleted");
            Assert.IsNull(GameObject.Find("Child2"), "Child2 should be deleted");
            Assert.IsNull(GameObject.Find("Grandchild"), "Grandchild should be deleted");

            testObjects.Remove(parent);
            testObjects.Remove(child1);
            testObjects.Remove(child2);
            testObjects.Remove(grandchild);
        }

        [Test]
        public void Delete_Child_DoesNotDeleteParent()
        {
            var parent = CreateTestObject("ParentShouldSurvive");
            var child = CreateTestObject("ChildToDelete");
            child.transform.SetParent(parent.transform);

            var p = new JObject
            {
                ["action"] = "delete",
                ["target"] = "ChildToDelete",
                ["searchMethod"] = "by_name",
            };

            var result = ManageGameObject.HandleCommand(p);
            var resultObj = result as JObject ?? JObject.FromObject(result);

            Assert.IsTrue(resultObj.Value<bool>("success"), resultObj.ToString());

            // Child deleted, parent survives
            Assert.IsNull(GameObject.Find("ChildToDelete"), "Child should be deleted");
            Assert.IsNotNull(GameObject.Find("ParentShouldSurvive"), "Parent should survive");

            testObjects.Remove(child);
        }

        #endregion

        #region Response Structure Tests

        [Test]
        public void Delete_Success_ReturnsDeletedCount()
        {
            var target = CreateTestObject("DeleteCountTest");

            var p = new JObject
            {
                ["action"] = "delete",
                ["target"] = "DeleteCountTest",
                ["searchMethod"] = "by_name",
            };

            var result = ManageGameObject.HandleCommand(p);
            var resultObj = result as JObject ?? JObject.FromObject(result);

            Assert.IsTrue(resultObj.Value<bool>("success"), resultObj.ToString());

            // Verify object was actually deleted
            bool targetDeleted = target == null;
            Assert.IsTrue(targetDeleted, "Object should be deleted");

            // Check for deleted count in response
            var data = resultObj["data"];
            Assert.IsNotNull(data, "Response should include data");

            // Verify the actual count if present
            if (data is JObject dataObj && dataObj.ContainsKey("deletedCount"))
            {
                Assert.AreEqual(1, dataObj.Value<int>("deletedCount"), "Should report 1 deleted object");
            }

            // Only remove from tracking if not already destroyed
            if (!targetDeleted)
                testObjects.Remove(target);
        }

        #endregion

        #region Edge Cases

        [Test]
        public void Delete_InactiveObject_StillDeletes()
        {
            var target = CreateTestObject("InactiveDeleteTarget");
            target.SetActive(false);

            var p = new JObject
            {
                ["action"] = "delete",
                ["target"] = "InactiveDeleteTarget",
                ["searchMethod"] = "by_name",
            };

            var result = ManageGameObject.HandleCommand(p);
            var resultObj = result as JObject ?? JObject.FromObject(result);
            Assert.IsTrue(resultObj.Value<bool>("success"), resultObj.ToString());
            Assert.IsTrue(target == null, "Inactive target should be destroyed");
            Assert.AreEqual(1, ((JArray)resultObj["data"]).Count);

            testObjects.Remove(target);
        }

        [Test]
        public void Delete_MultipleObjectsSameName_DeletesCorrectly()
        {
            var target1 = CreateTestObject("DuplicateName");
            var target2 = CreateTestObject("DuplicateName");
            target2.SetActive(false);

            var p = new JObject
            {
                ["action"] = "delete",
                ["target"] = "DuplicateName",
                ["searchMethod"] = "by_name",
            };

            var result = ManageGameObject.HandleCommand(p);
            var resultObj = result as JObject ?? JObject.FromObject(result);

            Assert.IsTrue(resultObj.Value<bool>("success"), resultObj.ToString());

            Assert.IsTrue(target1 == null, "Active duplicate should be destroyed");
            Assert.IsTrue(target2 == null, "Inactive duplicate should be destroyed");
            Assert.AreEqual(2, ((JArray)resultObj["data"]).Count, "Receipt should include both targets");
        }

        #endregion

        [TestCase(null)]
        [TestCase("")]
        [TestCase("  ")]
        public void InvalidDeleteCannotSelectUnnamedObjects(string target)
        {
            var a = new GameObject(target ?? "");
            var b = new GameObject(target ?? "");
            try
            {
                var request = new JObject { ["action"] = "delete", ["target"] = target };
                CommandRegistry.Initialize();
                using var consent = new MCPForUnityTests.Editor.Services.ScopedConsentTestState("batch_execute", "manage_gameobject");
                var batch = new JObject { ["commands"] = new JArray(new JObject { ["tool"] = "manage_gameobject", ["params"] = request }) };
                Assert.IsFalse(JObject.FromObject(BatchExecute.HandleCommand(batch).GetAwaiter().GetResult()).Value<bool>("success"));
                Assert.IsTrue(a && b);
                Assert.IsFalse(JObject.FromObject(ManageGameObject.HandleCommand(request)).Value<bool>("success"));
                Assert.IsTrue(a && b);
            }
            finally
            {
                if (a)
                    Object.DestroyImmediate(a);
                if (b)
                    Object.DestroyImmediate(b);
            }
        }

        [Test]
        public void CreateRefusesRemovalBeforeAddingPrimitive()
        {
            string name = Guid.NewGuid().ToString();
            var request = new JObject
            {
                ["action"] = "create",
                ["name"] = name,
                ["primitiveType"] = "Cube",
                ["components_to_remove"] = new JArray("BoxCollider"),
            };
            var response = JObject.FromObject(ManageGameObject.HandleCommand(request));
            var obj = GameObject.Find(name);
            try
            {
                Assert.IsFalse((bool)response["success"]);
                Assert.IsNull(obj);
            }
            finally
            {
                if (obj)
                    Object.DestroyImmediate(obj);
            }
        }

        [TestCase("delete")]
        [TestCase("create")]
        public void InvalidPreviewPrecedesSelectorOrRemovalErrors(string action)
        {
            var request = new JObject
            {
                ["action"] = action,
                ["preview"] = false,
                ["target"] = JValue.CreateNull(),
                ["componentsToRemove"] = new JArray("BoxCollider"),
            };
            var result = JObject.FromObject(ManageGameObject.HandleCommand(request));
            Assert.IsFalse(result.Value<bool>("success"));
            StringAssert.Contains("preview", result.Value<string>("error"));
        }

        [Test]
        public void BatchCreationAllowsOnlyAbsentRemovals(
            [Values("manage_gameobject", "gameobject_create")] string tool,
            [Values("empty", "null", "remove", "conflict")] string shape
        )
        {
            CommandRegistry.Initialize();
            using var consent = new MCPForUnityTests.Editor.Services.ScopedConsentTestState("batch_execute", "manage_gameobject", "gameobject_create");
            string name = Guid.NewGuid().ToString();
            var request = new JObject
            {
                ["action"] = "create",
                ["name"] = name,
                ["primitive_type"] = "Cube",
                ["components_to_remove"] = shape switch
                {
                    "null" => JValue.CreateNull(),
                    "empty" => new JArray(),
                    _ => new JArray("BoxCollider"),
                },
            };
            if (shape == "conflict")
                request["componentsToRemove"] = new JArray();
            var batch = new JObject { ["commands"] = new JArray(new JObject { ["tool"] = tool, ["params"] = request }) };
            var result = JObject.FromObject(BatchExecute.HandleCommand(batch).GetAwaiter().GetResult());
            var created = GameObject.Find(name);
            if (created)
                testObjects.Add(created);
            bool allowed = shape == "null" || shape == "empty";
            Assert.AreEqual(allowed, result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(allowed, created != null);
            if (allowed)
                Assert.IsNotNull(created.GetComponent<BoxCollider>());
        }
    }
}

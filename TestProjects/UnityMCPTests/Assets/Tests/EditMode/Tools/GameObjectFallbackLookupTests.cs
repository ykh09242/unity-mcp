using System;
using System.Linq;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Editor.Tools.GameObjects;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MCPForUnityTests.EditMode.Tools
{
    [Parallelizable(ParallelScope.None)]
    public class GameObjectFallbackLookupTests
    {
        private Scene originalScene;
        private Scene ownedScene;
        private GameObject root;
        private GameObject first;
        private GameObject second;

        [SetUp]
        public void SetUp()
        {
            Assert.IsNull(PrefabStageUtility.GetCurrentPrefabStage(), "This fixture requires normal scene mode.");
            originalScene = SceneManager.GetActiveScene();
            ownedScene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            SceneManager.SetActiveScene(ownedScene);
            root = new GameObject("FallbackLookup_" + Guid.NewGuid().ToString("N"));
            first = new GameObject("Matched");
            first.transform.SetParent(root.transform);
            second = new GameObject(first.name);
            second.transform.SetParent(root.transform);
        }

        [TearDown]
        public void TearDown()
        {
            if (root != null)
                UnityEngine.Object.DestroyImmediate(root);
            if (originalScene.IsValid() && originalScene.isLoaded)
                SceneManager.SetActiveScene(originalScene);
            if (ownedScene.IsValid() && ownedScene.isLoaded)
                EditorSceneManager.CloseScene(ownedScene, true);
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void SingleMutationRejectsAmbiguousTargetsAndAcceptsAnExactId(bool usePath, bool duplicate)
        {
            string selector = usePath ? "/" + GameObjectLookup.GetGameObjectPath(first) : first.name;
            var request = new JObject
            {
                ["action"] = duplicate ? "duplicate" : "modify",
                ["target"] = selector,
                ["position"] = new JArray(3, 4, 5),
            };
            JObject rejected = JObject.FromObject(ManageGameObject.HandleCommand(request));
            Assert.AreEqual("ambiguous_target", (string)rejected["code"], rejected.ToString());
            var candidates = (JArray)rejected["data"]["candidates"];
            CollectionAssert.AreEquivalent(
                new[] { first.GetInstanceIDCompat(), second.GetInstanceIDCompat() },
                candidates.Select(item => (int)item["instanceID"])
            );
            Assert.IsTrue(candidates.All(item => (string)item["path"] == GameObjectLookup.GetGameObjectPath(first)));
            Assert.AreEqual(2, root.transform.childCount);
            Assert.AreEqual(Vector3.zero, first.transform.position);
            Assert.AreEqual(Vector3.zero, second.transform.position);

            request["target"] = second.GetInstanceIDCompat().ToString();
            request["searchMethod"] = "by_id";
            JObject retried = JObject.FromObject(ManageGameObject.HandleCommand(request));
            Assert.IsTrue(retried.Value<bool>("success"), retried.ToString());
            Assert.AreEqual(duplicate ? 3 : 2, root.transform.childCount);
            Assert.AreEqual(Vector3.zero, first.transform.position);
            Assert.AreEqual(duplicate ? Vector3.zero : new Vector3(3, 4, 5), second.transform.position);
        }

        [TestCase("create", "parent")]
        [TestCase("modify", "parent")]
        [TestCase("duplicate", "parent")]
        [TestCase("move_relative", "reference_object")]
        [TestCase("look_at", "look_at_target")]
        public void SecondarySelectorReturnsBothChoicesBeforeUndoAndAcceptsExactId(string action, string field)
        {
            var left = new GameObject("Left");
            var right = new GameObject("Right");
            var subject = new GameObject("Subject");
            left.transform.SetParent(root.transform);
            right.transform.SetParent(root.transform);
            subject.transform.SetParent(root.transform);
            first.transform.SetParent(left.transform);
            second.transform.SetParent(right.transform);
            first.name = second.name = "Socket";
            first.transform.position = Vector3.left * 5;
            second.transform.position = Vector3.right * 5;
            var request = new JObject
            {
                ["action"] = action,
                ["target"] = subject.name,
                ["searchMethod"] = "by_name",
                [field] = "Socket",
            };
            if (action == "create")
                request["name"] = "NewChild";
            if (action == "move_relative")
                request["offset"] = new JArray(0, 0, 0);
            int group = Undo.GetCurrentGroup();
            int roots = ownedScene.rootCount;
            int descendants = root.GetComponentsInChildren<Transform>(true).Length;
            var previousSelection = Selection.objects;
            var previousActive = Selection.activeObject;
            try
            {
                var rejected = JObject.FromObject(ManageGameObject.HandleCommand(request));
                Assert.AreEqual("ambiguous_target", (string)rejected["code"], rejected.ToString());
                Assert.AreEqual(field, (string)rejected["data"]["parameter"]);
                var candidates = (JArray)rejected["data"]["candidates"];
                CollectionAssert.AreEquivalent(
                    new[] { first.GetInstanceIDCompat(), second.GetInstanceIDCompat() },
                    candidates.Select(row => (int)row["instanceID"])
                );
                CollectionAssert.AreEquivalent(
                    new[] { GameObjectLookup.GetGameObjectPath(first), GameObjectLookup.GetGameObjectPath(second) },
                    candidates.Select(row => (string)row["path"])
                );
                Assert.AreEqual(group, Undo.GetCurrentGroup());
                Assert.AreEqual(roots, ownedScene.rootCount);
                Assert.AreEqual(descendants, root.GetComponentsInChildren<Transform>(true).Length);
                Assert.AreEqual(root.transform, subject.transform.parent);
                Assert.AreEqual(Vector3.zero, subject.transform.position);
                Assert.AreEqual(Quaternion.identity, subject.transform.rotation);

                JToken selectedId = candidates.Single(row => (int)row["instanceID"] == second.GetInstanceIDCompat())["instanceID"];
                var expired = new GameObject("Expired");
                int expiredId = expired.GetInstanceIDCompat();
                UnityEngine.Object.DestroyImmediate(expired);
                first.name = expiredId.ToString();
                request[field] = expiredId;
                var stale = JObject.FromObject(ManageGameObject.HandleCommand(request));
                Assert.IsFalse(stale.Value<bool>("success"), stale.ToString());
                StringAssert.Contains("not found", stale.Value<string>("error"));
                Assert.AreEqual(group, Undo.GetCurrentGroup());
                Assert.AreEqual(roots, ownedScene.rootCount);
                Assert.AreEqual(descendants, root.GetComponentsInChildren<Transform>(true).Length);
                Assert.AreEqual(root.transform, subject.transform.parent);
                Assert.AreEqual(Vector3.zero, subject.transform.position);
                Assert.AreEqual(Quaternion.identity, subject.transform.rotation);

                first.name = selectedId.ToString();
                request[field] = selectedId;
                var retried = JObject.FromObject(ManageGameObject.HandleCommand(request));
                Assert.IsTrue(retried.Value<bool>("success"), retried.ToString());
                Assert.AreEqual(0, first.transform.childCount);
                if (action == "move_relative")
                    Assert.AreEqual(second.transform.position, subject.transform.position);
                else if (action == "look_at")
                    Assert.That(Vector3.Dot(subject.transform.forward, Vector3.right), Is.GreaterThan(0.99999f));
                else
                {
                    Assert.AreEqual(1, second.transform.childCount);
                    if (action == "modify")
                        Assert.AreSame(subject.transform, second.transform.GetChild(0));
                }
            }
            finally
            {
                Selection.objects = previousSelection;
                Selection.activeObject = previousActive;
            }
        }

        [TestCase("look_at")]
        [TestCase("move_relative")]
        public void OrientationAndRelativeMovementRequireUniqueSubjects(string action)
        {
            var request = new JObject
            {
                ["action"] = action,
                ["target"] = first.name,
                ["searchMethod"] = "by_name",
                ["reference_object"] = root.GetInstanceIDCompat(),
                ["direction"] = "right",
                ["look_at_target"] = new JArray(1, 0, 0),
            };
            var rejected = JObject.FromObject(ManageGameObject.HandleCommand(request));
            Assert.AreEqual("ambiguous_target", (string)rejected["code"], rejected.ToString());
            Assert.AreEqual(Quaternion.identity, first.transform.rotation);
            Assert.AreEqual(Quaternion.identity, second.transform.rotation);
            Assert.AreEqual(Vector3.zero, first.transform.position);
            Assert.AreEqual(Vector3.zero, second.transform.position);

            request["target"] = second.GetInstanceIDCompat().ToString();
            request["searchMethod"] = "by_id";
            var retried = JObject.FromObject(ManageGameObject.HandleCommand(request));
            Assert.IsTrue(retried.Value<bool>("success"), retried.ToString());
            Assert.AreEqual(Quaternion.identity, first.transform.rotation);
            Assert.AreEqual(Vector3.zero, first.transform.position);
            if (action == "look_at")
                Assert.Less(Vector3.Angle(second.transform.forward, Vector3.right), 0.01f);
            else
                Assert.AreEqual(Vector3.right, second.transform.position);
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void ManualPath_PreservesFirstAllAndInactiveOrder(bool findAll, bool inactiveFirst)
        {
            first.SetActive(!inactiveFirst);
            var results = ManageGameObjectCommon.FindObjectsInternal(first.name, "by_path", findAll, new JObject { ["searchInactive"] = true });
            var expected = findAll ? new[] { first, second } : new[] { first };
            CollectionAssert.AreEqual(expected.Select(go => go.GetInstanceIDCompat()), results.Select(go => go.GetInstanceIDCompat()));
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void NameFallback_PreservesFirstAllAndInactiveOrder(bool findAll, bool inactiveFirst)
        {
            first.name = second.name = "/Matched";
            first.SetActive(!inactiveFirst);
            Assert.IsFalse(GameObjectLookup.MatchesPath(first, first.name), "The leading slash must select the name fallback.");
            var results = ManageGameObjectCommon.FindObjectsInternal(first.name, "by_id_or_name_or_path", findAll);
            var expected = findAll ? new[] { first, second } : new[] { first };
            CollectionAssert.AreEqual(expected.Select(go => go.GetInstanceIDCompat()), results.Select(go => go.GetInstanceIDCompat()));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void MixedSelector_PreservesIdPriority(bool integerToken)
        {
            int id = first.GetInstanceIDCompat();
            second.name = id.ToString();
            JToken token = integerToken ? new JValue(id) : new JValue(second.name);
            var results = ManageGameObjectCommon.FindObjectsInternal(token, "by_id_or_name_or_path", true);
            CollectionAssert.AreEqual(new[] { id }, results.Select(go => go.GetInstanceIDCompat()));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void BatchMixedMutationRequiresUniquePathAndKeepsExactIdPriority(bool fullPath)
        {
            using var consent = new MCPForUnityTests.Editor.Services.ScopedConsentTestState("batch_execute", "manage_gameobject");
            CommandRegistry.Initialize();
            var options = new JObject
            {
                ["action"] = "modify",
                ["target"] = fullPath ? "/" + GameObjectLookup.GetGameObjectPath(first) : first.name,
                ["search_method"] = "by_id_or_name_or_path",
                ["position"] = new JArray(1, 2, 3),
            };
            var batch = new JObject { ["commands"] = new JArray(new JObject { ["tool"] = "manage_gameobject", ["params"] = options }) };
            var result = JObject.FromObject(BatchExecute.HandleCommand(batch).GetAwaiter().GetResult());
            var nested = result.SelectToken("data.results[0].result");
            Assert.AreEqual("ambiguous_target", (string)nested?["code"], result.ToString());
            CollectionAssert.AreEquivalent(
                new[] { first.GetInstanceIDCompat(), second.GetInstanceIDCompat() },
                nested["data"]["candidates"].Select(item => (int)item["instanceID"])
            );
            Assert.AreEqual(Vector3.zero, first.transform.position);
            Assert.AreEqual(Vector3.zero, second.transform.position);

            first.name = second.GetInstanceIDCompat().ToString();
            options["target"] = first.name;
            result = JObject.FromObject(BatchExecute.HandleCommand(batch).GetAwaiter().GetResult());
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(Vector3.zero, first.transform.position);
            Assert.AreEqual(new Vector3(1, 2, 3), second.transform.position);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void MixedSelector_PreservesFirstPathMatch(bool findAll)
        {
            var results = ManageGameObjectCommon.FindObjectsInternal(first.name, "by_id_or_name_or_path", findAll);
            CollectionAssert.AreEqual(new[] { first.GetInstanceIDCompat() }, results.Select(go => go.GetInstanceIDCompat()));
        }
    }
}

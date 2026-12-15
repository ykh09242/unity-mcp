using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Editor.Tools.SceneEdits;
using MCPForUnity.Runtime.Helpers;
using MCPForUnityTests.Editor.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace MCPForUnityTests.Editor.Tools
{
    public class ManageSceneEditsTests
    {
        private readonly List<GameObject> _objects = new List<GameObject>();
        private readonly PrefabTestSceneFixture sceneFixture = new PrefabTestSceneFixture();
        private string prefabFolder;

        [OneTimeSetUp]
        public void Bootstrap() => sceneFixture.PrepareRunnerBootstrap();

        [OneTimeTearDown]
        public void Restore() => sceneFixture.RestoreRunnerBootstrap();

        [SetUp]
        public void SetUp()
        {
            sceneFixture.Create("McpNativeSceneEdits_", Guid.NewGuid().ToString("N"));
            Undo.ClearAll();
            Cache().Clear();
        }

        [TearDown]
        public void TearDown()
        {
            Undo.ClearAll();
            Cache().Clear();
            foreach (GameObject go in _objects)
                Object.DestroyImmediate(go);
            _objects.Clear();
            sceneFixture.Close();
            if (prefabFolder != null)
            {
                AssetDatabase.DeleteAsset(prefabFolder);
                prefabFolder = null;
            }
        }

        private GameObject Create(string name)
        {
            var go = new GameObject(name);
            _objects.Add(go);
            return go;
        }

        private static IDictionary Cache() =>
            (IDictionary)typeof(ManageSceneEdits).GetField("Previews", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);

        private static JObject Send(JObject request) => JObject.FromObject(ManageSceneEdits.HandleCommand(request));

        private static JObject Edit(GameObject target, string property, JToken value, string type = "Transform") =>
            new JObject
            {
                ["target"] = target.GetInstanceIDCompat(),
                ["component_type"] = type,
                ["property"] = property,
                ["value"] = value,
            };

        private static JObject Preview(params JObject[] edits) => Send(new JObject { ["action"] = "preview", ["edits"] = new JArray(edits) });

        private static string Token(JObject preview)
        {
            Assert.IsTrue(preview.Value<bool>("success"), preview.ToString());
            return preview["data"].Value<string>("preview_id");
        }

        private static JObject Apply(string token) =>
            Send(
                new JObject
                {
                    ["action"] = "apply",
                    ["preview_id"] = token,
                    ["undo_name"] = "Scene edit test",
                }
            );

        private void CreateFixtureFolder()
        {
            string name = "McpReceipt_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", name);
            prefabFolder = "Assets/" + name;
        }

        private GameObject CreateColliderInstance(out string path)
        {
            CreateFixtureFolder();
            path = prefabFolder + "/Collider.prefab";
            var author = new GameObject("Collider", typeof(BoxCollider));
            try
            {
                var asset = PrefabUtility.SaveAsPrefabAsset(author, path);
                return (GameObject)PrefabUtility.InstantiatePrefab(asset);
            }
            finally
            {
                Object.DestroyImmediate(author);
            }
        }

        private static void SetSourceSize(string path, float size)
        {
            var contents = PrefabUtility.LoadPrefabContents(path);
            try
            {
                contents.GetComponent<BoxCollider>().size = Vector3.one * size;
                PrefabUtility.SaveAsPrefabAsset(contents, path);
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(contents);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReceiptRestoresPrefabInheritanceAndPriorAxisOverrideAfterReopen(bool localX)
        {
            var instance = CreateColliderInstance(out string path);
            var collider = instance.GetComponent<BoxCollider>();
            if (localX)
            {
                // The next source revision will equal this pre-existing override.
                collider.size = new Vector3(3, 1, 1);
                PrefabUtility.RecordPrefabInstancePropertyModifications(collider);
            }
            JObject applied = Apply(Token(Preview(Edit(instance, "m_Size", new JArray(2, 2, 2), "BoxCollider"))));
            Assert.IsTrue(applied.Value<bool>("success"), applied.ToString());
            SetSourceSize(path, 3);
            Assert.AreEqual(Vector3.one * 2, collider.size);
            collider.center = Vector3.up * 7;
            PrefabUtility.RecordPrefabInstancePropertyModifications(collider);
            JObject undone = Send(new JObject { ["action"] = "undo", ["receipt_id"] = applied["data"]["receipt_id"] });
            Assert.IsTrue(undone.Value<bool>("success"), undone.ToString());
            Assert.AreEqual(Vector3.one * 3, collider.size);
            Assert.IsTrue(EditorSceneManager.SaveScene(instance.scene, prefabFolder + "/" + instance.scene.name + ".unity"));
            collider = sceneFixture.ReopenSavedScene().GetRootGameObjects()[0].GetComponent<BoxCollider>();
            SetSourceSize(path, 4);
            Assert.AreEqual(new Vector3(localX ? 3 : 4, 4, 4), collider.size);
            Assert.AreEqual(Vector3.up * 7, collider.center);
            using var serialized = new SerializedObject(collider);
            Assert.AreEqual(localX, serialized.FindProperty("m_Size.x").prefabOverride);
            Assert.IsFalse(serialized.FindProperty("m_Size.y").prefabOverride);
            Assert.IsFalse(serialized.FindProperty("m_Size.z").prefabOverride);
        }

        [Test]
        public void ReceiptClearsExplicitOverridesWhenSourceMatchesAppliedValue()
        {
            var instance = CreateColliderInstance(out string path);
            var collider = instance.GetComponent<BoxCollider>();
            var applied = Apply(Token(Preview(Edit(instance, "m_Size", new JArray(2, 2, 2), "BoxCollider"))));
            Assert.IsTrue(applied.Value<bool>("success"), applied.ToString());
            var localModifications = PrefabUtility.GetPropertyModifications(instance);
            SetSourceSize(path, 2);
            PrefabUtility.SetPropertyModifications(instance, localModifications);
            using (var serialized = new SerializedObject(collider))
                Assert.IsTrue(serialized.FindProperty("m_Size.x").prefabOverride);
            var undone = Send(new JObject { ["action"] = "undo", ["receipt_id"] = applied["data"]["receipt_id"] });
            Assert.IsTrue(undone.Value<bool>("success"), undone.ToString());
            Assert.AreEqual(1, (int)undone["data"]["restored"]);
            Assert.AreEqual(Vector3.one * 2, collider.size);
            SetSourceSize(path, 3);
            Assert.AreEqual(Vector3.one * 3, collider.size);
        }

        [Test]
        public void ReceiptRejectsSourceOwnershipChangeEvenWhenAppliedValueStillMatches()
        {
            var instance = CreateColliderInstance(out _);
            JObject applied = Apply(Token(Preview(Edit(instance, "m_Size", new JArray(2, 2, 2), "BoxCollider"))));
            Assert.IsTrue(applied.Value<bool>("success"), applied.ToString());
            PrefabUtility.UnpackPrefabInstance(instance, PrefabUnpackMode.Completely, InteractionMode.AutomatedAction);
            JObject undo = Send(new JObject { ["action"] = "undo", ["receipt_id"] = applied["data"]["receipt_id"] });
            Assert.AreEqual("property_undo_conflict", (string)undo["code"], undo.ToString());
            Assert.IsNotEmpty((string)undo["data"]["remaining_receipt_id"]);
            Assert.AreEqual(Vector3.one * 2, instance.GetComponent<BoxCollider>().size);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ApplyPreservesOmittedOrExplicitUndoName(bool explicitDefault)
        {
            var target = Create("named-undo");
            JObject preview = Send(
                new JObject
                {
                    ["action"] = "preview",
                    ["edits"] = new JArray(Edit(target, "localScale", new JArray(2, 2, 2))),
                    ["undo_name"] = "Resize props",
                }
            );
            var request = new JObject { ["action"] = "apply", ["preview_id"] = Token(preview) };
            if (explicitDefault)
                request["undo_name"] = "MCP Scene Edits";
            JObject applied = Send(request);
            Assert.IsTrue(applied.Value<bool>("success"), applied.ToString());
            Assert.AreEqual(explicitDefault ? "MCP Scene Edits" : "Resize props", applied["data"].Value<string>("undo_name"));
            var restored = Send(new JObject { ["action"] = "undo", ["receipt_id"] = applied["data"]["receipt_id"] });
            Assert.IsTrue(restored.Value<bool>("success"), restored.ToString());
            Assert.AreEqual(Vector3.one, target.transform.localScale);
        }

        [Test]
        public void DirectNoOpsPreserveCleanSceneUndoGroupAndEarlierReceipt()
        {
            var target = Create("no-op");
            var applied = Apply(Token(Preview(Edit(target, "localScale", new JArray(2, 2, 2)))));
            Assert.IsTrue(applied.Value<bool>("success"), applied.ToString());
            var edit = Edit(target, "localPosition", new JArray(0, 0, 0));
            edit["expected_old"] = new JArray(0, 0, 0);
            var request = new JObject { ["action"] = "apply", ["edits"] = new JArray(edit) };
            sceneFixture.ClearDirtiness();
            int group = Undo.GetCurrentGroup();
            for (int i = 0; i < 32; i++)
            {
                var result = Send(request);
                Assert.IsTrue(result.Value<bool>("success"), result.ToString());
                Assert.AreEqual(0, (int)result["data"]["changed_count"]);
                Assert.AreEqual(1, (int)result["data"]["unchanged_count"]);
                Assert.IsNull((string)result["data"]["receipt_id"]);
                Assert.IsNull((int?)result["data"]["undo_group"]);
            }
            Assert.AreEqual(group, Undo.GetCurrentGroup());
            Assert.IsFalse(target.scene.isDirty);
            edit["expected_old"] = new JArray(1, 0, 0);
            var stale = Send(request);
            Assert.IsFalse(stale.Value<bool>("success"), stale.ToString());
            Assert.IsFalse(target.scene.isDirty);
            var undone = Send(new JObject { ["action"] = "undo", ["receipt_id"] = applied["data"]["receipt_id"] });
            Assert.IsTrue(undone.Value<bool>("success"), undone.ToString());
            Assert.AreEqual(Vector3.one, target.transform.localScale);
        }

        [Test]
        public void MixedPreviewDirtiesAndRetainsOnlyChangedFields()
        {
            var unchanged = Create("unchanged");
            CreateFixtureFolder();
            Assert.IsTrue(EditorSceneManager.SaveScene(unchanged.scene, prefabFolder + "/" + unchanged.scene.name + ".unity"));
            var otherScene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            try
            {
                var changed = new GameObject("changed");
                SceneManager.MoveGameObjectToScene(changed, otherScene);
                Assert.IsTrue(EditorSceneManager.SaveScene(otherScene, prefabFolder + "/Changed.unity"));
                Assert.IsFalse(unchanged.scene.isDirty);
                Assert.IsFalse(otherScene.isDirty);
                string token = Token(Preview(Edit(unchanged, "localPosition", new JArray(0, 0, 0)), Edit(changed, "localScale", new JArray(2, 2, 2))));
                var applied = Apply(token);
                Assert.IsTrue(applied.Value<bool>("success"), applied.ToString());
                Assert.IsFalse(unchanged.scene.isDirty);
                Assert.IsTrue(otherScene.isDirty);
                Assert.AreEqual(1, (int)applied["data"]["changed_count"]);
                Assert.AreEqual(1, (int)applied["data"]["unchanged_count"]);
                Assert.AreEqual(1, ((JArray)applied["data"]["edits"]).Count);
                Object.DestroyImmediate(unchanged);
                _objects.Remove(unchanged);
                var undone = Send(new JObject { ["action"] = "undo", ["receipt_id"] = applied["data"]["receipt_id"] });
                Assert.IsTrue(undone.Value<bool>("success"), undone.ToString());
                Assert.AreEqual(Vector3.one, changed.transform.localScale);
            }
            finally
            {
                EditorSceneManager.CloseScene(otherScene, true);
            }
        }

        [Test]
        public void ReceiptRestoresOneFieldWithoutRewindingLaterUserChanges()
        {
            var target = Create("field-undo");
            var result = Apply(Token(Preview(Edit(target, "localPosition", new JArray(1, 2, 3)))));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            target.transform.localScale = Vector3.one * 7;
            target.name = "Later name";
            var undo = Send(new JObject { ["action"] = "undo", ["receipt_id"] = result["data"]["receipt_id"] });
            Assert.IsTrue(undo.Value<bool>("success"), undo.ToString());
            Assert.AreEqual(Vector3.zero, target.transform.localPosition);
            Assert.AreEqual("Later name", target.name);
            Assert.AreEqual(Vector3.one * 7, target.transform.localScale);
            Undo.PerformUndo();
            Assert.AreEqual(new Vector3(1, 2, 3), target.transform.localPosition);
            Assert.AreEqual(Vector3.one * 7, target.transform.localScale);
        }

        [Test]
        public void MissingUndoTargetLeavesOnlyItsOriginalIdentityPending()
        {
            var missing = Create("A");
            var surviving = Create("B");
            var applied = Apply(Token(Preview(Edit(missing, "localPosition", new JArray(1, 0, 0)), Edit(surviving, "localPosition", new JArray(2, 0, 0)))));
            int missingId = missing.GetInstanceIDCompat();
            Object.DestroyImmediate(missing);
            _objects.Remove(missing);

            var partial = Send(new JObject { ["action"] = "undo", ["receipt_id"] = applied["data"]["receipt_id"] });
            Assert.AreEqual("property_undo_conflict", (string)partial["code"], partial.ToString());
            Assert.AreEqual(missingId, (int)partial["data"]["conflicts"][0]["target_id"]);
            Assert.AreEqual(surviving.GetInstanceIDCompat(), (int)partial["data"]["restored_fields"][0]["target_id"]);
            Assert.AreEqual(Vector3.zero, surviving.transform.localPosition);
            surviving.transform.localPosition = Vector3.right * 2;
            var retry = Send(new JObject { ["action"] = "undo", ["receipt_id"] = partial["data"]["remaining_receipt_id"] });
            Assert.AreEqual(0, (int)retry["data"]["restored"]);
            Assert.AreEqual(missingId, (int)retry["data"]["conflicts"][0]["target_id"]);
            Assert.AreEqual(Vector3.right * 2, surviving.transform.localPosition);
        }

        [Test]
        public void ConflictRetryOnlyRechecksOutstandingFields()
        {
            var target = Create("field-conflict");
            var applied = Apply(Token(Preview(Edit(target, "localPosition", new JArray(1, 0, 0)), Edit(target, "localScale", new JArray(2, 2, 2)))));
            target.transform.localScale = Vector3.one * 3;
            var partial = Send(new JObject { ["action"] = "undo", ["receipt_id"] = applied["data"]["receipt_id"] });
            Assert.AreEqual("property_undo_conflict", (string)partial["code"]);
            Assert.AreEqual(Vector3.zero, target.transform.localPosition);
            Assert.AreEqual(Vector3.one * 3, target.transform.localScale);
            target.transform.localPosition = Vector3.right;
            target.transform.localScale = Vector3.one * 2;
            var retried = Send(new JObject { ["action"] = "undo", ["receipt_id"] = partial["data"]["remaining_receipt_id"] });
            Assert.IsTrue(retried.Value<bool>("success"), retried.ToString());
            Assert.AreEqual(Vector3.one, target.transform.localScale);
            Assert.AreEqual(Vector3.right, target.transform.localPosition);
        }

        [Test]
        public void HundredsOfEditsApplyAndUndoAsOnePlan()
        {
            var edits = new JObject[300];
            for (int index = 0; index < edits.Length; index++)
                edits[index] = Edit(Create("bulk-" + index), "localPosition", new JArray(index + 1, 2, 3));
            string token = Token(Preview(edits));
            JObject applied = Apply(token);
            Assert.IsTrue(applied.Value<bool>("success"), applied.ToString());
            for (int index = 0; index < edits.Length; index++)
                Assert.AreEqual(new Vector3(index + 1, 2, 3), _objects[index].transform.localPosition);
            Undo.PerformUndo();
            foreach (GameObject go in _objects)
                Assert.AreEqual(Vector3.zero, go.transform.localPosition);
        }

        [TestCase(128, 1)]
        [TestCase(128, 64)]
        [TestCase(1024, 128)]
        [TestCase(1024, 64)]
        public void RepeatedMovesRetainCompactInstructions(int leaves, int changes)
        {
            GameObject root = Create("parent");
            GameObject parent = Create("parentB");
            parent.transform.SetParent(root.transform, false);
            GameObject group = Create("group");
            group.transform.SetParent(root.transform, false);
            for (int i = 0; i < leaves; i++)
                Create("leaf" + i).transform.SetParent(group.transform, false);
            var ops = new JArray();
            for (int i = 0; i < changes; i++)
                ops.Add(
                    new JObject
                    {
                        ["op"] = "reparent",
                        ["target"] = group.GetInstanceIDCompat(),
                        ["parent"] = (i % 2 == 0 ? parent : root).GetInstanceIDCompat(),
                    }
                );
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var res = Send(
                new JObject
                {
                    ["action"] = "preview_structure",
                    ["target"] = root.GetInstanceIDCompat(),
                    ["operations"] = ops,
                }
            );
            var time = watch.ElapsedMilliseconds;
            if ((leaves + 1) * changes > 131072)
            {
                Assert.IsFalse((bool)res["success"]);
                StringAssert.Contains("131072", res.ToString());
                Assert.AreSame(root.transform, group.transform.parent);
                return;
            }
            var token = Token(res);
            var cache = (IDictionary)
                typeof(ManageSceneEdits)
                    .Assembly.GetType("MCPForUnity.Editor.Tools.SceneEdits.SceneStructurePlans")
                    .GetField("Previews", BindingFlags.Static | BindingFlags.NonPublic)
                    .GetValue(null);
            var plan = cache[token];
            var stored = (JArray)plan.GetType().GetField("Operations", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(plan);
            var affected = (List<string[]>)plan.GetType().GetField("Affected", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(plan);
            Assert.AreEqual(changes, affected.Count);
            foreach (var ids in affected)
                Assert.AreSame(affected[0], ids);
            Assert.IsNull(stored[0]["affected_ids"]);
            Assert.IsTrue(JToken.DeepEquals(res["data"]["operations"], res["data"]["impact"]));
            Assert.AreEqual(leaves + 1, ((JArray)res["data"]["operations"][0]["affected_ids"]).Count);
            TestContext.Out.WriteLine("preview_ms=" + time + " retained_command_chars=" + stored.ToString(Newtonsoft.Json.Formatting.None).Length);
            Assert.IsTrue((bool)Send(new JObject { ["action"] = "apply_structure", ["preview_id"] = token })["success"]);
        }

        [Test]
        public void SceneCloseRetiresBothPreviewKindsAndFreesCapacity()
        {
            var active = SceneManager.GetActiveScene();
            var folder = "McpPreview_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", folder);
            prefabFolder = "Assets/" + folder;
            Assert.IsTrue(EditorSceneManager.SaveScene(active, prefabFolder + "/" + active.name + ".unity"));
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            string edit = null;
            var cache = (IDictionary)
                typeof(ManageSceneEdits)
                    .Assembly.GetType("MCPForUnity.Editor.Tools.SceneEdits.SceneStructurePlans")
                    .GetField("Previews", BindingFlags.Static | BindingFlags.NonPublic)
                    .GetValue(null);
            try
            {
                SceneManager.SetActiveScene(scene);
                var root = new GameObject("temporary");
                edit = Token(Preview(Edit(root, "localScale", new JArray(3, 3, 3))));
                var request = new JObject
                {
                    ["action"] = "preview_structure",
                    ["target"] = root.GetInstanceIDCompat(),
                    ["operations"] = new JArray(
                        new JObject
                        {
                            ["op"] = "create",
                            ["parent"] = root.GetInstanceIDCompat(),
                            ["temp_id"] = "$copy",
                            ["name"] = "copy",
                        }
                    ),
                };
                for (int i = 0; i < 32; i++)
                    Assert.IsNotEmpty(Token(Send(request)));
                Assert.AreEqual(32, cache.Count);
                StringAssert.Contains("capacity", Send(request).ToString());
            }
            finally
            {
                SceneManager.SetActiveScene(active);
                EditorSceneManager.CloseScene(scene, true);
            }
            Assert.IsFalse(Cache().Contains(edit));
            Assert.AreEqual(0, cache.Count);
        }

        [Test]
        public void ExpiredIdlePreviewIsReclaimedWithoutAnotherCommand()
        {
            string token = Token(Preview(Edit(Create("expiry"), "localScale", new JArray(2, 2, 2))));
            typeof(ManageSceneEdits)
                .GetMethod("PrunePreviews", BindingFlags.Static | BindingFlags.NonPublic)
                .Invoke(null, new object[] { double.MaxValue, null });
            Assert.IsFalse(Cache().Contains(token));
        }

        [Test]
        public void StructuralPlanSupportsLargeScopeAndHundredsOfOperations()
        {
            GameObject root = Create("bulk-structure");
            for (int index = 0; index < 300; index++)
                Create("existing-" + index).transform.SetParent(root.transform, false);
            var operations = new JArray();
            for (int index = 0; index < 100; index++)
                operations.Add(
                    new JObject
                    {
                        ["op"] = "create",
                        ["temp_id"] = "$node" + index,
                        ["name"] = "new-" + index,
                        ["parent"] = root.GetInstanceIDCompat(),
                    }
                );
            string token = Token(
                Send(
                    new JObject
                    {
                        ["action"] = "preview_structure",
                        ["target"] = root.GetInstanceIDCompat(),
                        ["operations"] = operations,
                    }
                )
            );
            JObject applied = Send(new JObject { ["action"] = "apply_structure", ["preview_id"] = token });
            Assert.IsTrue(applied.Value<bool>("success"), applied.ToString());
            Assert.AreEqual(400, root.transform.childCount);
            Undo.PerformUndo();
            Assert.AreEqual(300, root.transform.childCount);
        }

        [Test]
        public void Preview_DeterministicValuesWithoutSceneOrUndoMutation()
        {
            var go = Create("scene-edit-preview");
            go.transform.localPosition = new Vector3(1, 2, 3);
            int undo = Undo.GetCurrentGroup();
            bool dirty = go.scene.isDirty;
            var request = Edit(go, "localPosition", new JArray(4, 5, 6));
            var first = Preview(request);
            var second = Preview(request);
            Token(first);
            Token(second);
            Assert.IsTrue(JToken.DeepEquals(first["data"]["edits"], second["data"]["edits"]));
            Assert.AreEqual(new Vector3(1, 2, 3), go.transform.localPosition);
            Assert.AreEqual(undo, Undo.GetCurrentGroup());
            Assert.AreEqual(dirty, go.scene.isDirty);
            Assert.AreEqual(JTokenType.Integer, first["data"]["edits"][0]["scene_handle"].Type);
            Assert.AreEqual("m_LocalPosition", first["data"]["edits"][0].Value<string>("property"));
            CollectionAssert.AreEqual(new[] { 1f, 2f, 3f }, first["data"]["edits"][0]["before"].ToObject<float[]>());
        }

        [Test]
        public void TriggerLabelBindsOnlyOneFieldThroughPreviewApplyAndReceiptUndo()
        {
            var go = Create("sparse-trigger-edit");
            var box = go.AddComponent<BoxCollider>();
            box.size = new Vector3(3, 4, 5);
            box.center = new Vector3(1, 2, 3);
            var preview = Preview(Edit(go, "isTrigger", true, "BoxCollider"));
            string token = Token(preview);
            var edits = (JArray)preview["data"]["edits"];
            Assert.AreEqual(1, edits.Count);
            Assert.AreEqual("isTrigger", (string)edits[0]["requested_property"]);
            Assert.AreEqual("m_IsTrigger", (string)edits[0]["property"]);
            Assert.IsFalse((bool)edits[0]["before"]);
            Assert.IsTrue((bool)edits[0]["after"]);
            Assert.IsFalse(box.isTrigger);

            var applied = Apply(token);
            Assert.IsTrue(applied.Value<bool>("success"), applied.ToString());
            Assert.IsTrue(JToken.DeepEquals(edits, applied["data"]["edits"]));
            Assert.IsTrue(box.isTrigger);
            Assert.AreEqual(new Vector3(3, 4, 5), box.size);
            Assert.AreEqual(new Vector3(1, 2, 3), box.center);
            box.size = new Vector3(6, 7, 8);
            var undo = Send(new JObject { ["action"] = "undo", ["receipt_id"] = applied["data"]["receipt_id"] });
            Assert.IsTrue(undo.Value<bool>("success"), undo.ToString());
            Assert.AreEqual("m_IsTrigger", (string)undo["data"]["restored_fields"][0]["property"]);
            Assert.IsFalse(box.isTrigger);
            Assert.AreEqual(new Vector3(6, 7, 8), box.size);
            Assert.AreEqual(new Vector3(1, 2, 3), box.center);
        }

        [TestCase(typeof(Rigidbody), "uSe Gravity", "m_UseGravity")]
        [TestCase(typeof(CapsuleCollider), "IS TRIGGER", "m_IsTrigger")]
        [TestCase(typeof(SphereCollider), " Enabled ", "m_Enabled")]
        [TestCase(typeof(BoxCollider), "m_IsTrigger", "m_IsTrigger")]
        public void SupportedFieldSpellingsResolveOnSelectedComponent(Type type, string spelling, string canonical)
        {
            var go = Create("scene-edit-label");
            var component = go.AddComponent(type);
            using var serialized = new SerializedObject(component);
            using var field = serialized.FindProperty(canonical);
            bool before = field.boolValue;
            foreach (string name in new[] { spelling, field.displayName })
            {
                var preview = Preview(Edit(go, name, !before, type.Name));
                Token(preview);
                Assert.AreEqual(canonical, (string)preview["data"]["edits"][0]["property"]);
                Assert.AreEqual(name, (string)preview["data"]["edits"][0]["requested_property"]);
            }
        }

        [Test]
        public void UnlistedFieldsAndDuplicateSpellingsRejectTheEntirePreview()
        {
            var go = Create("scene-edit-unsupported-label");
            var box = go.AddComponent<BoxCollider>();
            var edit = Edit(go, "isTrigger", true, "BoxCollider");
            foreach (string property in new[] { " m_IsTrigger ", "material", "m_Material", "radius", "m_Size.x", "trigger", "is_Trigger" })
                Assert.IsFalse(Preview(edit, Edit(go, property, false, "BoxCollider")).Value<bool>("success"), property);
            Assert.IsFalse(box.isTrigger);
            Assert.AreEqual(0, Cache().Count);
        }

        [Test]
        public void LabelMatchingUsesCanonicalUnicodeAndRejectsAmbiguityAcrossPaths()
        {
            var names = new[] { ("first", "Café"), ("first", "Café") };
            Assert.AreEqual("first", SceneEditValues.MatchPropertyLabel("CAFE\u0301", names));
            Assert.IsNull(SceneEditValues.MatchPropertyLabel("Cafe", names));
            Assert.Throws<ArgumentException>(() => SceneEditValues.MatchPropertyLabel("Café", new[] { ("first", "CAFE\u0301"), ("second", "Café") }));
        }

        [Test]
        public void Apply_MultipleComponentsAndObjects_RestoredByOneUndo()
        {
            var first = Create("scene-edit-a");
            var second = Create("scene-edit-b");
            var collider = second.AddComponent<BoxCollider>();
            string token = Token(
                Preview(
                    Edit(first, "localPosition", new JArray(1, 2, 3)),
                    Edit(first, "localScale", new JArray(2, 2, 2)),
                    Edit(second, "m_IsTrigger", true, "BoxCollider")
                )
            );
            JObject result = Apply(token);
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(new Vector3(1, 2, 3), first.transform.localPosition);
            Assert.AreEqual(new Vector3(2, 2, 2), first.transform.localScale);
            Assert.IsTrue(collider.isTrigger);
            Undo.PerformUndo();
            Assert.AreEqual(Vector3.zero, first.transform.localPosition);
            Assert.AreEqual(Vector3.one, first.transform.localScale);
            Assert.IsFalse(collider.isTrigger);
            Assert.IsFalse(Apply(token).Value<bool>("success"));
        }

        [Test]
        public void DriftOnLaterTarget_RejectsEntirePlanAndConsumesToken()
        {
            var first = Create("scene-edit-a");
            var second = Create("scene-edit-b");
            string token = Token(Preview(Edit(first, "localPosition", new JArray(1, 0, 0)), Edit(second, "localScale", new JArray(2, 2, 2))));
            second.transform.localScale = new Vector3(3, 3, 3);
            int undo = Undo.GetCurrentGroup();
            JObject rejected = Apply(token);
            Assert.IsFalse(rejected.Value<bool>("success"));
            Assert.AreEqual(Vector3.zero, first.transform.localPosition);
            Assert.AreEqual(new Vector3(3, 3, 3), second.transform.localScale);
            Assert.AreEqual(undo, Undo.GetCurrentGroup());
            Assert.IsFalse(Apply(token).Value<bool>("success"));
        }

        [Test]
        public void ExpiredPreview_RejectsWithoutMutation()
        {
            var go = Create("scene-edit-expired");
            string token = Token(Preview(Edit(go, "localPosition", new JArray(5, 0, 0))));
            object plan = Cache()[token];
            plan.GetType().GetField("ExpiresAt", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(plan, -1d);
            Assert.IsFalse(Apply(token).Value<bool>("success"));
            Assert.AreEqual(Vector3.zero, go.transform.localPosition);
            Assert.IsFalse(Cache().Contains(token));
        }

        [Test]
        public void AmbiguousNameOrComponents_RequireExplicitSelection()
        {
            var first = Create("scene-edit-duplicate");
            Create(first.name);
            var edit = Edit(first, "localPosition", new JArray(1, 2, 3));
            edit["target"] = first.name;
            edit["search_method"] = "by_name";
            Assert.IsFalse(Preview(edit).Value<bool>("success"));
            first.AddComponent<BoxCollider>();
            var second = first.AddComponent<BoxCollider>();
            edit = Edit(first, "m_IsTrigger", true, "BoxCollider");
            Assert.IsFalse(Preview(edit).Value<bool>("success"));
            edit["component_index"] = 1;
            Assert.IsTrue(Apply(Token(Preview(edit))).Value<bool>("success"));
            Assert.IsTrue(second.isTrigger);
            Assert.IsFalse(first.GetComponent<BoxCollider>().isTrigger);
        }

        [TestCase("m_Father")]
        [TestCase("m_GameObject")]
        [TestCase("position")]
        [TestCase("m_LocalPosition.x")]
        public void UnsupportedProperties_FailBeforeAnyApply(string property)
        {
            var go = Create("scene-edit-invalid");
            var good = Edit(go, "localPosition", new JArray(1, 2, 3));
            good["expected_old"] = new JArray(0, 0, 0);
            var bad = Edit(go, property, 1);
            bad["expected_old"] = 0;
            var result = Send(new JObject { ["action"] = "apply", ["edits"] = new JArray(good, bad) });
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.AreEqual(Vector3.zero, go.transform.localPosition);
        }

        [Test]
        public void DirectApply_RejectsDistinctTinyFloatBeforeApplyingOtherEdits()
        {
            var go = Create("scene-edit-tiny");
            go.transform.localPosition = new Vector3(1e-15f, 0, 0);
            var scale = Edit(go, "localScale", new JArray(3, 3, 3));
            scale["expected_old"] = new JArray(1, 1, 1);
            var position = Edit(go, "localPosition", new JArray(4, 5, 6));
            position["expected_old"] = new JArray(2e-15, 0, 0);
            var request = new JObject { ["action"] = "apply", ["edits"] = new JArray(scale, position) };
            var result = Send(request);
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("expected_old drift", result.ToString());
            Assert.AreEqual(1e-15f, go.transform.localPosition.x);
            Assert.AreEqual(Vector3.one, go.transform.localScale);

            position["expected_old"] = new JArray(1e-15, 0, 0);
            result = Send(request);
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(new Vector3(4, 5, 6), go.transform.localPosition);
            Assert.AreEqual(Vector3.one * 3, go.transform.localScale);
        }

        [Test]
        public void DirectApply_RequiresExpectedOldAndRejectsMismatch()
        {
            var go = Create("scene-edit-expected");
            var edit = Edit(go, "localPosition", new JArray(1, 2, 3));
            var request = new JObject { ["action"] = "apply", ["edits"] = new JArray(edit) };
            Assert.IsFalse(Send(request).Value<bool>("success"));
            ((JObject)request["edits"][0])["expected_old"] = new JArray(9, 9, 9);
            Assert.IsFalse(Send(request).Value<bool>("success"));
            Assert.AreEqual(Vector3.zero, go.transform.localPosition);
            ((JObject)request["edits"][0])["expected_old"] = new JArray(0, 0, 0);
            Assert.IsTrue(Send(request).Value<bool>("success"));
            Assert.AreEqual(new Vector3(1, 2, 3), go.transform.localPosition);
        }

        [Test]
        public void DuplicateAliasesAndNonfiniteValues_RejectWithoutMutation()
        {
            var go = Create("scene-edit-bounds");
            Assert.IsFalse(Preview(Edit(go, "localPosition", new JArray(1, 2, 3)), Edit(go, "m_LocalPosition", new JArray(3, 2, 1))).Value<bool>("success"));
            Assert.IsFalse(Preview(Edit(go, "localPosition", new JArray(float.NaN, 0, 0))).Value<bool>("success"));
            Assert.IsFalse(Preview(Edit(go, "localRotation", new JArray(0, 0, 0, 0))).Value<bool>("success"));
            Assert.AreEqual(Vector3.zero, go.transform.localPosition);
        }

        [Test]
        public void SupportedWriteFailure_CompensatesEarlierWrites()
        {
            var go = Create("scene-edit-compensation");
            string token = Token(Preview(Edit(go, "localPosition", new JArray(1, 2, 3)), Edit(go, "localScale", new JArray(2, 2, 2))));
            object plan = Cache()[token];
            var edits = (IList)plan.GetType().GetField("Edits", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(plan);
            // Inject a write-time codec failure after production prevalidation. This exercises
            // real Undo compensation without adding a production fault-injection API.
            object later = edits[1];
            later.GetType().GetField("After", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(later, new JArray("invalid", 2, 2));
            var method = typeof(ManageSceneEdits).GetMethod("Apply", BindingFlags.Static | BindingFlags.NonPublic);
            JObject result = JObject.FromObject(method.Invoke(null, new[] { plan, "Scene edit failure", true }));
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.IsTrue(result["data"].Value<bool>("rollback_verified"), result.ToString());
            Assert.AreEqual(Vector3.zero, go.transform.localPosition);
            Assert.AreEqual(Vector3.one, go.transform.localScale);
        }
    }
}

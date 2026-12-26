using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Tools.Physics;
using MCPForUnity.Runtime.Helpers;
using MCPForUnityTests.Editor.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
#if UNITY_6000_0_OR_NEWER
using Material3D = UnityEngine.PhysicsMaterial;
using Combine3D = UnityEngine.PhysicsMaterialCombine;
#else
using Material3D = UnityEngine.PhysicMaterial;
using Combine3D = UnityEngine.PhysicMaterialCombine;
#endif

namespace MCPForUnityTests.Editor.Tools
{
    // Authored native regressions. This audit compiles them without launching the Editor.
    [Parallelizable(ParallelScope.None)]
    public class PhysicsMaterialIntegrityTests
    {
        private readonly PrefabTestSceneFixture sceneFixture = new PrefabTestSceneFixture();
        private string assetRoot;
        private bool ownsAssetRoot;
        private List<GameObject> ownedObjects;

        [SetUp]
        public void SetUp()
        {
            assetRoot = "Assets/__McpPhysicsMaterialIntegrity_" + Guid.NewGuid().ToString("N");
            ownsAssetRoot = false;
            ownedObjects = new List<GameObject>();
            sceneFixture.PrepareRunnerBootstrap();
            sceneFixture.Create("McpPhysicsMaterial_", Guid.NewGuid().ToString("N"));
            Assert.IsFalse(AssetDatabase.IsValidFolder(assetRoot), "Unique owned root must not already exist.");
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                try
                {
                    foreach (var gameObject in ownedObjects)
                        if (gameObject != null)
                            UnityEngine.Object.DestroyImmediate(gameObject);
                }
                finally
                {
                    if (ownsAssetRoot)
                    {
                        Assert.IsTrue(assetRoot.StartsWith("Assets/__McpPhysicsMaterialIntegrity_", StringComparison.Ordinal));
                        Assert.IsTrue(AssetDatabase.DeleteAsset(assetRoot), "Delete only the exact folder created by this fixture.");
                        ownsAssetRoot = false;
                    }
                }
            }
            finally
            {
                try
                {
                    sceneFixture.Close();
                }
                finally
                {
                    sceneFixture.RestoreRunnerBootstrap();
                }
            }
        }

        private void EnsureOwnedRoot()
        {
            if (ownsAssetRoot)
                return;
            string leaf = assetRoot.Substring("Assets/".Length);
            string guid = AssetDatabase.CreateFolder("Assets", leaf);
            ownsAssetRoot = !string.IsNullOrEmpty(guid);
            Assert.IsTrue(ownsAssetRoot, "Capture successful ownership before later assertions.");
        }

        private static JObject Call(JObject parameters) => JObject.FromObject(ManagePhysics.HandleCommand(parameters));

        [TestCase("3d", "friction")]
        [TestCase("2d", "dynamic_friction")]
        [TestCase("2d", "staticFriction")]
        [TestCase("2d", "friction_combine")]
        [TestCase("2d", "bounceCombine")]
        public void MaterialRefusesUnappliedFieldsBeforeCreationOrConfiguration(string dimension, string field)
        {
            EnsureOwnedRoot();
            var request = new JObject
            {
                ["dimension"] = dimension,
                ["path"] = assetRoot + "/Nested",
                ["name"] = "Fixture",
                [field] = 0,
            };
            foreach (var action in new[] { "create_physics_material", "configure_physics_material" })
            {
                request["action"] = action;
                var response = Call(request);
                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                StringAssert.Contains("does not apply", response.Value<string>("error"));
                Assert.IsFalse(AssetDatabase.IsValidFolder(assetRoot + "/Nested"));
            }
        }

        [TestCase("3d", ".physicMaterial", false)]
        [TestCase("3d", ".physicMaterial", true)]
        [TestCase("2d", ".physicsMaterial2D", false)]
        [TestCase("2d", ".physicsMaterial2D", true)]
        public void CreateMaterial_RejectsUnimportedOccupant(string dimension, string extension, bool orphanMeta)
        {
            EnsureOwnedRoot();
            string path = assetRoot + "/Fixture" + extension;
            string occupied = orphanMeta ? path + ".meta" : path;
            byte[] bytes = { 10, 20, 30, 40 };
            File.WriteAllBytes(occupied, bytes);
            try
            {
                JObject result = Call(
                    new JObject
                    {
                        ["action"] = "create_physics_material",
                        ["name"] = "Fixture",
                        ["path"] = assetRoot,
                        ["dimension"] = dimension,
                    }
                );
                Assert.IsFalse(result.Value<bool>("success"), result.ToString());
                StringAssert.Contains("already exists", result.Value<string>("error"));
                CollectionAssert.AreEqual(bytes, File.ReadAllBytes(occupied));
                Assert.IsFalse(File.Exists(orphanMeta ? path : path + ".meta"));
            }
            finally
            {
                File.Delete(occupied);
            }
        }

        [TestCase("3d", "dynamicFriction", 0.6f)]
        [TestCase("2d", "friction", 0.4f)]
        public void NativeMaterialObservation_ReturnsCompleteRetainedValue(string dimension, string property, float expected)
        {
            UnityEngine.Object material = CreateMaterial(dimension);
            if (material is PhysicsMaterial2D twoD)
                twoD.friction = expected;
            JObject report = PhysicsValidationOps.ObserveAsset(material, new[] { property });
            Assert.AreEqual("passed", report.Value<string>("status"), report.ToString());
            Assert.IsTrue(report.Value<bool>("complete"));
            Assert.AreEqual(expected, report["observed_values"][property].Value<float>());
        }

        private UnityEngine.Object CreateMaterial(string dimension)
        {
            EnsureOwnedRoot();
            var result = Call(
                new JObject
                {
                    ["action"] = "create_physics_material",
                    ["name"] = "Fixture",
                    ["dimension"] = dimension,
                    ["path"] = assetRoot,
                }
            );
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            string path = result["data"].Value<string>("path");
            var material = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(path);
            Assert.IsNotNull(material);
            Assert.IsTrue(EditorUtility.IsPersistent(material));
            return material;
        }

        private GameObject NewObject(string name)
        {
            var gameObject = new GameObject(name);
            ownedObjects.Add(gameObject);
            return gameObject;
        }

        private static JObject Configure(UnityEngine.Object material, string dimension, JObject properties) =>
            new JObject
            {
                ["action"] = "configure_physics_material",
                ["path"] = AssetDatabase.GetAssetPath(material),
                ["dimension"] = dimension,
                ["properties"] = properties,
            };

        private static JObject Assign(UnityEngine.Object material, JToken target, string method = null, int? index = null)
        {
            var parameters = new JObject
            {
                ["action"] = "assign_physics_material",
                ["material_path"] = AssetDatabase.GetAssetPath(material),
                ["target"] = target,
            };
            if (method != null)
                parameters["search_method"] = method;
            if (index.HasValue)
                parameters["component_index"] = index.Value;
            return parameters;
        }

        private static JObject Snapshot(UnityEngine.Object material)
        {
            if (material is Material3D m)
                return new JObject
                {
                    ["dynamic"] = m.dynamicFriction,
                    ["static"] = m.staticFriction,
                    ["bounce"] = m.bounciness,
                    ["frictionCombine"] = (int)m.frictionCombine,
                    ["bounceCombine"] = (int)m.bounceCombine,
                };
            var m2 = (PhysicsMaterial2D)material;
            return new JObject { ["friction"] = m2.friction, ["bounce"] = m2.bounciness };
        }

        [TestCase("bad")]
        [TestCase("null")]
        public void InvalidDimensionDoesNotCreateFolders(string dimension)
        {
            var parameters = new JObject
            {
                ["action"] = "create_physics_material",
                ["name"] = "Fixture",
                ["path"] = assetRoot + "/Nested",
                ["dimension"] = dimension == "null" ? JValue.CreateNull() : new JValue(dimension),
            };
            var result = Call(parameters);
            // If the regression creates this previously absent unique root, retain exact cleanup ownership.
            ownsAssetRoot = AssetDatabase.IsValidFolder(assetRoot);
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.IsFalse(AssetDatabase.IsValidFolder(assetRoot));
            Assert.IsFalse(AssetDatabase.IsValidFolder(assetRoot + "/Nested"));
        }

        [TestCase("3d", "friction_combine")]
        [TestCase("3d", "bounce_combine")]
        [TestCase("3d", "static_friction")]
        [TestCase("3d", "bounciness")]
        [TestCase("2d", "bounciness")]
        public void LateInvalidPropertyPreservesWholeMaterial(string dimension, string invalidKey)
        {
            var material = CreateMaterial(dimension);
            var before = Snapshot(material);
            string path = AssetDatabase.GetAssetPath(material);
            byte[] bytes = File.ReadAllBytes(path);
            bool dirty = EditorUtility.IsDirty(material);
            var properties = new JObject { [dimension == "3d" ? "dynamic_friction" : "friction"] = 0.2, [invalidKey] = "bad" };
            var result = Call(Configure(material, dimension, properties));
            Assert.IsFalse(result.Value<bool>("success"));
            StringAssert.Contains(invalidKey, result.Value<string>("error"));
            Assert.IsTrue(JToken.DeepEquals(before, Snapshot(material)), "No earlier setter may run before all conversions succeed.");
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
            Assert.AreEqual(dirty, EditorUtility.IsDirty(material));
        }

        [TestCase("friction_combine", "typo")]
        [TestCase("bounce_combine", "typo")]
        [TestCase("friction_combine", "Maximum, Maximum")]
        [TestCase("friction_combine", 99)]
        [TestCase("bounce_combine", 99)]
        public void InvalidCombineCreatesNothingAndPermitsCorrectedRetry(string field, object invalid)
        {
            var request = new JObject
            {
                ["action"] = "create_physics_material",
                ["name"] = "Retry",
                ["path"] = assetRoot + "/Nested",
                [field] = JToken.FromObject(invalid),
            };
            var refused = Call(request);
            ownsAssetRoot = AssetDatabase.IsValidFolder(assetRoot);
            Assert.IsFalse(refused.Value<bool>("success"), refused.ToString());
            StringAssert.Contains(field, refused.Value<string>("error"));
            Assert.IsFalse(Directory.Exists(assetRoot));
            Assert.IsFalse(File.Exists(assetRoot + ".meta"));
            request[field] = "Maximum";
            var success = Call(request);
            ownsAssetRoot = AssetDatabase.IsValidFolder(assetRoot);
            Assert.IsTrue(success.Value<bool>("success"), success.ToString());
            string path = success["data"].Value<string>("path");
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            var saved = AssetDatabase.LoadAssetAtPath<Material3D>(path);
            Assert.AreEqual(Combine3D.Maximum, field == "friction_combine" ? saved.frictionCombine : saved.bounceCombine);
        }

        [TestCase(1.0, true)]
        [TestCase(99.0, false)]
        public void ConfigureChecksDefinedNumericCombineWithoutChangingValidCompatibility(double mode, bool accepted)
        {
            var material = (Material3D)CreateMaterial("3d");
            var before = Snapshot(material);
            var response = Call(Configure(material, "3d", new JObject { ["friction_combine"] = mode }));
            Assert.AreEqual(accepted, response.Value<bool>("success"), response.ToString());
            if (accepted)
                Assert.AreEqual((Combine3D)1, material.frictionCombine);
            else
                Assert.IsTrue(JToken.DeepEquals(before, Snapshot(material)));
        }

        [Test]
        public void NullScalarPreservesMaterial()
        {
            var material = CreateMaterial("2d");
            var before = Snapshot(material);
            var result = Call(Configure(material, "2d", new JObject { ["friction"] = JValue.CreateNull() }));
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.IsTrue(JToken.DeepEquals(before, Snapshot(material)));
        }

        [TestCase("3d", "staticFriction")]
        [TestCase("2d", "friction")]
        public void BooleanScalarIsRejectedWithoutMutation(string dimension, string property)
        {
            var material = CreateMaterial(dimension);
            var before = Snapshot(material);
            var result = Call(Configure(material, dimension, new JObject { [property] = false }));
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.IsTrue(JToken.DeepEquals(before, Snapshot(material)));
        }

        [TestCase("3d", "dynamic_friction", "dynamicFriction")]
        [TestCase("3d", "frictionCombine", "friction_combine")]
        [TestCase("2d", "friction", "FRICTION")]
        public void DuplicateMaterialFieldsPreserveValuesAndBytes(string dimension, string key, string alias)
        {
            var material = CreateMaterial(dimension);
            var before = Snapshot(material);
            int dirty = EditorUtility.GetDirtyCount(material);
            string path = AssetDatabase.GetAssetPath(material);
            var bytes = File.ReadAllBytes(path);
            foreach (var (first, second) in new[] { (key, alias), (alias, key) })
            {
                var result = Call(
                    Configure(
                        material,
                        dimension,
                        new JObject
                        {
                            ["bounciness"] = 0.5f,
                            [first] = 0,
                            [second] = 1,
                        }
                    )
                );
                Assert.IsFalse(result.Value<bool>("success"), result.ToString());
                StringAssert.Contains(first, result.Value<string>("error"));
                StringAssert.Contains(second, result.Value<string>("error"));
                Assert.IsTrue(JToken.DeepEquals(before, Snapshot(material)));
                Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(material));
                CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
            }
        }

        [Test]
        public void ValidAliasesPreserveSuccessfulOrderAndScalarForms()
        {
            var material = (Material3D)CreateMaterial("3d");
            var result = Call(
                Configure(
                    material,
                    "3D",
                    new JObject
                    {
                        ["dynamic_friction"] = 0.3,
                        ["staticFriction"] = "0",
                        ["bounciness"] = 0.25,
                        ["frictionCombine"] = "multiply",
                    }
                )
            );
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(0.3f, material.dynamicFriction);
            Assert.AreEqual(0, material.staticFriction);
            Assert.AreEqual(0.25f, material.bounciness);
            Assert.AreEqual(Combine3D.Multiply, material.frictionCombine);
            CollectionAssert.AreEqual(
                new[] { "dynamicFriction", "staticFriction", "bounciness", "frictionCombine" },
                result["data"]["changed"].ToObject<string[]>()
            );
        }

        [TestCase("3d")]
        [TestCase("2d")]
        public void DuplicateCreatePreservesPersistentAsset(string dimension)
        {
            var material = CreateMaterial(dimension);
            string path = AssetDatabase.GetAssetPath(material);
            string guid = AssetDatabase.AssetPathToGUID(path);
            var before = Snapshot(material);
            var result = Call(
                new JObject
                {
                    ["action"] = "create_physics_material",
                    ["name"] = "Fixture",
                    ["dimension"] = dimension,
                    ["path"] = assetRoot,
                    ["bounciness"] = 0.8,
                }
            );
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.AreSame(material, AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(path));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));
            Assert.IsTrue(JToken.DeepEquals(before, Snapshot(material)));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void OmittedSelectorAssignsIdInsteadOfNumericName(bool integerTarget)
        {
            var material = (Material3D)CreateMaterial("3d");
            var wanted = NewObject("__McpMaterialWanted_" + Guid.NewGuid().ToString("N"));
            var collider = wanted.AddComponent<BoxCollider>();
            var named = NewObject(wanted.GetInstanceIDCompat().ToString());
            var other = named.AddComponent<BoxCollider>();
            JToken target = integerTarget ? new JValue(wanted.GetInstanceIDCompat()) : new JValue(wanted.GetInstanceIDCompat().ToString());
            var result = Call(Assign(material, target));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreSame(material, collider.sharedMaterial);
            Assert.IsNull(other.sharedMaterial);
        }

        [Test]
        public void ExplicitNumericNameRemainsNameLookup()
        {
            var material = (Material3D)CreateMaterial("3d");
            var byId = NewObject("__McpMaterialById_" + Guid.NewGuid().ToString("N"));
            var original = byId.AddComponent<BoxCollider>();
            var byName = NewObject(byId.GetInstanceIDCompat().ToString());
            var named = byName.AddComponent<BoxCollider>();
            if (GameObjectLookup.FindByTarget(new JValue(byName.name), "by_name") != byName)
                Assert.Ignore("Explicit numeric-name control requires no preexisting scene object with the same name.");
            var result = Call(Assign(material, byName.name, "by_name"));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreSame(material, named.sharedMaterial);
            Assert.IsNull(original.sharedMaterial);
        }

        [Test]
        public void ExplicitPathAndIndexAssignExactSecondCollider()
        {
            var material = (PhysicsMaterial2D)CreateMaterial("2d");
            var parent = NewObject("__McpMaterialParent_" + Guid.NewGuid().ToString("N"));
            var child = NewObject("Child");
            child.transform.SetParent(parent.transform);
            var first = child.AddComponent<BoxCollider2D>();
            var second = child.AddComponent<BoxCollider2D>();
            var parameters = Assign(material, parent.name + "/Child", "by_path", 1);
            parameters["collider_type"] = "BoxCollider2D";
            var result = Call(parameters);
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.IsNull(first.sharedMaterial);
            Assert.AreSame(material, second.sharedMaterial);
        }

        [Test]
        public void InactiveInferredIdDoesNotFallBackToActiveNumericName()
        {
            var material = (Material3D)CreateMaterial("3d");
            var inactive = NewObject("__McpMaterialInactive_" + Guid.NewGuid().ToString("N"));
            var first = inactive.AddComponent<BoxCollider>();
            inactive.SetActive(false);
            var other = NewObject(inactive.GetInstanceIDCompat().ToString()).AddComponent<BoxCollider>();
            var result = Call(Assign(material, inactive.GetInstanceIDCompat()));
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.IsNull(first.sharedMaterial);
            Assert.IsNull(other.sharedMaterial);
        }

        [TestCase(-1)]
        [TestCase(1)]
        public void InvalidColliderIndexDoesNotAssign(int index)
        {
            var material = (Material3D)CreateMaterial("3d");
            var gameObject = NewObject("__McpMaterialIndex_" + Guid.NewGuid().ToString("N"));
            var collider = gameObject.AddComponent<BoxCollider>();
            var result = Call(Assign(material, gameObject.GetInstanceIDCompat(), "by_id", index));
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.IsNull(collider.sharedMaterial);
        }
    }
}

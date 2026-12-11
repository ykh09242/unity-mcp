using System;
using System.IO;
using System.Linq;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Tools.Animation;
using MCPForUnity.Editor.Tools.Capabilities;
using MCPForUnity.Editor.Tools.Graphics;
using MCPForUnity.Editor.Tools.Vfx;
using MCPForUnity.Runtime.Helpers;
using MCPForUnityTests.Editor.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace MCPForUnityTests.Editor.Tools
{
    [Parallelizable(ParallelScope.None)]
    public class SingleObjectSelectorTests
    {
        private readonly PrefabTestSceneFixture fixture = new();
        private Scene scene;
        private Scene otherScene;
        private GameObject first;
        private GameObject second;
        private string root;
        private string folder;
        private string folderGuid;

        [TestCase("2147483648")]
        [TestCase("{find:2147483648}")]
        [TestCase("{find:false}")]
        [TestCase("{find:[]}")]
        [TestCase("[]")]
        public void ParticleCreateRefusesNonscalarSelectorsBeforeCreatingRoots(string json)
        {
            int roots = scene.rootCount;
            bool dirty = scene.isDirty;
            var result = JObject.FromObject(ManageVFX.HandleCommand(new JObject { ["action"] = "particle_create", ["target"] = JToken.Parse(json) }));
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(roots, scene.rootCount);
            Assert.AreEqual(dirty, scene.isDirty);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void OutOfRangeIntegersRequireAnExplicitNameMethod(bool nested)
        {
            var named = new GameObject("2147483648");
            try
            {
                JToken selector = nested ? (JToken)new JObject { ["find"] = 2147483648L } : new JValue(2147483648L);
                Assert.IsNull(GameObjectLookup.FindMutationTarget(selector, null));
                Assert.AreSame(named, GameObjectLookup.FindMutationTarget(selector, "by_name"));
                var call = new JObject { ["action"] = "particle_create", ["target"] = selector };
                Assert.IsFalse(JObject.FromObject(ManageVFX.HandleCommand(call)).Value<bool>("success"));
                Assert.IsNull(named.GetComponent<ParticleSystem>());
                call["searchMethod"] = "by_name";
                Assert.IsTrue(JObject.FromObject(ManageVFX.HandleCommand(call)).Value<bool>("success"));
                Assert.IsNotNull(named.GetComponent<ParticleSystem>());
            }
            finally
            {
                Object.DestroyImmediate(named);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ParticleOuterMethod(bool objectShaped)
        {
            var named = new GameObject("Player");
            var tagged = new GameObject("DecemberTagged");
            tagged.tag = "Player";
            try
            {
                JToken selector = objectShaped ? (JToken)new JObject { ["find"] = "Player" } : new JValue("Player");
                var result = JObject.FromObject(
                    ManageVFX.HandleCommand(
                        new JObject
                        {
                            ["action"] = "particle_create",
                            ["target"] = selector,
                            ["searchMethod"] = "by_tag",
                        }
                    )
                );
                Assert.IsTrue(result.Value<bool>("success"), result.ToString());
                Assert.IsTrue(
                    tagged.GetComponent<ParticleSystem>() != null && named.GetComponent<ParticleSystem>() == null,
                    "named=" + (named.GetComponent<ParticleSystem>() != null) + ",tagged=" + (tagged.GetComponent<ParticleSystem>() != null)
                );
            }
            finally
            {
                Object.DestroyImmediate(named);
                Object.DestroyImmediate(tagged);
            }
        }

        [Test]
        public void ComponentAndRigidbodyWritesPreserveSelectorTypes()
        {
            var literal = new GameObject("False");
            var numeric = new GameObject("2147483648");
            try
            {
                var collider = literal.AddComponent<BoxCollider>();
                var body = numeric.AddComponent<Rigidbody>();
                var remove = new JObject
                {
                    ["action"] = "remove",
                    ["componentType"] = "UnityEngine.BoxCollider",
                    ["target"] = new JObject { ["find"] = false, ["method"] = "by_path" },
                };
                Assert.IsFalse(JObject.FromObject(MCPForUnity.Editor.Tools.ManageComponents.HandleCommand(remove)).Value<bool>("success"));
                Assert.IsNotNull(collider);
                remove["target"]["find"] = "False";
                Assert.IsTrue(JObject.FromObject(MCPForUnity.Editor.Tools.ManageComponents.HandleCommand(remove)).Value<bool>("success"));
                Assert.IsTrue(collider == null);
                var config = new JObject
                {
                    ["action"] = "configure_rigidbody",
                    ["target"] = 2147483648L,
                    ["properties"] = new JObject { ["mass"] = 13 },
                };
                Assert.IsFalse(JObject.FromObject(MCPForUnity.Editor.Tools.Physics.ManagePhysics.HandleCommand(config)).Value<bool>("success"));
                Assert.AreEqual(1, body.mass);
                config["search_method"] = "by_name";
                Assert.IsTrue(JObject.FromObject(MCPForUnity.Editor.Tools.Physics.ManagePhysics.HandleCommand(config)).Value<bool>("success"));
                Assert.AreEqual(13, body.mass);
                var check = new JObject { ["action"] = "validate", ["target"] = 2147483648L };
                Assert.IsFalse(JObject.FromObject(MCPForUnity.Editor.Tools.Physics.ManagePhysics.HandleCommand(check)).Value<bool>("success"));
                check["target"] = "2147483648";
                Assert.IsTrue(JObject.FromObject(MCPForUnity.Editor.Tools.Physics.ManagePhysics.HandleCommand(check)).Value<bool>("success"));
            }
            finally
            {
                Object.DestroyImmediate(literal);
                Object.DestroyImmediate(numeric);
            }
        }

        [TestCase("by_tag", true)]
        [TestCase("by_name", false)]
        [TestCase("unknown", false)]
        public void ParticleBatchBindsBothSelectorMethods(string inner, bool success)
        {
            MCPForUnity.Editor.Tools.CommandRegistry.Initialize();
            using var consent = new MCPForUnityTests.Editor.Services.ScopedConsentTestState("batch_execute", "manage_vfx");
            var named = new GameObject("Player");
            var discovery = MCPForUnity.Editor.Services.MCPServiceLocator.ToolDiscovery;
            bool wasEnabled = discovery.IsToolEnabled("manage_vfx");
            discovery.SetToolEnabled("manage_vfx", true);
            var tagged = new GameObject("TaggedBatchTarget") { tag = "Player" };
            try
            {
                var parameters = new JObject
                {
                    ["action"] = "particle_create",
                    ["target"] = new JObject { ["find"] = "Player", ["method"] = inner },
                    ["search_method"] = "by_tag",
                };
                var result = JObject.FromObject(
                    MCPForUnity
                        .Editor.Tools.BatchExecute.HandleCommand(
                            new JObject { ["commands"] = new JArray(new JObject { ["tool"] = "manage_vfx", ["params"] = parameters }) }
                        )
                        .GetAwaiter()
                        .GetResult()
                );
                Assert.AreEqual(success, result.SelectToken("data.results[0].result.success")?.Value<bool>(), result.ToString());
                Assert.IsNull(named.GetComponent<ParticleSystem>());
                Assert.AreEqual(success, tagged.GetComponent<ParticleSystem>() != null);
            }
            finally
            {
                Object.DestroyImmediate(named);
                Object.DestroyImmediate(tagged);
                discovery.SetToolEnabled("manage_vfx", wasEnabled);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ClipPresetUsesExplicitOffsetAndRefusesPersistentTarget(bool prefab)
        {
            CreateFolder();
            var path = folder + "/ScopedBounce.anim";
            var p = new JObject
            {
                ["action"] = "clip_create_preset",
                ["preset"] = "bounce",
                ["clipPath"] = path,
                ["offset"] = new JArray(2, 7, 11),
            };
            if (prefab)
            {
                var saved = PrefabUtility.SaveAsPrefabAsset(first, folder + "/Owned.prefab");
                p["target"] = saved.GetInstanceIDCompat();
                p["searchMethod"] = "by_id";
            }
            var response = JObject.FromObject(ManageAnimation.HandleCommand(p));
            Assert.AreEqual(!prefab, response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(!prefab, File.Exists(path));
            if (!prefab)
            {
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
                var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
                var curve = AnimationUtility.GetEditorCurve(clip, AnimationUtility.GetCurveBindings(clip).Single(b => b.propertyName.EndsWith(".y")));
                Assert.AreEqual(7, curve.Evaluate(0));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ClipTargets(bool supplyMissing)
        {
            CreateFolder();
            var path = folder + "/Bounce.anim";
            var pr = new JObject
            {
                ["action"] = "clip_create_preset",
                ["preset"] = "bounce",
                ["clipPath"] = path,
            };
            if (supplyMissing)
                pr["target"] = "Missing" + Guid.NewGuid().ToString("N");
            var rep = JObject.FromObject(ManageAnimation.HandleCommand(pr));
            bool saved = File.Exists(path);
            Assert.IsTrue(
                rep.Value<bool>("success") == !supplyMissing && saved == !supplyMissing,
                "success=" + rep.Value<bool>("success") + ",clip on disk=" + saved + ",message=" + rep.Value<string>("message")
            );
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ExplicitPathRequiresRealTransformSegments(bool active)
        {
            string parentName = root + "Segments";
            var flat = new GameObject(parentName + "/Leaf");
            var parent = new GameObject(parentName);
            try
            {
                flat.SetActive(active);
                string path = "/" + flat.name;
                Assert.IsFalse(GameObjectLookup.MatchesPath(flat, path));
                var child = Child(parent, "Leaf");
                child.SetActive(active);
                Assert.IsTrue(GameObjectLookup.MatchesPath(child, path));
                Assert.AreSame(child, GameObjectLookup.FindMutationTarget(new JValue(path), "by_path", includeInactive: !active));
                Assert.AreSame(flat, GameObjectLookup.FindMutationTarget(new JValue(flat.name), "by_name", includeInactive: !active));
                var decoy = flat.AddComponent<BoxCollider>();
                var intended = child.AddComponent<BoxCollider>();
                child.SetActive(true);
                var removed = JObject.FromObject(
                    MCPForUnity.Editor.Tools.ManageComponents.HandleCommand(
                        new JObject
                        {
                            ["action"] = "remove",
                            ["componentType"] = "UnityEngine.BoxCollider",
                            ["target"] = new JObject { ["find"] = flat.name, ["method"] = "by_path" },
                        }
                    )
                );
                Assert.IsTrue(removed.Value<bool>("success"), removed.ToString());
                Assert.IsTrue(intended == null && decoy != null);
                Assert.AreEqual(decoy.GetInstanceIDCompat(), flat.GetComponent<BoxCollider>().GetInstanceIDCompat());
                int id = child.GetInstanceIDCompat();
                child.SetActive(active);
                var deleted = JObject.FromObject(
                    MCPForUnity.Editor.Tools.GameObjects.ManageGameObject.HandleCommand(
                        new JObject
                        {
                            ["action"] = "delete",
                            ["target"] = path,
                            ["searchMethod"] = "by_path",
                        }
                    )
                );
                Assert.IsTrue(deleted.Value<bool>("success"), deleted.ToString());
                Assert.IsTrue(child == null && flat != null && decoy != null);
                StringAssert.Contains(id.ToString(), deleted.ToString());
            }
            finally
            {
                Object.DestroyImmediate(flat);
                Object.DestroyImmediate(parent);
            }
        }

        [OneTimeSetUp]
        public void PrepareRunner() => fixture.PrepareRunnerBootstrap();

        [OneTimeTearDown]
        public void RestoreRunner() => fixture.RestoreRunnerBootstrap();

        [SetUp]
        public void SetUp()
        {
            root = "McpSingleObjectSelectorFixture";
            if (
                Directory.Exists("Assets/" + root)
                || UnityEngine.Resources.FindObjectsOfTypeAll<GameObject>().Any(go => go.scene.IsValid() && go.name.StartsWith(root, StringComparison.Ordinal))
            )
                root += Guid.NewGuid().ToString("N");
            folder = null;
            folderGuid = null;
            otherScene = default;
            scene = fixture.Create("McpSelector_", root);
            first = Child(new GameObject(root + "A"), root);
            second = Child(new GameObject(root + "B"), root);
        }

        [TearDown]
        public void TearDown()
        {
            if (otherScene.IsValid() && otherScene.isLoaded)
                EditorSceneManager.CloseScene(otherScene, true);
            fixture.Close();
            if (!string.IsNullOrEmpty(folderGuid))
            {
                Assert.AreEqual(folder, AssetDatabase.GUIDToAssetPath(folderGuid));
                Assert.IsTrue(AssetDatabase.DeleteAsset(folder));
            }
        }

        private static GameObject Child(GameObject parent, string name)
        {
            var child = new GameObject(name);
            child.transform.SetParent(parent.transform);
            return child;
        }

        private void CreateFolder()
        {
            folder = "Assets/" + root;
            Assert.IsFalse(Directory.Exists(folder));
            folderGuid = AssetDatabase.CreateFolder("Assets", root);
            Assert.AreEqual(folder, AssetDatabase.GUIDToAssetPath(folderGuid));
        }

        private static string ExpiredId(GameObject numericName)
        {
            var retired = new GameObject("RetiredSelector");
            string id = retired.GetInstanceIDCompat().ToString();
            Object.DestroyImmediate(retired);
            numericName.name = id;
            return id;
        }

        private static JObject Request(string action, string target) => new JObject { ["action"] = action, ["target"] = target };

        private static void Check(
            JObject request,
            JObject response,
            JArray before,
            JArray after,
            JArray expected,
            string refusal = null,
            bool approximateForce = false
        )
        {
            TestContext.Out.WriteLine(
                new JObject
                {
                    ["request"] = request,
                    ["response"] = response,
                    ["before"] = before,
                    ["after"] = after,
                }.ToString(Formatting.None)
            );
            Assert.AreEqual(refusal == null, (bool?)response["success"], response.ToString());
            if (refusal != null)
                StringAssert.Contains(refusal, response.ToString().ToLowerInvariant());
            if (approximateForce)
            {
                Assert.That((float)after[0], Is.EqualTo((float)expected[0]).Within(0.00001f));
                Assert.That((float)after[1], Is.EqualTo((float)expected[1]).Within(0.00001f));
            }
            else
                Assert.IsTrue(JToken.DeepEquals(expected, after), $"Expected {expected}, observed {after}.");
        }

        private static JArray Positions(LightProbeGroup group)
        {
            var points = new JArray();
            foreach (Vector3 p in group.probePositions)
                points.Add(new JArray(p.x, p.y, p.z));
            return points;
        }

        [TestCase("duplicateName")]
        [TestCase("instanceId")]
        [TestCase("uniquePath")]
        [TestCase("duplicatePath")]
        [TestCase("expiredId")]
        [TestCase("uniqueName")]
        public void ProbePositions(string selector)
        {
            var a = first.AddComponent<LightProbeGroup>();
            var b = second.AddComponent<LightProbeGroup>();
            a.probePositions = new[] { Vector3.left };
            b.probePositions = new[] { Vector3.right };
            string target = second.name;
            string refusal = null;
            switch (selector)
            {
                case "duplicateName":
                    refusal = "ambiguous";
                    break;
                case "instanceId":
                    target = second.GetInstanceIDCompat().ToString();
                    break;
                case "uniquePath":
                    target = "/" + second.transform.parent.name + "/" + second.name;
                    break;
                case "duplicatePath":
                    CreateFolder();
                    Assert.IsTrue(EditorSceneManager.SaveScene(scene, folder + "/" + scene.name + ".unity"));
                    otherScene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                    SceneManager.MoveGameObjectToScene(second.transform.parent.gameObject, otherScene);
                    second.transform.parent.name = first.transform.parent.name;
                    target = "/" + second.transform.parent.name + "/" + second.name;
                    refusal = "ambiguous";
                    break;
                case "expiredId":
                    target = ExpiredId(second);
                    refusal = "not found";
                    break;
                case "uniqueName":
                    target = second.name = root + "OnlyB";
                    break;
            }
            var request = Request("bake_set_probe_positions", target);
            request["positions"] = new JArray { new JArray(5, 6, 7) };
            var before = new JArray(Positions(a), Positions(b));
            var response = JObject.FromObject(ManageLightBaking.HandleCommand(request));
            var expected = (JArray)before.DeepClone();
            if (refusal == null)
                expected[1] = new JArray { new JArray(5f, 6f, 7f) };
            Check(request, response, before, new JArray(Positions(a), Positions(b)), expected, refusal);
            if (refusal == null)
                Assert.AreEqual(second.GetInstanceIDCompat(), (int)response["data"]["instanceID"]);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReflectionBake(bool exact)
        {
            CreateFolder();
            var a = first.AddComponent<ReflectionProbe>();
            var b = second.AddComponent<ReflectionProbe>();
            foreach (ReflectionProbe probe in new[] { a, b })
            {
                probe.mode = ReflectionProbeMode.Custom;
                probe.resolution = 16;
            }
            Assert.IsTrue(EditorSceneManager.SaveScene(scene, folder + "/" + scene.name + ".unity"));
            string pathA = LightBakingOps.ReflectionProbeOutputPath(a);
            string pathB = LightBakingOps.ReflectionProbeOutputPath(b);
            Assert.AreNotEqual(pathA, pathB);
            JArray State(ReflectionProbe probe, string path) => new JArray(AssetDatabase.GetAssetPath(probe.customBakedTexture), File.Exists(path));
            var before = new JArray(State(a, pathA), State(b, pathB));
            var request = Request("bake_reflection_probe", exact ? second.GetInstanceIDCompat().ToString() : second.name);
            var response = JObject.FromObject(ManageLightBaking.HandleCommand(request));
            var expected = (JArray)before.DeepClone();
            if (exact)
                expected[1] = new JArray(pathB, true);
            Check(request, response, before, new JArray(State(a, pathA), State(b, pathB)), expected, exact ? null : "ambiguous");
            if (exact)
                Assert.AreEqual(pathB, (string)response["data"]["outputPath"]);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Sun(bool exact)
        {
            var a = first.AddComponent<Light>();
            var b = second.AddComponent<Light>();
            a.type = b.type = LightType.Directional;
            a.intensity = 2;
            b.intensity = 3;
            var originalSun = new GameObject(root + "OriginalSun").AddComponent<Light>();
            originalSun.type = LightType.Directional;
            originalSun.intensity = 5;
            RenderSettings.sun = originalSun;
            Assert.AreSame(originalSun, RenderSettings.sun);
            JArray State() => new JArray(a.intensity, b.intensity, RenderSettings.sun == a, RenderSettings.sun == b, RenderSettings.sun == originalSun);
            var before = State();
            var request = Request("skybox_set_sun", exact ? second.GetInstanceIDCompat().ToString() : second.name);
            var response = JObject.FromObject(ManageRenderEnvironment.HandleCommand(request));
            Check(request, response, before, State(), exact ? new JArray(2f, 3f, false, true, false) : before, exact ? null : "ambiguous");
            if (exact)
                Assert.AreEqual(second.GetInstanceIDCompat(), (int)response["data"]["instanceID"]);
        }

        [TestCase("configure_rigidbody", "duplicateName")]
        [TestCase("configure_rigidbody", "instanceId")]
        [TestCase("configure_rigidbody", "expiredId")]
        [TestCase("assign_physics_material", "duplicateName")]
        [TestCase("assign_physics_material", "instanceId")]
        [TestCase("add_joint", "duplicateName")]
        [TestCase("add_joint", "instanceId")]
        [TestCase("configure_joint", "duplicateName")]
        [TestCase("configure_joint", "instanceId")]
        [TestCase("remove_joint", "duplicateName")]
        [TestCase("remove_joint", "instanceId")]
        [TestCase("apply_force", "duplicateName")]
        [TestCase("apply_force", "instanceId")]
        public void PhysicsMutation(string action, string selector)
        {
            bool exact = selector == "instanceId";
            string target =
                exact ? second.GetInstanceIDCompat().ToString()
                : selector == "expiredId" ? ExpiredId(second)
                : second.name;
            var request = Request(action, target);
            if (action != "assign_physics_material")
            {
                first.AddComponent<Rigidbody>().mass = 2;
                second.AddComponent<Rigidbody>().mass = 3;
            }
            Func<GameObject, JToken> observe;
            JToken edited;
            switch (action)
            {
                case "configure_rigidbody":
                    request["properties"] = new JObject { ["mass"] = 7 };
                    observe = go => go.GetComponent<Rigidbody>().mass;
                    edited = 7f;
                    break;
                case "assign_physics_material":
                    CreateFolder();
                    string materialPath = folder + "/Assigned.physicsMaterial2D";
                    AssetDatabase.CreateAsset(new PhysicsMaterial2D(), materialPath);
                    request["material_path"] = materialPath;
                    request["dimension"] = "2d";
                    first.AddComponent<BoxCollider2D>();
                    second.AddComponent<BoxCollider2D>();
                    observe = go => AssetDatabase.GetAssetPath(go.GetComponent<BoxCollider2D>().sharedMaterial);
                    edited = materialPath;
                    break;
                case "add_joint":
                    request["joint_type"] = "fixed";
                    observe = go => go.GetComponents<FixedJoint>().Length;
                    edited = 1;
                    break;
                case "configure_joint":
                    request["joint_type"] = "fixed";
                    request["properties"] = new JObject { ["breakForce"] = 7 };
                    first.AddComponent<FixedJoint>().breakForce = 2;
                    second.AddComponent<FixedJoint>().breakForce = 3;
                    observe = go => go.GetComponent<FixedJoint>().breakForce;
                    edited = 7f;
                    break;
                case "remove_joint":
                    request["joint_type"] = "fixed";
                    first.AddComponent<FixedJoint>();
                    second.AddComponent<FixedJoint>();
                    observe = go => go.GetComponents<FixedJoint>().Length;
                    edited = 0;
                    break;
                case "apply_force":
                    request["force"] = new JArray(7f, 0f, 0f);
#if UNITY_2022_2_OR_NEWER
                    observe = go => go.GetComponent<Rigidbody>().GetAccumulatedForce().x;
                    edited = 7f;
                    break;
#else
                    Assert.Ignore("Reading the actual accumulated force requires Unity 2022.2 or newer.");
                    return;
#endif
                default:
                    throw new ArgumentOutOfRangeException(nameof(action));
            }
            var before = new JArray(observe(first), observe(second));
            object dispatched = action switch
            {
                "configure_rigidbody" => ManageRigidbody.HandleCommand(request),
                "assign_physics_material" => ManagePhysicsMaterials.HandleCommand(request),
                "apply_force" => ApplyPhysicsForce.HandleCommand(request),
                _ => ManagePhysicsJoints.HandleCommand(request),
            };
            var response = JObject.FromObject(dispatched);
            var expected = (JArray)before.DeepClone();
            if (exact)
                expected[1] = edited;
            Check(
                request,
                response,
                before,
                new JArray(observe(first), observe(second)),
                expected,
                exact ? null
                    : selector == "expiredId" ? "not found"
                    : "ambiguous",
                approximateForce: action == "apply_force"
            );
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ConnectedBody(bool exact)
        {
            var a = first.AddComponent<Rigidbody>();
            var b = second.AddComponent<Rigidbody>();
            var owner = new GameObject(root + "Owner");
            owner.AddComponent<Rigidbody>();
            var request = Request("add_joint", owner.GetInstanceIDCompat().ToString());
            request["joint_type"] = "fixed";
            request["connected_body"] = exact ? second.GetInstanceIDCompat().ToString() : second.name;
            JArray State()
            {
                var joints = owner.GetComponents<FixedJoint>();
                var connected = joints.Length == 0 ? null : joints[0].connectedBody;
                return new JArray(first.GetComponents<Joint>().Length, second.GetComponents<Joint>().Length, joints.Length, connected == a, connected == b);
            }
            var before = State();
            var response = JObject.FromObject(ManagePhysicsJoints.HandleCommand(request));
            Check(request, response, before, State(), exact ? new JArray(0, 0, 1, false, true) : before, exact ? null : "ambiguous");
        }
    }
}

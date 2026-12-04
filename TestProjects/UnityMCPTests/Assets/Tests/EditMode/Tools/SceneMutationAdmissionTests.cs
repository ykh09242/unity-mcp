using System.Collections;
using System.IO;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Editor.Tools.Capabilities;
using MCPForUnity.Editor.Tools.Graphics;
using MCPForUnity.Editor.Tools.Physics;
using MCPForUnity.Runtime.Helpers;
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
    public class SceneMutationAdmissionTests : NativeAssetSaveFixture
    {
        [UnityTearDown]
        public IEnumerator ExitPlay()
        {
            if (EditorApplication.isPlaying)
                yield return new ExitPlayMode();
        }

        [UnityTest]
        public IEnumerator PlaybackRequiresOneAudioSourceBeforePlayingOrStopping()
        {
            yield return new EnterPlayMode();
            var host = new GameObject("TwoSources");
            var first = host.AddComponent<AudioSource>();
            var second = host.AddComponent<AudioSource>();
            var clip = AudioClip.Create("Original", 80000, 1, 8000, false);
            var other = AudioClip.Create("Other", 80000, 1, 8000, false);
            try
            {
                first.clip = clip;
                second.clip = other;
                first.loop = second.loop = true;
                first.mute = second.mute = true;
                JObject Request(string action, string path = null)
                {
                    var request = new JObject { ["action"] = action, ["target"] = host.GetInstanceIDCompat() };
                    if (path != null)
                        request["clip"] = path;
                    return JObject.FromObject(ManageAudio.HandleCommand(request));
                }
                Assert.IsFalse(Request("get_routing").Value<bool>("success"));
                Assert.IsFalse(Request("play").Value<bool>("success"));
                Assert.IsFalse(Request("play", Folder + "/Other.wav").Value<bool>("success"));
                yield return null;
                Assert.IsFalse(first.isPlaying || second.isPlaying);
                Assert.AreSame(clip, first.clip);
                Assert.AreSame(other, second.clip);
                first.Play();
                second.Play();
                yield return null;
                Assert.IsTrue(first.isPlaying && second.isPlaying);
                Assert.IsFalse(Request("stop").Value<bool>("success"));
                yield return null;
                Assert.IsTrue(first.isPlaying && second.isPlaying);
            }
            finally
            {
                Object.DestroyImmediate(host);
                Object.DestroyImmediate(clip);
                Object.DestroyImmediate(other);
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void LightProbeEditsRequireAnEligibleSceneObject(bool assetTarget)
        {
            var original = new GameObject("Probe");
            var before = new Vector3(1, 2, 3);
            var after = new Vector3(5, 6, 7);
            original.AddComponent<LightProbeGroup>().probePositions = new[] { before };
            string path = Folder + "/Probe.prefab";
            var prefab = PrefabUtility.SaveAsPrefabAsset(original, path);
            Object.DestroyImmediate(original);
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(prefab);
            var group = (assetTarget ? prefab : instance).GetComponent<LightProbeGroup>();
            var bytes = File.ReadAllBytes(path);
            bool dirty = EditorUtility.IsDirty(group);
            try
            {
                var result = JObject.FromObject(
                    ManageLightBaking.HandleCommand(
                        new JObject
                        {
                            ["action"] = "bake_set_probe_positions",
                            ["target"] = group.gameObject.GetInstanceIDCompat().ToString(),
                            ["positions"] = new JArray { new JArray(5, 6, 7) },
                        }
                    )
                );
                Assert.AreEqual(!assetTarget, result.Value<bool>("success"), result.ToString());
                Assert.AreEqual(assetTarget ? before : after, group.probePositions[0]);
                CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
                if (assetTarget)
                    Assert.AreEqual(dirty, EditorUtility.IsDirty(group));
            }
            finally
            {
                Object.DestroyImmediate(instance);
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ProbeWriterChecksAdditiveAndPreviewSceneById(bool preview)
        {
            var previous = SceneManager.GetActiveScene();
            var scene = preview ? EditorSceneManager.NewPreviewScene() : EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            try
            {
                var host = new GameObject("IsolatedProbe");
                SceneManager.MoveGameObjectToScene(host, scene);
                var probe = host.AddComponent<LightProbeGroup>();
                probe.probePositions = new[] { new Vector3(1, 2, 3) };
                var response = JObject.FromObject(
                    ManageLightBaking.HandleCommand(
                        new JObject
                        {
                            ["action"] = "bake_set_probe_positions",
                            ["target"] = host.GetInstanceIDCompat().ToString(),
                            ["positions"] = new JArray { new JArray(5, 6, 7) },
                        }
                    )
                );
                Assert.AreEqual(!preview, response.Value<bool>("success"), response.ToString());
                Assert.AreEqual(preview ? new Vector3(1, 2, 3) : new Vector3(5, 6, 7), probe.probePositions[0]);
            }
            finally
            {
                SceneManager.SetActiveScene(previous);
                if (preview)
                    EditorSceneManager.ClosePreviewScene(scene);
                else
                    EditorSceneManager.CloseScene(scene, true);
            }
        }

        [TestCase("2d")]
        [TestCase("3d")]
        public void InvalidSimulationSelectorIsRejectedBeforeThePhysicsStep(string dimension)
        {
            var host = new GameObject("PhysicsSimulationSelector");
            try
            {
                if (dimension == "2d")
                {
                    var body = host.AddComponent<Rigidbody2D>();
                    body.gravityScale = 0f;
                    body.AddForce(Vector2.right, ForceMode2D.Impulse);
                }
                else
                {
                    var body = host.AddComponent<Rigidbody>();
                    body.useGravity = false;
                    body.AddForce(Vector3.right, ForceMode.Impulse);
                }
                Vector3 Position() => dimension == "2d" ? (Vector3)host.GetComponent<Rigidbody2D>().position : host.GetComponent<Rigidbody>().position;
                var original = Position();
                var mode = UnityPhysicsCompat.GetPhysicsSimulationMode();
                var mode2D = Physics2D.simulationMode;
                var result = JObject.FromObject(
                    ManagePhysics.HandleCommand(
                        new JObject
                        {
                            ["action"] = "simulate_step",
                            ["target"] = host.name,
                            ["search_method"] = "by_tga",
                            ["dimension"] = dimension,
                            ["steps"] = 3,
                            ["step_size"] = 0.1f,
                        }
                    )
                );
                Assert.IsFalse(result.Value<bool>("success"), result.ToString());
                StringAssert.Contains("Unknown search method", result.ToString());
                Assert.AreEqual(original, Position());
                Assert.AreEqual(mode, UnityPhysicsCompat.GetPhysicsSimulationMode());
                Assert.AreEqual(mode2D, Physics2D.simulationMode);
            }
            finally
            {
                Object.DestroyImmediate(host);
            }
        }

        [TestCase("by_tga", false)]
        [TestCase("by_id", true)]
        [TestCase("by_path", true)]
        [TestCase("by_tag", true)]
        [TestCase("by_name", true)]
        [TestCase("by_layer", true)]
        [TestCase("by_component", true)]
        [TestCase(null, true)]
        public void PhysicsValidatesTheExplicitMethodBeforeApplyingChanges(string method, bool succeeds)
        {
            var host = new GameObject("PhysicsMutationSelector");
            var control = new GameObject("PhysicsMutationControl");
            try
            {
                host.tag = "Player";
                host.layer = 31;
                var body = host.AddComponent<Rigidbody>();
                host.AddComponent<ConstantForce>();
                var otherBody = control.AddComponent<Rigidbody>();
                otherBody.position = Vector3.right * 100f;
                body.mass = otherBody.mass = 2f;
                var joint = host.AddComponent<FixedJoint>();
                var otherJoint = control.AddComponent<FixedJoint>();
                joint.breakForce = otherJoint.breakForce = 100f;
                string target = method switch
                {
                    "by_id" => host.GetInstanceIDCompat().ToString(),
                    "by_path" => "/" + host.name,
                    "by_tag" => host.tag,
                    "by_layer" => host.layer.ToString(),
                    "by_component" => typeof(ConstantForce).FullName,
                    _ => host.name,
                };

                void Invoke(string action, JObject request)
                {
                    request["action"] = action;
                    request["target"] = target;
                    if (method != null)
                        request["search_method"] = method;
                    var response = JObject.FromObject(
                        action == "configure_rigidbody" ? ManageRigidbody.HandleCommand(request) : ManagePhysics.HandleCommand(request)
                    );
                    Assert.AreEqual(succeeds, response.Value<bool>("success"), response.ToString());
                    if (!succeeds)
                        StringAssert.Contains("Unknown search method", response.ToString());
                }

                Invoke("configure_rigidbody", new JObject { ["properties"] = new JObject { ["mass"] = 7 } });
                Assert.AreEqual(succeeds ? 7 : 2, body.mass);
                Assert.AreEqual(2, otherBody.mass);
                var collider = host.AddComponent<BoxCollider>();
                var otherCollider = control.AddComponent<BoxCollider>();
                var originalMaterial = collider.sharedMaterial;
                var controlMaterial = otherCollider.sharedMaterial;
                var created = JObject.FromObject(
                    ManagePhysics.HandleCommand(
                        new JObject
                        {
                            ["action"] = "create_physics_material",
                            ["name"] = "SelectorMaterial",
                            ["path"] = Folder,
                        }
                    )
                );
                Assert.IsTrue(created.Value<bool>("success"), created.ToString());
                string materialPath = Folder + "/SelectorMaterial.physicMaterial";
                var selectedMaterial = AssetDatabase.LoadMainAssetAtPath(materialPath);
                Assert.IsNotNull(selectedMaterial);
                Invoke("assign_physics_material", new JObject { ["material_path"] = materialPath });
                Assert.AreSame(succeeds ? selectedMaterial : originalMaterial, collider.sharedMaterial);
                Assert.AreSame(controlMaterial, otherCollider.sharedMaterial);
                Invoke("apply_force", new JObject { ["force"] = new JArray(1, 0, 0) });
#if UNITY_2022_2_OR_NEWER
                Assert.AreEqual(succeeds, body.GetAccumulatedForce() != Vector3.zero);
                Assert.AreEqual(Vector3.zero, otherBody.GetAccumulatedForce());
#endif
                Invoke("add_joint", new JObject { ["joint_type"] = "spring" });
                Assert.AreEqual(succeeds, host.GetComponent<SpringJoint>() != null);
                Assert.IsNull(control.GetComponent<SpringJoint>());
                Invoke(
                    "configure_joint",
                    new JObject
                    {
                        ["joint_type"] = "fixed",
                        ["properties"] = new JObject { ["breakForce"] = 42f },
                    }
                );
                Assert.AreEqual(succeeds ? 42f : 100f, joint.breakForce);
                Assert.AreEqual(100f, otherJoint.breakForce);
                Invoke("remove_joint", new JObject { ["joint_type"] = "fixed" });
                Assert.AreEqual(succeeds, joint == null);
                Assert.IsTrue(otherJoint != null);
            }
            finally
            {
                Object.DestroyImmediate(host);
                Object.DestroyImmediate(control);
            }
        }
    }
}

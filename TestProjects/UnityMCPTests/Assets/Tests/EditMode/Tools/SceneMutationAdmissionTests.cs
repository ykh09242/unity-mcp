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

        [TestCase("by_tga", false)]
        [TestCase("by_id", true)]
        [TestCase("by_path", true)]
        [TestCase("by_tag", true)]
        [TestCase("by_name", true)]
        [TestCase(null, true)]
        public void PhysicsValidatesTheExplicitMethodBeforeApplyingChanges(string method, bool succeeds)
        {
            var host = new GameObject("PhysicsMutationSelector");
            host.tag = "Player";
            var body = host.AddComponent<Rigidbody>();
            body.mass = 2;
            try
            {
                var request = new JObject
                {
                    ["action"] = "configure_rigidbody",
                    ["target"] =
                        method == "by_id" ? host.GetInstanceIDCompat().ToString()
                        : method == "by_tag" ? host.tag
                        : host.name,
                    ["properties"] = new JObject { ["mass"] = 7 },
                };
                if (method != null)
                    request["search_method"] = method;
                var result = JObject.FromObject(ManageRigidbody.HandleCommand(request));
                Assert.AreEqual(succeeds, result.Value<bool>("success"), result.ToString());
                Assert.AreEqual(succeeds ? 7 : 2, body.mass);
            }
            finally
            {
                Object.DestroyImmediate(host);
            }
        }
    }
}

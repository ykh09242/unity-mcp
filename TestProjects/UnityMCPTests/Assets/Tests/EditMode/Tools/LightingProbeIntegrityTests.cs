using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MCPForUnity.Editor.Tools.Graphics;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace MCPForUnityTests.Editor.Tools
{
    // Authored Edit-mode controls; compilation does not execute probes or baking.
    [Parallelizable(ParallelScope.None)]
    public class LightingProbeIntegrityTests
    {
        private Scene originalScene;
        private Scene ownedScene;
        private UnityEngine.Object[] originalSelection;
        private UnityEngine.Object originalActiveSelection;
        private LightingSettings originalOwnedSceneSettings;
        private bool captured;
        private readonly List<GameObject> ownedObjects = new();
        private readonly List<LightingSettings> ownedSettings = new();

        [SetUp]
        public void SetUp()
        {
            captured = false;
            ownedScene = default;
            originalOwnedSceneSettings = null;
            ownedObjects.Clear();
            ownedSettings.Clear();
            if (PrefabStageUtility.GetCurrentPrefabStage() != null)
                Assert.Ignore("An unowned Prefab Stage is open.");
            originalScene = SceneManager.GetActiveScene();
            originalSelection = Selection.objects;
            originalActiveSelection = Selection.activeObject;
            captured = true;
            ownedScene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            if (SceneManager.GetActiveScene() != ownedScene)
                Assert.IsTrue(SceneManager.SetActiveScene(ownedScene));
            Assert.AreEqual(ownedScene, SceneManager.GetActiveScene());
            Lightmapping.TryGetLightingSettings(out originalOwnedSceneSettings);
        }

        [TearDown]
        public void TearDown()
        {
            if (!captured)
                return;
            try
            {
                if (ownedScene.IsValid() && ownedScene.isLoaded)
                {
                    if (SceneManager.GetActiveScene() != ownedScene)
                        Assert.IsTrue(SceneManager.SetActiveScene(ownedScene));
                    foreach (GameObject go in ownedObjects)
                    {
                        if (go == null)
                            continue;
                        Assert.AreEqual(ownedScene, go.scene);
                        foreach (Component component in go.GetComponents<Component>())
                            if (component != null)
                                Undo.ClearUndo(component);
                        Undo.ClearUndo(go);
                        UnityEngine.Object.DestroyImmediate(go);
                    }
                    foreach (LightingSettings settings in ownedSettings)
                    {
                        if (settings == null)
                            continue;
                        // Only explicitly created fixture settings or captured nonpersistent request results are owned.
                        Assert.IsFalse(AssetDatabase.Contains(settings));
                        Lightmapping.TryGetLightingSettings(out var assigned);
                        if (assigned == settings)
                            Lightmapping.lightingSettings = originalOwnedSceneSettings;
                        Undo.ClearUndo(settings);
                        UnityEngine.Object.DestroyImmediate(settings);
                    }
                    Assert.AreEqual(0, ownedScene.rootCount, "Unexpected objects retained for diagnosis.");
                    Assert.IsTrue(EditorSceneManager.CloseScene(ownedScene, true));
                }
            }
            finally
            {
                if (originalScene.IsValid() && originalScene.isLoaded)
                    SceneManager.SetActiveScene(originalScene);
                Selection.objects = originalSelection;
                Selection.activeObject = originalActiveSelection;
                captured = false;
            }
        }

        [TestCase("unknown")]
        [TestCase("lightmapper")]
        [TestCase("compression")]
        [TestCase("mixedNumeric")]
        [TestCase("compressionNumeric")]
        public void AllInvalidSettingsPreserveAssignedIdentityAndInventory(string kind)
        {
            JObject settings = kind switch
            {
                "unknown" => new JObject { ["unknown"] = 1 },
                "lightmapper" => new JObject { ["lightmapper"] = "bad" },
                "mixedNumeric" => new JObject { ["mixed_bake_mode"] = 3 },
                "compressionNumeric" => new JObject { ["compress_lightmaps"] = -1 },
                _ => new JObject { ["mixedBakeMode"] = "bad", ["lightmapCompression"] = "bad" },
            };
            Lightmapping.TryGetLightingSettings(out var before);
            if (before != null)
                Assert.Ignore("The owned empty scene already has LightingSettings; allocation regression requires none.");
            LightingSettings[] inventory = UnityEngine.Resources.FindObjectsOfTypeAll<LightingSettings>();
            JObject response;
            try
            {
                response = Send("bake_set_settings", new JObject { ["settings"] = settings });
            }
            finally
            {
                // Capture a regressed allocation before any assertion, for exact teardown cleanup.
                if (Lightmapping.TryGetLightingSettings(out var after) && after != null && !inventory.Contains(after) && !AssetDatabase.Contains(after))
                    ownedSettings.Add(after);
            }
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Lightmapping.TryGetLightingSettings(out var current);
            Assert.AreSame(before, current);
            CollectionAssert.AreEquivalent(inventory, UnityEngine.Resources.FindObjectsOfTypeAll<LightingSettings>());
        }

        [TestCase(false)]
        [TestCase(true)]
        public void MalformedOrEmptySettingsRetainIdentity(bool array)
        {
            Lightmapping.TryGetLightingSettings(out var before);
            var response = Send("bake_set_settings", new JObject { ["settings"] = array ? (JToken)new JArray() : new JObject() });
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Lightmapping.TryGetLightingSettings(out var after);
            Assert.AreSame(before, after);
        }

        [TestCase("bake_create_light_probe_group", "grid_size", "[4]")]
        [TestCase("bake_create_light_probe_group", "gridSize", "{}")]
        [TestCase("bake_create_light_probe_group", "position", "[1,2]")]
        [TestCase("bake_create_light_probe_group", "position", "1")]
        [TestCase("bake_create_reflection_probe", "position", "[1,2]")]
        [TestCase("bake_create_reflection_probe", "position", "null")]
        [TestCase("bake_create_reflection_probe", "size", "[5]")]
        [TestCase("bake_create_reflection_probe", "size", "[5,null,2]")]
        [TestCase("bake_create_reflection_probe", "size", "{}")]
        public void ProbeRequiresCompleteTriplesBeforeCreation(string action, string field, string json)
        {
            var result = Send(action, new JObject { ["name"] = UniqueName(), [field] = JToken.Parse(json) });
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains(field == "gridSize" ? "grid_size" : field, result.Value<string>("error"));
            Assert.AreEqual(0, ownedScene.rootCount);
        }

        [TestCase("lightmapResolution", "LIGHTMAP_RESOLUTION")]
        [TestCase("maxBounces", "bounce_count")]
        [TestCase("compressLightmaps", "lightmap_compression")]
        public void DuplicateLightingSettingsRefuseBeforeWriting(string key, string alias)
        {
            var settings = OwnedLightingSettings();
            string before = EditorJsonUtility.ToJson(settings);
            int dirty = EditorUtility.GetDirtyCount(settings);
            foreach (var (first, second) in new[] { (key, alias), (alias, key) })
            {
                var changes = new JObject
                {
                    ["directSampleCount"] = 6,
                    [first] = 1,
                    [second] = 2,
                };
                var result = Send("bake_set_settings", new JObject { ["settings"] = changes });
                Assert.IsFalse(result.Value<bool>("success"), result.ToString());
                StringAssert.Contains(first, result.Value<string>("error"));
                StringAssert.Contains(second, result.Value<string>("error"));
                Assert.AreEqual(before, EditorJsonUtility.ToJson(settings));
                Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(settings));
            }
        }

        [TestCase("bounceCount")]
        [TestCase("bounce_count")]
        [TestCase("maxBounces")]
        [TestCase("max_bounces")]
        public void NullBounceCountRefusesBeforeEarlierSetting(string key)
        {
            var settings = OwnedLightingSettings();
            string before = EditorJsonUtility.ToJson(settings);
            var changes = new JObject { ["lightmapResolution"] = settings.lightmapResolution + 1, [key] = JValue.CreateNull() };
            var result = Send("bake_set_settings", new JObject { ["settings"] = changes });
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains(key, result.Value<string>("error"));
            Assert.AreEqual(before, EditorJsonUtility.ToJson(settings));
        }

        [Test]
        public void DefaultLightProbeGridIsCenteredInLocalSpace()
        {
            var response = Send("bake_create_light_probe_group", new JObject { ["name"] = UniqueName() });
            LightProbeGroup group = ReturnedObject(response).GetComponent<LightProbeGroup>();
            Assert.AreEqual(18, group.probePositions.Length);
            Assert.AreEqual(new Vector3(-2, -1, -2), group.probePositions[0]);
            Assert.AreEqual(new Vector3(2, 1, 2), group.probePositions[17]);
        }

        [TestCase(0f)]
        [TestCase(2f)]
        public void LightProbeGridPreservesZeroSpacingAndNumericForms(float spacing)
        {
            var response = Send(
                "bake_create_light_probe_group",
                new JObject
                {
                    ["name"] = UniqueName(),
                    ["position"] = new JArray(0, -1, "2", 99),
                    ["grid_size"] = new JArray(2, 1, 2),
                    ["spacing"] = spacing,
                }
            );
            GameObject go = ReturnedObject(response);
            Assert.AreEqual(new Vector3(0, -1, 2), go.transform.position);
            Vector3[] positions = go.GetComponent<LightProbeGroup>().probePositions;
            Assert.AreEqual(4, positions.Length);
            Assert.AreEqual(new Vector3(-spacing / 2, 0, -spacing / 2), positions[0]);
            Assert.AreEqual(new Vector3(spacing / 2, 0, spacing / 2), positions[3]);
        }

        [Test]
        public void InvalidGridRejectsWithoutAllocatingObject()
        {
            string name = UniqueName();
            var response = Send("bake_create_light_probe_group", new JObject { ["name"] = name, ["grid_size"] = new JArray(2, "bad", 3) });
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("grid_size[1]", response.Value<string>("error"));
            Assert.IsFalse(ownedScene.GetRootGameObjects().Any(go => go.name == name));
        }

        [TestCase(65537, 1, 1)]
        [TestCase(257, 256, 1)]
        [TestCase(2, 0, 1)]
        [TestCase(1, -1, 1)]
        public void InvalidGridDimensionsRefuseBeforeSceneMutation(int x, int y, int z)
        {
            string name = UniqueName();
            var response = Send("bake_create_light_probe_group", new JObject { ["name"] = name, ["grid_size"] = new JArray(x, y, z) });
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("65536", response.Value<string>("error"));
            Assert.IsFalse(ownedScene.GetRootGameObjects().Any(go => go.name == name));
        }

        [TestCase(256, 256, 1, true)]
        [TestCase(1, 1, 65536, true)]
        [TestCase(int.MaxValue, int.MaxValue, int.MaxValue, false)]
        [TestCase(int.MaxValue, 0, 1, false)]
        public void ProbeGridBudgetHandlesExtremeDimensionsWithoutEnumerating(int x, int y, int z, bool expected) =>
            Assert.AreEqual(expected, LightBakingOps.FitsProbeGrid(x, y, z));

        [TestCase("bake_start")]
        [TestCase("bake_clear")]
        public void ActiveLightBakeRejectsConflictingCommands(string action)
        {
            var previous = LightBakingOps.IsBakeRunning;
            try
            {
                LightBakingOps.IsBakeRunning = () => true;
                if (action == "bake_clear")
                {
                    var targeted = Send(action, new JObject { ["target"] = "OneProbe" });
                    Assert.IsFalse(targeted.Value<bool>("success"));
                    StringAssert.Contains("target", targeted.Value<string>("error"));
                }
                var result = Send(action, new JObject());
                Assert.IsFalse(result.Value<bool>("success"), result.ToString());
                Assert.AreEqual("light_bake_active", (string)result["data"]["reason"]);
            }
            finally
            {
                LightBakingOps.IsBakeRunning = previous;
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SameNameReflectionProbesUseIndependentSavedDestinations(bool bake)
        {
            if (bake && SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                Assert.Ignore("A graphics device is required to bake reflection probes.");
            string root = "Assets/" + UniqueName();
            string guid = AssetDatabase.CreateFolder("Assets", Path.GetFileName(root));
            Assert.AreEqual(root, AssetDatabase.GUIDToAssetPath(guid));
            var scenes = new Scene[2];
            var probes = new ReflectionProbe[2];
            var paths = new string[2];
            try
            {
                for (int i = 0; i < scenes.Length; i++)
                {
                    scenes[i] = i == 0 ? ownedScene : EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                    var go = new GameObject("Room");
                    SceneManager.MoveGameObjectToScene(go, scenes[i]);
                    probes[i] = go.AddComponent<ReflectionProbe>();
                    probes[i].mode = ReflectionProbeMode.Custom;
                    probes[i].resolution = 16;
                    Assert.IsTrue(EditorSceneManager.SaveScene(scenes[i], $"{root}/Room{i}.unity"));
                    paths[i] = LightBakingOps.ReflectionProbeOutputPath(probes[i]);
                    StringAssert.StartsWith(root + "/", paths[i]);
                }
                Assert.AreNotEqual(paths[0], paths[1]);
                if (!bake)
                {
                    string file = Path.GetFullPath(paths[0]);
                    Directory.CreateDirectory(Path.GetDirectoryName(file));
                    byte[] original = { 17, 2, 49 };
                    File.WriteAllBytes(file, original);
                    var rejected = Send("bake_reflection_probe", new JObject { ["target"] = probes[0].gameObject.GetInstanceIDCompat() });
                    Assert.IsFalse(rejected.Value<bool>("success"), rejected.ToString());
                    StringAssert.Contains("occupied", rejected.Value<string>("error"));
                    CollectionAssert.AreEqual(original, File.ReadAllBytes(file));
                    Assert.IsNull(probes[0].customBakedTexture);
                    return;
                }
                for (int i = 0; i < probes.Length; i++)
                {
                    var response = Send("bake_reflection_probe", new JObject { ["target"] = probes[i].gameObject.GetInstanceIDCompat() });
                    Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                    Assert.AreEqual(paths[i], (string)response["data"]["outputPath"]);
                    Assert.IsTrue(File.Exists(paths[i]));
                    Assert.IsTrue(EditorSceneManager.SaveScene(scenes[i]));
                }
                for (int i = 0; i < scenes.Length; i++)
                {
                    string scenePath = scenes[i].path;
                    Assert.IsTrue(EditorSceneManager.CloseScene(scenes[i], true));
                    scenes[i] = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Additive);
                    var probe = scenes[i].GetRootGameObjects().Single().GetComponent<ReflectionProbe>();
                    Assert.AreEqual(paths[i], LightBakingOps.ReflectionProbeOutputPath(probe));
                    Assert.AreEqual(paths[i], AssetDatabase.GetAssetPath(probe.customBakedTexture));
                }
            }
            finally
            {
                foreach (var scene in scenes)
                    if (scene.IsValid() && scene.isLoaded)
                        EditorSceneManager.CloseScene(scene, true);
                Assert.AreEqual(root, AssetDatabase.GUIDToAssetPath(guid));
                Assert.IsTrue(AssetDatabase.DeleteAsset(root));
            }
        }

        [Test]
        public void ReflectionProbeCreationPreservesFalseAndSize()
        {
            var response = Send(
                "bake_create_reflection_probe",
                new JObject
                {
                    ["name"] = UniqueName(),
                    ["position"] = new JArray(0, -1, 2),
                    ["size"] = new JArray(4, 5, 6),
                    ["resolution"] = 256,
                    ["mode"] = "cUsToM",
                    ["hdr"] = false,
                    ["box_projection"] = false,
                }
            );
            GameObject go = ReturnedObject(response);
            ReflectionProbe probe = go.GetComponent<ReflectionProbe>();
            Assert.AreEqual(ReflectionProbeMode.Custom, probe.mode);
            Assert.AreEqual(new Vector3(4, 5, 6), probe.size);
            Assert.AreEqual(new Vector3(0, -1, 2), go.transform.position);
            Assert.AreEqual(256, probe.resolution);
            Assert.IsFalse(probe.hdr);
            Assert.IsFalse(probe.boxProjection);
        }

        [TestCase("bad")]
        [TestCase("3")]
        [TestCase("-1")]
        [TestCase("2147483647")]
        [TestCase("Realtime, Custom")]
        [TestCase(3)]
        [TestCase(-1)]
        public void InvalidReflectionModeRejectsWithoutAllocatingObject(object mode)
        {
            string name = UniqueName();
            var response = Send("bake_create_reflection_probe", new JObject { ["name"] = name, ["mode"] = JToken.FromObject(mode) });
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("Valid values: Baked, Realtime, Custom", response.Value<string>("error"));
            Assert.IsFalse(ownedScene.GetRootGameObjects().Any(go => go.name == name));
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        public void DefinedNumericReflectionModesRemainSupported(int mode)
        {
            var response = Send("bake_create_reflection_probe", new JObject { ["name"] = UniqueName(), ["mode"] = mode });
            ReflectionProbe probe = ReturnedObject(response).GetComponent<ReflectionProbe>();
            Assert.AreEqual((ReflectionProbeMode)mode, probe.mode);
            Assert.AreEqual(((ReflectionProbeMode)mode).ToString(), response["data"].Value<string>("mode"));
        }

        [TestCase("mixedBakeMode", 3)]
        [TestCase("mixed_bake_mode", -1)]
        [TestCase("lightmapCompression", 4)]
        [TestCase("compress_lightmaps", -1)]
        public void UndefinedLightingEnumRetainsPartialResultAndValidSetting(string name, int value)
        {
            var settings = OwnedLightingSettings();
            settings.mixedBakeMode = MixedLightingMode.Shadowmask;
            settings.lightmapCompression = LightmapCompression.HighQuality;
            settings.bakedGI = true;

            var response = Send(
                "bake_set_settings",
                new JObject
                {
                    ["settings"] = new JObject
                    {
                        [name] = value,
                        ["bakedGI"] = false,
                        ["unknown"] = 1,
                    },
                }
            );

            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            CollectionAssert.AreEqual(new[] { "bakedGI" }, response["data"]["changed"].Values<string>());
            CollectionAssert.AreEqual(new[] { name, "unknown" }, response["data"]["failed"].Values<string>());
            Assert.IsFalse(settings.bakedGI);
            Assert.AreEqual(MixedLightingMode.Shadowmask, settings.mixedBakeMode);
            Assert.AreEqual(LightmapCompression.HighQuality, settings.lightmapCompression);
        }

        [TestCase("mixedBakeMode", 0, 0)]
        [TestCase("mixed_bake_mode", "Subtractive", 1)]
        [TestCase("mixedBakeMode", "2", 2)]
        [TestCase("lightmapCompression", 0, 0)]
        [TestCase("lightmapCompression", 1, 1)]
        [TestCase("lightmapCompression", 2, 2)]
        [TestCase("lightmap_compression", "HighQuality", 3)]
        [TestCase("compress_lightmaps", true, 2)]
        [TestCase("compress_lightmaps", false, 0)]
        public void DefinedLightingEnumsKeepNumericNamesBooleanCompressionAndAliases(string name, object value, int expected)
        {
            var settings = OwnedLightingSettings();
            var response = Send("bake_set_settings", new JObject { ["settings"] = new JObject { [name] = JToken.FromObject(value) } });
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            int actual = name.StartsWith("mixed", StringComparison.Ordinal) ? (int)settings.mixedBakeMode : (int)settings.lightmapCompression;
            Assert.AreEqual(expected, actual);
        }

        [TestCase("empty")]
        [TestCase("short")]
        [TestCase("number")]
        public void RejectedPositionsPreserveAllCoordinatesAndDirtyState(string kind)
        {
            LightProbeGroup group = OwnedGroup();
            Vector3[] before = group.probePositions;
            int beforeDirty = EditorUtility.GetDirtyCount(group);
            JArray positions =
                kind == "empty" ? new JArray() : new JArray { new JArray(9, 9, 9), kind == "short" ? new JArray(1, 2) : new JArray(1, 2, "bad") };
            var response = Send(
                "bake_set_probe_positions",
                new JObject { ["target"] = group.gameObject.GetInstanceIDCompat().ToString(), ["positions"] = positions }
            );
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            if (kind == "number")
                StringAssert.Contains("positions[1][2]", response.Value<string>("error"));
            CollectionAssert.AreEqual(before, group.probePositions);
            Assert.AreEqual(beforeDirty, EditorUtility.GetDirtyCount(group));
        }

        [Test]
        public void ValidPositionsUseExactOwnedIdAndPreserveNumericForms()
        {
            LightProbeGroup group = OwnedGroup();
            var response = Send(
                "bake_set_probe_positions",
                new JObject
                {
                    ["target"] = group.gameObject.GetInstanceIDCompat().ToString(),
                    ["positions"] = new JArray { new JArray(0, -1, "2", 99) },
                }
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            CollectionAssert.AreEqual(new[] { new Vector3(0, -1, 2) }, group.probePositions);
        }

        private JObject Send(string action, JObject fields)
        {
            fields["action"] = action;
            string requestedName = fields.Value<string>("name");
            try
            {
                return JObject.FromObject(ManageGraphics.HandleCommand(fields));
            }
            finally
            {
                // Capture only this uniquely named request result before assertions.
                foreach (GameObject go in ownedScene.GetRootGameObjects())
                    if (requestedName != null && go.name == requestedName && !ownedObjects.Contains(go))
                        ownedObjects.Add(go);
            }
        }

        private GameObject ReturnedObject(JObject response)
        {
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            int id = response["data"].Value<int>("instanceID");
            GameObject go = ownedScene.GetRootGameObjects().Single(root => root.GetInstanceIDCompat() == id);
            Assert.AreEqual(ownedScene, go.scene);
            return go;
        }

        private LightingSettings OwnedLightingSettings()
        {
            var settings = new LightingSettings { name = UniqueName() };
            ownedSettings.Add(settings);
            Lightmapping.lightingSettings = settings;
            return settings;
        }

        private LightProbeGroup OwnedGroup()
        {
            var go = new GameObject(UniqueName());
            ownedObjects.Add(go);
            Assert.AreEqual(ownedScene, go.scene);
            LightProbeGroup group = go.AddComponent<LightProbeGroup>();
            group.probePositions = new[] { new Vector3(1, 2, 3), new Vector3(-1, 0, 1) };
            return group;
        }

        private static string UniqueName() => "__McpLightingProbeIntegrity_" + Guid.NewGuid().ToString("N");
    }
}

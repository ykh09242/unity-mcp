using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace MCPForUnityTests.Editor.Tools
{
    public class MaterialLifetimeTests
    {
        private GameObject target;
        private Renderer renderer;
        private Material source;
        private string folder;
        private readonly HashSet<Material> generated = new HashSet<Material>();

        [SetUp]
        public void SetUp()
        {
            Undo.ClearAll();
            string nonce = Guid.NewGuid().ToString("N");
            folder = "Assets/McpMaterialLifetime_" + nonce;
            AssetDatabase.CreateFolder("Assets", "McpMaterialLifetime_" + nonce);
            source = new Material(Shader.Find("Standard")) { name = "McpMaterialLifetime_" + nonce };
            AssetDatabase.CreateAsset(source, folder + "/Source.mat");
            AssetDatabase.ImportAsset(folder + "/Source.mat", ImportAssetOptions.ForceSynchronousImport);
            source = AssetDatabase.LoadAssetAtPath<Material>(folder + "/Source.mat");
            target = GameObject.CreatePrimitive(PrimitiveType.Cube);
            renderer = target.GetComponent<Renderer>();
            renderer.sharedMaterials = new[] { source, source, source };
        }

        [TearDown]
        public void TearDown()
        {
            Undo.ClearAll();
            if (target != null)
                UnityEngine.Object.DestroyImmediate(target);
            foreach (Material material in generated)
                if (material != null && !AssetDatabase.Contains(material))
                    UnityEngine.Object.DestroyImmediate(material);
            generated.Clear();
            if (!string.IsNullOrEmpty(folder))
                AssetDatabase.DeleteAsset(folder);
        }

        [Test]
        public void RenderStateAndNestedWritesCannotChangeTheDefaultForAnotherRenderer()
        {
            var cached = RenderPipelineUtility.GetOrCreateDefaultSceneMaterial();
            var queue = cached.renderQueue;
            var color = cached.color;
            renderer.sharedMaterial = cached;
            var result = JObject.FromObject(
                ManageMaterial.HandleCommand(
                    new JObject
                    {
                        ["action"] = "set_render_state",
                        ["target"] = target.GetInstanceIDCompat().ToString(),
                        ["mode"] = "shared",
                        ["slot"] = 0,
                        ["renderState"] = new JObject { ["render_queue"] = 3010 },
                    }
                )
            );
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            foreach (var path in new[] { "sharedMaterial.color", "sharedMaterials[0]._Color" })
            {
                var rejection = MCPForUnity.Editor.Tools.GameObjects.GameObjectComponentHelpers.SetComponentPropertiesInternal(
                    target,
                    "MeshRenderer",
                    new JObject
                    {
                        [path] = new JObject
                        {
                            ["r"] = 1f,
                            ["g"] = 0f,
                            ["b"] = 0f,
                            ["a"] = 1f,
                        },
                    },
                    renderer
                );
                Assert.IsNotNull(rejection, path);
                StringAssert.Contains("cached default", Newtonsoft.Json.JsonConvert.SerializeObject(rejection));
            }
            Assert.AreEqual(queue, cached.renderQueue);
            Assert.AreEqual(color, RenderPipelineUtility.GetOrCreateDefaultSceneMaterial().color);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SharedColorNeverCreatesOrTintsACachedDefault(bool assign)
        {
            var cached = RenderPipelineUtility.GetOrCreateDefaultSceneMaterial();
            Assert.IsNotNull(cached);
            var color = cached.color;
            renderer.sharedMaterial = assign ? cached : null;
            var result = JObject.FromObject(
                ManageMaterial.HandleCommand(
                    new JObject
                    {
                        ["action"] = "set_renderer_color",
                        ["target"] = target.GetInstanceIDCompat().ToString(),
                        ["mode"] = "shared",
                        ["slot"] = 0,
                        ["color"] = new JArray(1, 0, 0, 1),
                    }
                )
            );
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(assign ? cached : null, renderer.sharedMaterial);
            Assert.AreEqual(color, cached.color);
        }

        [Test]
        public void InstanceColor_ClonesOnlySelectedSlotAndReusesIt()
        {
            Command("set_renderer_color", new JObject { ["color"] = new JArray(1, 0, 0, 1) });
            var clone = renderer.sharedMaterials[1];
            Assert.AreNotEqual(source, clone);
            Assert.AreEqual(source, renderer.sharedMaterials[0]);
            Assert.AreEqual(source, renderer.sharedMaterials[2]);
            for (int index = 0; index < 20; index++)
            {
                Command("set_renderer_color", new JObject { ["color"] = new JArray(0, 1, 0, 1) });
                Assert.AreEqual(clone, renderer.sharedMaterials[1]);
            }
            Assert.AreEqual(1, generated.Count);
            AssertNativeInstanceCount(1);
            Assert.AreEqual(Color.white, source.color);
        }

        [Test]
        public void InstanceAssignment_ReusesOneOwnedMaterial()
        {
            Material clone = null;
            for (int index = 0; index < 20; index++)
            {
                Command("assign_material_to_renderer", new JObject { ["materialPath"] = folder + "/Source.mat" });
                if (index == 0)
                    clone = renderer.sharedMaterials[1];
                else
                    Assert.AreEqual(clone, renderer.sharedMaterials[1]);
            }
            Assert.AreEqual(1, generated.Count);
            AssertNativeInstanceCount(1);
            Assert.AreNotEqual(source, clone);
        }

        [Test]
        public void InstanceRenderState_ReusesMaterialAndKeepsUndoRedo()
        {
            Command("set_render_state", new JObject { ["renderState"] = new JObject { ["render_queue"] = 2501 } });
            Material clone = renderer.sharedMaterials[1];
            Undo.FlushUndoRecordObjects();
            Command("set_render_state", new JObject { ["renderState"] = new JObject { ["render_queue"] = 2502 } });
            Undo.FlushUndoRecordObjects();
            Assert.AreEqual(clone, renderer.sharedMaterials[1]);
            Undo.PerformUndo();
            Assert.AreEqual(clone, renderer.sharedMaterials[1]);
            Assert.AreEqual(2501, clone.renderQueue);
            Undo.PerformRedo();
            Assert.AreEqual(clone, renderer.sharedMaterials[1]);
            Assert.AreEqual(2502, clone.renderQueue);
            Assert.AreEqual(source, renderer.sharedMaterials[0]);
            Assert.AreEqual(1, generated.Count);
            AssertNativeInstanceCount(1);
        }

        [Serializable]
        private sealed class MaterialHolder
        {
            public Material value;
        }

        private sealed class ArrayConsumer : ScriptableObject
        {
            public bool[] flags = new bool[512];
            public long[] counts = new long[512];
            public double[] samples = new double[512];
            public Vector3[] vertices = new Vector3[512];
            public Material[] slots = new Material[2];
            public MaterialHolder[] nested = { new MaterialHolder(), new MaterialHolder() };

            [SerializeReference]
            public object[] managed = { null, new MaterialHolder() };
        }

        [TestCase("slots", 2)]
        [TestCase("slots", 64)]
        [TestCase("nested", 2)]
        [TestCase("nested", 64)]
        [TestCase("managed", 2)]
        [TestCase("managed", 64)]
        public void ScalarArraysAreSkippedWithoutHidingLaterConsumers(string consumer, int count)
        {
            Command("set_render_state", new JObject { ["renderState"] = new JObject { ["render_queue"] = 2501 } });
            var clone = renderer.sharedMaterials[1];
            var asset = ScriptableObject.CreateInstance<ArrayConsumer>();
            try
            {
                Array.Resize(ref asset.slots, count);
                Array.Resize(ref asset.nested, count);
                Array.Resize(ref asset.managed, count);
                if (consumer == "slots")
                    asset.slots[1] = clone;
                else if (consumer == "nested")
                    asset.nested[1].value = clone;
                else
                    ((MaterialHolder)asset.managed[1]).value = clone;
                using (var serialized = new SerializedObject(asset))
                {
                    foreach (string name in new[] { "flags", "counts", "samples", "vertices", "slots", "nested", "managed" })
                    {
                        using var array = serialized.FindProperty(name);
                        Assert.AreEqual(name is "slots" or "nested" or "managed", SubAssetReferences.ArrayMayHoldReferences(array), name);
                    }
                }
                Command("set_render_state", new JObject { ["renderState"] = new JObject { ["render_queue"] = 2502 } });
                Assert.AreEqual(2501, clone.renderQueue);
                Assert.AreEqual(2502, renderer.sharedMaterials[1].renderQueue);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(asset);
            }
        }

        [TestCase(true, 1)]
        [TestCase(false, 2)]
        public void ClipScanStopsBeforeReadingUnneededBindings(bool stopAfterEvent, int expectedVisits)
        {
            var clip = new AnimationClip();
            try
            {
                MaterialClipReference.Assign(clip, "event", source);
                MaterialClipReference.Assign(clip, "curve", source);
                Assert.AreSame(source, MaterialClipReference.Read(clip, "curve"));
                int visits = 0;
                SubAssetReferences.VisitClip(
                    clip,
                    value =>
                    {
                        Assert.AreSame(source, value);
                        visits++;
                    },
                    () => stopAfterEvent && visits == 1
                );
                Assert.AreEqual(expectedVisits, visits);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(clip);
            }
        }

        [TestCase("scriptable")]
        [TestCase("event")]
        [TestCase("curve")]
        [TestCase("exposed")]
        [TestCase("director")]
        [TestCase("projector")]
        [TestCase("image")]
        [TestCase("terrain")]
        [TestCase("texture")]
        [TestCase("init")]
        [TestCase("single")]
        public void InstanceEditsRespectAdditionalMaterialConsumers(string mode)
        {
            Command("set_render_state", new JObject { ["renderState"] = new JObject { ["render_queue"] = 2501 } });
            Material clone = renderer.sharedMaterials[1];
            var other = new GameObject("Other", typeof(RectTransform), typeof(CanvasRenderer));
            var asset = ScriptableObject.CreateInstance<VerificationAsset>();
            CustomRenderTexture texture = null;
            AnimationClip clip = null;
            if (mode == "scriptable")
                asset.reference = clone;
            try
            {
                var key = new PropertyName("held-material");
                if (mode is "event" or "curve")
                {
                    clip = new AnimationClip();
                    if (mode == "event")
                        AssetDatabase.CreateAsset(clip, folder + "/Consumer.anim");
                    MaterialClipReference.Assign(clip, mode, clone);
                    if (mode == "curve")
                        EditorUtility.ClearDirty(clip);
                    Assert.AreEqual(mode == "event", EditorUtility.IsPersistent(clip));
                    Assert.AreEqual(mode == "event", EditorUtility.IsDirty(clip));
                    Assert.AreSame(clone, MaterialClipReference.Read(clip, mode));
                }
                if (mode == "exposed")
                    other.AddComponent<PrefabAssignmentFixture>().exposed.defaultValue = clone;
                if (mode == "director")
                    other.AddComponent<UnityEngine.Playables.PlayableDirector>().SetReferenceValue(key, clone);
                if (mode is "texture" or "init")
                {
                    texture = new CustomRenderTexture(16, 16);
                    if (mode == "texture")
                        texture.material = clone;
                    else
                        texture.initializationMaterial = clone;
                }
                if (mode == "terrain")
                    other.AddComponent<Terrain>().materialTemplate = clone;
#pragma warning disable CS0618 // Legacy projectors still own their material on newer Editors.
                if (mode == "projector")
                    other.AddComponent<Projector>().material = clone;
#pragma warning restore CS0618
                if (mode == "image")
                {
                    other.SetActive(false);
                    var type = Type.GetType("UnityEngine.UI.Image, UnityEngine.UI");
                    if (type == null)
                        Assert.Ignore("UGUI not installed.");
                    var image = other.AddComponent(type);
                    type.GetProperty("material").SetValue(image, clone);
                    Assert.AreSame(clone, type.GetProperty("material").GetValue(image));
                    Assert.AreEqual(0, other.GetComponent<CanvasRenderer>().materialCount);
                }
                Command("set_render_state", new JObject { ["renderState"] = new JObject { ["render_queue"] = 2502 } });
                if (clip != null)
                    Assert.AreSame(clone, MaterialClipReference.Read(clip, mode));
                if (mode == "exposed")
                    Assert.AreSame(clone, other.GetComponent<PrefabAssignmentFixture>().exposed.defaultValue);
                if (mode == "director")
                {
                    Assert.AreSame(clone, other.GetComponent<UnityEngine.Playables.PlayableDirector>().GetReferenceValue(key, out bool valid));
                    Assert.IsTrue(valid);
                }
                if (mode == "terrain")
                    Assert.AreSame(clone, other.GetComponent<Terrain>().materialTemplate);
#pragma warning disable CS0618
                if (mode == "projector")
                    Assert.AreSame(clone, other.GetComponent<Projector>().material);
#pragma warning restore CS0618
                Assert.AreEqual(2502, renderer.sharedMaterials[1].renderQueue);
                Assert.AreEqual(mode == "single" ? 2502 : 2501, clone.renderQueue);
            }
            finally
            {
                if (clip != null && !EditorUtility.IsPersistent(clip))
                    UnityEngine.Object.DestroyImmediate(clip);
                if (texture != null)
                    UnityEngine.Object.DestroyImmediate(texture);
                UnityEngine.Object.DestroyImmediate(asset);
                UnityEngine.Object.DestroyImmediate(other);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SkyboxMaterialIsNotEditedInPlace(bool global)
        {
            var previous = RenderSettings.skybox;
            var other = new GameObject("ExtraSkybox", typeof(Camera), typeof(Skybox));
            try
            {
                Command("set_render_state", new JObject { ["renderState"] = new JObject { ["render_queue"] = 2501 } });
                var original = renderer.sharedMaterials[1];
                if (global)
                    RenderSettings.skybox = original;
                else
                    other.GetComponent<Skybox>().material = original;
                Command("set_render_state", new JObject { ["renderState"] = new JObject { ["render_queue"] = 2502 } });
                Assert.AreEqual(original, global ? RenderSettings.skybox : other.GetComponent<Skybox>().material);
                Assert.AreEqual(2501, original.renderQueue);
                Assert.AreEqual(2502, renderer.sharedMaterials[1].renderQueue);
            }
            finally
            {
                if (global)
                    RenderSettings.skybox = previous;
                UnityEngine.Object.DestroyImmediate(other);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void MaterialUsedByCanvasIsNotEditedInPlace(bool pop)
        {
            Command("set_render_state", new JObject { ["renderState"] = new JObject { ["render_queue"] = 2501 } });
            Material clone = renderer.sharedMaterials[1];
            var other = new GameObject("SharedCanvasMaterial", typeof(RectTransform), typeof(CanvasRenderer));
            try
            {
                var c = other.GetComponent<CanvasRenderer>();
                if (pop)
                {
                    c.popMaterialCount = 1;
                    c.SetPopMaterial(clone, 0);
                }
                else
                {
                    c.materialCount = 1;
                    c.SetMaterial(clone, 0);
                }
                int before = clone.renderQueue;
                Command("set_render_state", new JObject { ["renderState"] = new JObject { ["render_queue"] = 2502 } });
                Assert.AreEqual(before, (pop ? c.GetPopMaterial(0) : c.GetMaterial(0)).renderQueue);
                Assert.AreNotEqual(clone, renderer.sharedMaterials[1]);
                Assert.AreEqual(2502, renderer.sharedMaterials[1].renderQueue);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(other);
            }
        }

        [Test]
        public void AnOwnedMaterialSharedElsewhere_IsClonedBeforeEditing()
        {
            Command("set_render_state", new JObject { ["renderState"] = new JObject { ["render_queue"] = 2501 } });
            Material clone = renderer.sharedMaterials[1];
            var other = GameObject.CreatePrimitive(PrimitiveType.Cube);
            try
            {
                other.GetComponent<Renderer>().sharedMaterial = clone;
                Command("set_render_state", new JObject { ["renderState"] = new JObject { ["render_queue"] = 2502 } });
                Assert.AreNotEqual(clone, renderer.sharedMaterials[1]);
                Assert.AreEqual(2501, other.GetComponent<Renderer>().sharedMaterial.renderQueue);
                Assert.AreEqual(2502, renderer.sharedMaterials[1].renderQueue);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(other);
            }
        }

        [Test]
        public void OwnedMaterialRegistry_ReleasesDestroyedOwners()
        {
            Command("set_render_state", new JObject { ["renderState"] = new JObject { ["render_queue"] = 2501 } });
            Type type = typeof(ManageMaterial).Assembly.GetType("MCPForUnity.Editor.Helpers.MaterialLifetimeStore");
            Assert.IsNotNull(type);
            var store = (ScriptableObject)
                type.GetProperty("instance", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy).GetValue(null);
            type.GetMethod("Prune", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(store, null);
            Assert.AreEqual(1, type.GetProperty("OwnedCount", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(store));
            UnityEngine.Object.DestroyImmediate(target);
            target = null;
            type.GetMethod("Prune", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(store, null);
            Assert.AreEqual(0, type.GetProperty("OwnedCount", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(store));
        }

        [UnityEngine.TestTools.UnityTest]
        public System.Collections.IEnumerator RedoAfterEmptyPruneRestartsOwnershipCleanup()
        {
            Type type = typeof(ManageMaterial).Assembly.GetType("MCPForUnity.Editor.Helpers.MaterialLifetimeStore", true);
            object store = type.GetProperty("instance", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy).GetValue(null);
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var prune = type.GetMethod("Prune", flags);
            var scheduled = type.GetField("scheduled", flags);
            // A previous test can leave a destroyed owner pending the ten-second prune.
            // Start the Undo group with the empty registry this regression requires.
            prune.Invoke(store, null);
            Assert.AreEqual(0, type.GetProperty("OwnedCount", flags).GetValue(store));
            // The Standard inspector validates the opaque queue on the next frame.
            // Keep a non-default value within that blend mode's range across Undo / Redo.
            Command("set_render_state", new JObject { ["renderState"] = new JObject { ["render_queue"] = 2101 } });
            yield return null;
            Assert.AreEqual(2101, renderer.sharedMaterials[1].renderQueue);
            Undo.FlushUndoRecordObjects();
            Undo.PerformUndo();
            yield return null;
            Assert.AreEqual(source, renderer.sharedMaterials[1]);
            prune.Invoke(store, null);
            Assert.IsFalse((bool)scheduled.GetValue(store), "An empty registry must stop polling.");
            Undo.PerformRedo();
            yield return null;
            Material restored = renderer.sharedMaterials[1];
            generated.Add(restored);
            Assert.AreEqual(2101, restored.renderQueue);
            Assert.AreEqual(1, type.GetProperty("OwnedCount", flags).GetValue(store));
            Assert.IsTrue((bool)scheduled.GetValue(store), "Redo must restart cleanup after restoring ownership entries.");
            Command("set_render_state", new JObject { ["renderState"] = new JObject { ["render_queue"] = 2102 } });
            Assert.AreEqual(2102, renderer.sharedMaterials[1].renderQueue);
            Assert.AreEqual(restored, renderer.sharedMaterials[1], "The restored ownership must keep subsequent edits on the same material.");
            AssertNativeInstanceCount(1);
            UnityEngine.Object.DestroyImmediate(target);
            target = null;
            Undo.ClearAll();
            prune.Invoke(store, null);
            Assert.AreEqual(0, type.GetProperty("OwnedCount", flags).GetValue(store));
            Assert.IsFalse((bool)scheduled.GetValue(store));
        }

        private void AssertNativeInstanceCount(int expected)
        {
            Assert.AreEqual(
                expected,
                UnityEngine
                    .Resources.FindObjectsOfTypeAll<Material>()
                    .Count(material => !EditorUtility.IsPersistent(material) && material.name.StartsWith(source.name, StringComparison.Ordinal)),
                "Count all native instances, including allocations no longer referenced by a renderer."
            );
        }

        private void Command(string action, JObject extra)
        {
            var request = new JObject
            {
                ["action"] = action,
                ["target"] = target.GetInstanceIDCompat().ToString(),
                ["mode"] = "instance",
                ["slot"] = 1,
            };
            request.Merge(extra);
            try
            {
                var result = JObject.FromObject(ManageMaterial.HandleCommand(request));
                Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            }
            finally
            {
                foreach (Material material in renderer.sharedMaterials)
                    if (material != null && material != source)
                        generated.Add(material);
            }
        }
    }

    internal static class MaterialClipReference
    {
        private static EditorCurveBinding Slot => EditorCurveBinding.PPtrCurve("", typeof(MeshRenderer), "m_Materials.Array.data[0]");

        internal static void Assign(AnimationClip clip, string source, Material value)
        {
            if (source == "event")
                AnimationUtility.SetAnimationEvents(
                    clip,
                    new[]
                    {
                        new AnimationEvent { functionName = "Sample", objectReferenceParameter = value },
                    }
                );
            else
                AnimationUtility.SetObjectReferenceCurve(
                    clip,
                    Slot,
                    new[]
                    {
                        new ObjectReferenceKeyframe { time = 0, value = value },
                    }
                );
            EditorUtility.SetDirty(clip);
        }

        internal static UnityEngine.Object Read(AnimationClip clip, string source) =>
            source == "event"
                ? AnimationUtility.GetAnimationEvents(clip).Single().objectReferenceParameter
                : AnimationUtility.GetObjectReferenceCurve(clip, Slot).Single().value;
    }
}

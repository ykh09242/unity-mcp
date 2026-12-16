using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;
#if UNITY_6000_0_OR_NEWER
using PhysicsMaterialType = UnityEngine.PhysicsMaterial;
#else
using PhysicsMaterialType = UnityEngine.PhysicMaterial;
#endif

namespace MCPForUnityTests.Editor.Resources
{
    public class GameObjectSerializationReadOnlyTests
    {
        [TestCase(0)]
        [TestCase(9)]
        [TestCase(-7)]
        public void PlainDateValues_PreserveOffsetAndFractionalTicks(int offsetHours)
        {
            var expected = new DateTimeOffset(2026, 10, 4, 1, 2, 3, TimeSpan.FromHours(offsetHours)).AddTicks(1234567);
            var actual = ConvertPlainValue(JToken.FromObject(expected));

            Assert.IsInstanceOf<DateTimeOffset>(actual);
            Assert.IsTrue(((DateTimeOffset)actual).EqualsExact(expected));
            Assert.AreEqual(JsonConvert.SerializeObject(expected), JsonConvert.SerializeObject(actual));
        }

        [TestCase(0)]
        [TestCase(9)]
        [TestCase(-7)]
        public void NestedDateValues_PreserveOffsets(int offsetHours)
        {
            var expected = new DateTimeOffset(2026, 10, 4, 1, 2, 3, TimeSpan.FromHours(offsetHours));
            var converted = (Dictionary<string, object>)ConvertPlainValue(JToken.FromObject(new { dates = new[] { expected } }));
            var actual = ((List<object>)converted["dates"])[0];

            Assert.IsInstanceOf<DateTimeOffset>(actual);
            Assert.IsTrue(((DateTimeOffset)actual).EqualsExact(expected));
        }

        [TestCase(DateTimeKind.Unspecified)]
        [TestCase(DateTimeKind.Utc)]
        [TestCase(DateTimeKind.Local)]
        public void PlainDateTimeValues_PreserveKind(DateTimeKind kind)
        {
            var expected = new DateTime(2026, 10, 4, 1, 2, 3, kind).AddTicks(1234567);
            var actual = ConvertPlainValue(JToken.FromObject(expected));

            Assert.IsInstanceOf<DateTime>(actual);
            Assert.AreEqual(expected, actual);
            Assert.AreEqual(kind, ((DateTime)actual).Kind);
        }

        [Test]
        public void PlainNullDateValue_RemainsNull() => Assert.IsNull(ConvertPlainValue(JValue.CreateNull()));

        [TestCase(0)]
        [TestCase(9)]
        [TestCase(-7)]
        public void ComponentMemberDateValues_PreserveWireOffset(int offsetHours)
        {
            var expected = new DateTimeOffset(2026, 10, 4, 1, 2, 3, TimeSpan.FromHours(offsetHours)).AddTicks(1234567);
            var properties = new Dictionary<string, object>();
            var add = typeof(GameObjectSerializer).GetMethod("AddSerializableValue", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(add);
            add.Invoke(null, new object[] { properties, "timestamp", typeof(DateTimeOffset), expected });

            Assert.IsInstanceOf<DateTimeOffset>(properties["timestamp"]);
            Assert.IsTrue(((DateTimeOffset)properties["timestamp"]).EqualsExact(expected));
            var wire = JsonConvert.SerializeObject(properties);
            var roundTrip = JsonConvert.DeserializeObject<Dictionary<string, DateTimeOffset>>(wire);
            Assert.IsTrue(roundTrip["timestamp"].EqualsExact(expected));
        }

        private static object ConvertPlainValue(JToken value)
        {
            var convert = typeof(GameObjectSerializer).GetMethod("ConvertJTokenToPlainObject", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(convert);
            return convert.Invoke(null, new object[] { value });
        }

        [Test]
        public void EditModeComponentReads_PreserveAssignedMaterialAndMeshReferences()
        {
            Assert.IsFalse(Application.isPlaying);
            AssertReadDoesNotInstantiate();
        }

        [UnityTest]
        public IEnumerator PlayModeComponentReads_PreserveAssignedMaterialAndMeshReferences()
        {
            yield return new EnterPlayMode();
            Assert.IsTrue(Application.isPlaying);
            AssertReadDoesNotInstantiate();
        }

        [UnityTearDown]
        public IEnumerator ExitPlayModeAfterTest()
        {
            if (Application.isPlaying)
                yield return new ExitPlayMode();
        }

        private static void AssertReadDoesNotInstantiate()
        {
            var go = new GameObject("ReadOnlySerialization_" + System.Guid.NewGuid().ToString("N"));
            Material first = null;
            Material second = null;
            Mesh mesh = null;
            try
            {
                Shader shader = TestUtilities.FindFirstShader("Standard", "Universal Render Pipeline/Lit");
                Assert.IsNotNull(shader);
                first = new Material(shader) { name = "ExistingRuntimeMaterial" };
                second = new Material(shader) { name = "SecondRuntimeMaterial" };
                mesh = new Mesh { name = "ExistingRuntimeMesh" };
                var renderer = go.AddComponent<MeshRenderer>();
                renderer.sharedMaterials = new[] { first, second };
                var filter = go.AddComponent<MeshFilter>();
                filter.sharedMesh = mesh;

                var rendererData = JObject.FromObject(GameObjectSerializer.GetComponentData(renderer));
                var meshData = JObject.FromObject(GameObjectSerializer.GetComponentData(filter));

                CollectionAssert.AreEqual(new[] { first, second }, renderer.sharedMaterials);
                Assert.AreSame(mesh, filter.sharedMesh);
                Assert.AreEqual(first.GetInstanceIDCompat(), rendererData["properties"]["material"]["instanceID"].Value<int>());
                Assert.AreEqual(second.GetInstanceIDCompat(), rendererData["properties"]["materials"][1]["instanceID"].Value<int>());
                Assert.AreEqual(mesh.GetInstanceIDCompat(), meshData["properties"]["mesh"]["instanceID"].Value<int>());

                renderer.sharedMaterials = new Material[] { null };
                filter.sharedMesh = null;
                rendererData = JObject.FromObject(GameObjectSerializer.GetComponentData(renderer));
                meshData = JObject.FromObject(GameObjectSerializer.GetComponentData(filter));
                Assert.AreEqual(JTokenType.Null, rendererData["properties"]["material"].Type);
                Assert.AreEqual(JTokenType.Null, meshData["properties"]["mesh"].Type);
            }
            finally
            {
                // Also clean up any unexpected copies if the regression fails on an older implementation.
                if (go.TryGetComponent(out MeshRenderer renderer))
                    foreach (Material material in renderer.sharedMaterials)
                        if (material != null && material != first && material != second)
                            Object.DestroyImmediate(material);
                var filter = go.GetComponent<MeshFilter>();
                if (filter != null && filter.sharedMesh != null && filter.sharedMesh != mesh)
                    Object.DestroyImmediate(filter.sharedMesh);
                Object.DestroyImmediate(go);
                if (first != null)
                    Object.DestroyImmediate(first);
                if (second != null)
                    Object.DestroyImmediate(second);
                if (mesh != null)
                    Object.DestroyImmediate(mesh);
            }
        }

        [TestCase(typeof(Animator), "speed", new string[] { "bodyPosition", "bodyRotation", "layerCount", "parameters", "parameterCount", "playbackTime" })]
#if MCP_FOR_UNITY_AI_MODULE
        [TestCase(typeof(UnityEngine.AI.NavMeshAgent), "speed", new string[] { "remainingDistance", "isStopped" })]
#endif
        public void DefaultReadSkipsUnavailableNativeProperties(Type type, string safe, string[] skipped)
        {
            var go = new GameObject("Uninitialized");
            var messages = new List<string>();
            void OnLog(string message, string stack, LogType level)
            {
                if (level != LogType.Log)
                    messages.Add(message);
            }
            try
            {
                var component = go.AddComponent(type);
                Application.logMessageReceived += OnLog;
                var data = JObject.FromObject(GameObjectSerializer.GetComponentData(component));
                Assert.IsEmpty(messages);
                Assert.NotNull(data["properties"][safe]);
                foreach (string name in skipped)
                {
                    Assert.IsNull(data["properties"][name]);
                    CollectionAssert.Contains(data["skippedProperties"].Values<string>().ToArray(), name);
                }
            }
            finally
            {
                Application.logMessageReceived -= OnLog;
                Object.DestroyImmediate(go);
            }
        }

        public sealed class NativeValues : MonoBehaviour
        {
            public AnimationCurve curve = AnimationCurve.Linear(0, 1, 2, 3);
            public Gradient gradient = new Gradient();
            public LayerMask mask = 7;
            public RectOffset offsets;
            public Vector2Int pair = new Vector2Int(4, 5);
            public Vector3Int vector = new Vector3Int(4, 5, 6);
            public RectInt rect = new RectInt(-1, 2, 30, 40);
            public BoundsInt bounds = new BoundsInt(1, 2, 3, 4, 5, 6);
            public Vector2Int[] nested = { new Vector2Int(8, 9) };
        }

        [TestCase(true)]
        [TestCase(false)]
        public void DefaultInspectionPreservesUnityValueTypes(bool includePrivate)
        {
            var go = new GameObject("NativeValues");
            try
            {
                var sample = go.AddComponent<NativeValues>();
                sample.offsets = new RectOffset(1, 2, 3, 4);
                sample.gradient.alphaKeys = new[] { new GradientAlphaKey(.25f, 0), new GradientAlphaKey(.8f, 1) };
                var p = JObject.FromObject(GameObjectSerializer.GetComponentData(sample, includePrivate, false))["properties"];
                Assert.AreEqual(sample.curve[1].value, (float)p["curve"]["keys"][1]["value"]);
                Assert.AreEqual(sample.gradient.alphaKeys[0].alpha, (float)p["gradient"]["alphaKeys"][0]["alpha"]);
                Assert.AreEqual(sample.mask.value, (int)p["mask"]["value"]);
                Assert.AreEqual(sample.offsets.bottom, (int)p["offsets"]["bottom"]);
                Assert.AreEqual(sample.pair.y, (int)p["pair"]["y"]);
                Assert.AreEqual(sample.vector.z, (int)p["vector"]["z"]);
                Assert.AreEqual(sample.rect.width, (int)p["rect"]["width"]);
                Assert.AreEqual(sample.bounds.size.z, (int)p["bounds"]["size"]["z"]);
                Assert.AreEqual(sample.nested[0].x, (int)p["nested"][0]["x"]);
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ColliderInspectionPreservesEmptyAndAssignedMaterial(bool evaluateGetters)
        {
            var go = new GameObject("ColliderInspection");
            var collider = go.AddComponent<BoxCollider>();
            var assigned = new PhysicsMaterialType("Shared collider material");
            try
            {
                foreach (var expected in new[] { null, assigned })
                {
                    collider.sharedMaterial = expected;
                    var snapshot = JObject.FromObject(GameObjectSerializer.GetComponentData(collider, true, evaluateGetters));
                    Assert.AreSame(expected, collider.sharedMaterial);
                    var properties = snapshot["properties"];
                    Assert.IsNotNull(properties["material"]);
                    Assert.IsTrue(JToken.DeepEquals(properties["material"], properties["sharedMaterial"]));
                    if (expected == null)
                        Assert.AreEqual(JTokenType.Null, properties["material"].Type);
                    else
                        Assert.AreEqual(expected.GetInstanceIDCompat(), properties["material"]["instanceID"].Value<int>());
                }
            }
            finally
            {
                if (collider.sharedMaterial != null && collider.sharedMaterial != assigned)
                    Object.DestroyImmediate(collider.sharedMaterial);
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(assigned);
            }
        }
    }
}

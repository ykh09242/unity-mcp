using System.Collections.Generic;
using System.Text.RegularExpressions;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Runtime.Helpers;
using MCPForUnity.Runtime.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace MCPForUnityTests.Editor.Tools
{
    public class ObjectReferenceProbe : MonoBehaviour
    {
        public Light lightReference;
        public Behaviour behaviour;
        public GameObject target;
        public int count;
        public Light[] lightReferences;
        public ObjectReferenceData data;
        public ObjectReferenceData[] entries;
        public Sprite icon;
        public List<Sprite> icons;
        public Sprite[] frames;
        public AnimationCurve curve;
        public Gradient gradient;
        public GUIStyle style;

        [SerializeField]
        private Light privateLight = null;
        public Light PrivateLight => privateLight;

        [SerializeField]
        private Light[] privateLights = null;
        public Light[] PrivateLights => privateLights;
        public List<Light> lightList;
    }

    [System.Serializable]
    public class ObjectReferenceData
    {
        [SerializeField]
        private int hiddenCount = 27;
        public int HiddenCount => hiddenCount;
        public RectOffset padding = new RectOffset(10, 20, 30, 40);
        public AnimationCurve curve;
        public Sprite icon;
        public List<Sprite> frames;
        public Light first;
        public List<Light> references;
    }

    public class ComponentOpsObjectReferenceTests
    {
        private GameObject owner;
        private GameObject source;
        private ObjectReferenceProbe probe;
        private Light light;

        [SetUp]
        public void SetUp()
        {
            owner = new GameObject("ObjectReferenceOwner");
            source = new GameObject("ObjectReferenceSource");
            probe = owner.AddComponent<ObjectReferenceProbe>();
            light = source.AddComponent<Light>();
        }

        [TearDown]
        public void TearDown()
        {
            Object.DestroyImmediate(owner);
            Object.DestroyImmediate(source);
        }

        private static JToken Reference(Object value, bool objectForm)
        {
            int id = value.GetInstanceIDCompat();
            return objectForm ? new JObject { ["instanceID"] = id } : new JValue(id);
        }

#if UNITY_6000_5_OR_NEWER
        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void EntityReference_RoundTripsScalarAndCollection(bool numeric, bool includeHandle)
        {
            var reference = JObject.FromObject(source, UnityJsonSerializer.Instance);
            Assert.AreEqual(JTokenType.String, reference["entityID"].Type);
            if (!includeHandle)
            {
                reference.Remove("instanceID");
                reference.Remove("name");
            }
            if (numeric)
                reference["entityID"] = JToken.Parse(reference["entityID"].ToString());

            Assert.IsTrue(ComponentOps.TryPrepareProperty(typeof(ObjectReferenceProbe), "lightReference", reference, out var apply, out string error), error);
            apply(probe);
            Assert.AreSame(light, probe.lightReference);
            Assert.IsTrue(ComponentOps.SetProperty(probe, "target", reference, out error), error);
            Assert.AreSame(source, probe.target);
            Assert.IsTrue(ComponentOps.SetProperty(probe, "lightReferences", new JArray(reference), out error), error);
            CollectionAssert.AreEqual(new[] { light }, probe.lightReferences);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void EntityReference_ConflictingLiveObjectsCannotSelectEither(bool numeric)
        {
            var other = owner.AddComponent<Light>();
            var reference = JObject.FromObject(light, UnityJsonSerializer.Instance);
            reference["instanceID"] = other.GetInstanceIDCompat();
            if (numeric)
                reference["entityID"] = JToken.Parse(reference["entityID"].ToString());
            AssertRefusedReference(reference);
        }

        [TestCase("18446744073709551615")]
        [TestCase("9223372036854775808")]
        public void EntityReference_HighBitsSurviveStringAndNumericParsing(string raw)
        {
            var full = ulong.Parse(raw);
            foreach (var token in new[] { new JValue(raw), JToken.Parse(raw) })
            {
                var reference = new JObject { ["instanceID"] = unchecked((int)full), ["entityID"] = token };
                Assert.AreEqual(full, UnityEngineObjectConverter.ReadReferenceIds(reference).entityId);
            }
        }
#endif

        [TestCase("true")]
        [TestCase("1.5")]
        [TestCase("-1")]
        [TestCase("18446744073709551616")]
        [TestCase("null")]
        public void EntityReference_MalformedIdCannotFallThroughToHandle(string invalid)
        {
            var reference = (JObject)Reference(light, true);
            reference["entityID"] = JToken.Parse(invalid);
            AssertRefusedReference(reference);
        }

        private void AssertRefusedReference(JObject reference)
        {
            var original = probe.lightReferences = new[] { light };
            Assert.IsFalse(ComponentOps.TryPrepareProperty(typeof(ObjectReferenceProbe), "lightReference", reference, out _, out string error));
            Assert.IsNotEmpty(error);
            Assert.IsFalse(ComponentOps.SetProperty(probe, "lightReference", reference, out error));
            Assert.IsNotEmpty(error);
            Assert.IsNull(probe.lightReference);
            var values = new JArray(Reference(light, true), reference);
            Assert.IsFalse(ComponentOps.TryPrepareProperty(typeof(ObjectReferenceProbe), "lightReferences", values, out _, out error));
            Assert.IsFalse(ComponentOps.SetProperty(probe, "lightReferences", values, out error));
            Assert.IsNotEmpty(error);
            Assert.AreSame(original, probe.lightReferences);
            LogAssert.NoUnexpectedReceived();
        }

        [TestCase(false)]
        [TestCase(true)]
        public void NativeCurvePatchDoesNotShareStorageEvenWhenRefused(bool nested)
        {
            var curve = AnimationCurve.Linear(0, 3, 1, 5);
            curve.postWrapMode = WrapMode.PingPong;
            probe.curve = curve;
            probe.data = new ObjectReferenceData { curve = curve };
            var patch = new JObject { ["preWrapMode"] = (int)WrapMode.Loop, ["wrong"] = 1 };
            var changes = nested ? new JObject { ["curve"] = patch } : patch;
            string member = nested ? "data" : "curve";
            Assert.IsFalse(ComponentOps.SetProperty(probe, member, changes, out _));
            Assert.AreSame(curve, nested ? probe.data.curve : probe.curve);
            Assert.AreNotEqual(WrapMode.Loop, curve.preWrapMode);
            patch.Remove("wrong");
            Assert.IsTrue(ComponentOps.SetProperty(probe, member, changes, out string error), error);
            var updated = nested ? probe.data.curve : probe.curve;
            Assert.AreNotSame(curve, updated);
            Assert.AreNotEqual(WrapMode.Loop, curve.preWrapMode);
            Assert.AreEqual(WrapMode.Loop, updated.preWrapMode);
            Assert.AreEqual(WrapMode.PingPong, updated.postWrapMode);
            CollectWrappers();
            CollectionAssert.AreEqual(curve.keys, updated.keys);
            Assert.AreEqual(4f, updated.Evaluate(0.5f), 0.001f);
        }

        [Test]
        public void LineRendererRepeatedCurvePatchesSurviveCollection()
        {
            var line = owner.AddComponent<LineRenderer>();
            line.widthCurve = AnimationCurve.Linear(0, 2, 1, 4);
            for (int i = 0; i < 30; i++)
                Assert.IsTrue(ComponentOps.SetProperty(line, "widthCurve", new JObject { ["preWrapMode"] = (int)WrapMode.Loop }, out string error), error);
            CollectWrappers();
            Assert.AreEqual(2, line.widthCurve.length);
            Assert.AreEqual(3f, line.widthCurve.Evaluate(0.5f), 0.001f);
        }

        private static void CollectWrappers()
        {
            System.GC.Collect();
            System.GC.WaitForPendingFinalizers();
            for (int i = 0; i < 200; i++)
                Assert.AreEqual(2, AnimationCurve.Linear(0, i, 1, i + 1).length);
        }

        [Test]
        public void GradientAndStylePatchCopyOnlyOwnedValues()
        {
            var gradient = probe.gradient = new Gradient();
            gradient.SetKeys(new[] { new GradientColorKey(Color.red, 0), new GradientColorKey(Color.blue, 1) }, gradient.alphaKeys);
            var space = typeof(Gradient).GetProperty("colorSpace");
            space?.SetValue(gradient, ColorSpace.Linear);
            var style = probe.style = new GUIStyle { fontSize = 16, wordWrap = true };
            Assert.IsTrue(ComponentOps.SetProperty(probe, "gradient", new JObject { ["mode"] = (int)GradientMode.Fixed }, out string error), error);
            Assert.IsTrue(ComponentOps.SetProperty(probe, "style", new JObject { ["fontSize"] = 20 }, out error), error);
            CollectWrappers();
            Assert.AreEqual(16, style.fontSize);
            Assert.IsTrue(probe.style.wordWrap);
            Assert.AreEqual(20, probe.style.fontSize);
            Assert.AreEqual(GradientMode.Blend, gradient.mode);
            Assert.AreEqual(GradientMode.Fixed, probe.gradient.mode);
            Assert.AreEqual(space?.GetValue(gradient), space?.GetValue(probe.gradient));
            CollectionAssert.AreEqual(gradient.colorKeys, probe.gradient.colorKeys);
            CollectionAssert.AreEqual(gradient.alphaKeys, probe.gradient.alphaKeys);
        }

        [Test]
        public void UnknownCollectionMemberIsRefusedBeforeAssignment()
        {
            var prior = probe.entries = new[] { new ObjectReferenceData { first = light } };
            var value = new JArray(new JObject { ["unknownMember"] = 1 });
            Assert.IsFalse(ComponentOps.SetProperty(probe, "entries", value, out _));
            Assert.AreSame(prior, probe.entries);
            Assert.IsFalse(ComponentOps.TryPrepareProperty(typeof(ObjectReferenceProbe), "entries", value, out _, out _));
        }

        [Test]
        public void PatchMembersPreserveTemplatesAndRejectUnknownFieldsAtomically()
        {
            var before = probe.data = new ObjectReferenceData { first = light };
            var patch = new JObject
            {
                ["hiddenCount"] = 33,
                ["padding"] = new JObject { ["left"] = 5 },
            };
            Assert.IsTrue(ComponentOps.SetProperty(probe, "data", patch, out string error), error);
            Assert.AreEqual(33, probe.data.HiddenCount);
            Assert.AreSame(light, probe.data.first);
            Assert.AreEqual(10, before.padding.left);
            Assert.AreEqual(5, probe.data.padding.left);
            Assert.AreEqual(20, probe.data.padding.right);
            Assert.AreEqual(40, probe.data.padding.bottom);
            var prior = probe.data;
            patch["padding"]["left"] = 9;
            patch["misspelled"] = 1;
            Assert.IsFalse(ComponentOps.SetProperty(probe, "data", patch, out error));
            Assert.IsFalse(ComponentOps.TryPrepareProperty(typeof(ObjectReferenceProbe), "data", patch, out _, out error));
            Assert.AreSame(prior, probe.data);
            Assert.AreEqual(5, prior.padding.left);
            patch.Remove("misspelled");
            Assert.IsTrue(ComponentOps.TryPrepareProperty(typeof(ObjectReferenceProbe), "data", patch, out var apply, out error), error);
            prior.padding.bottom = 73;
            apply(probe);
            Assert.AreEqual(73, probe.data.padding.bottom);
            Assert.AreEqual(9, probe.data.padding.left);
        }

        [Test]
        public void PrefabOwnerRefusesSceneReferencesAtAnyDepth()
        {
            string path = UnityEditor.AssetDatabase.GenerateUniqueAssetPath("Assets/RefOwner.prefab");
            try
            {
                var saved = UnityEditor.PrefabUtility.SaveAsPrefabAsset(source, path);
                var sceneLight = owner.AddComponent<Light>();
                Assert.Throws<System.ArgumentException>(() =>
                    PropertyConversion.CheckReferences(saved, new ObjectReferenceData { references = new List<Light> { sceneLight } })
                );
                Assert.DoesNotThrow(() => PropertyConversion.CheckReferences(saved, new ObjectReferenceData { first = saved.GetComponent<Light>() }));
            }
            finally
            {
                UnityEditor.AssetDatabase.DeleteAsset(path);
            }
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void SetProperty_ComponentReference_IntegerAndObjectFormsResolveSameComponent(bool objectForm, bool gameObjectId)
        {
            JToken value = Reference(gameObjectId ? (Object)source : light, objectForm);
            Assert.IsTrue(ComponentOps.SetProperty(probe, nameof(ObjectReferenceProbe.lightReference), value, out string error), error);
            Assert.AreSame(light, probe.lightReference);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SetProperty_BaseTypeReference_ResolvesDerivedComponent(bool objectForm)
        {
            Assert.IsTrue(ComponentOps.SetProperty(probe, "behaviour", Reference(source, objectForm), out string error), error);
            Assert.AreSame(light, probe.behaviour);
        }

        [TestCase("UnityEngine.UI.Button", false, false)]
        [TestCase("UnityEngine.UI.Button", true, false)]
        [TestCase("UnityEngine.UI.Button", false, true)]
        [TestCase("UnityEngine.UI.Button", true, true)]
        [TestCase("TMPro.TextMeshProUGUI", false, false)]
        [TestCase("TMPro.TextMeshProUGUI", true, false)]
        [TestCase("TMPro.TextMeshProUGUI", false, true)]
        [TestCase("TMPro.TextMeshProUGUI", true, true)]
        public void SetProperty_UiComponentReference_IntegerAndObjectFormsRoundTrip(string typeName, bool objectForm, bool gameObjectId)
        {
            var type = UnityTypeResolver.ResolveComponent(typeName);
            if (type == null)
                Assert.Ignore($"Optional UI component '{typeName}' is not installed.");
            var ui = new GameObject("UiReferenceSource", typeof(RectTransform));
            try
            {
                var component = ui.AddComponent(type);
                JToken value = Reference(gameObjectId ? (Object)ui : component, objectForm);
                Assert.IsTrue(ComponentOps.SetProperty(probe, "behaviour", value, out string error), error);
                Assert.AreSame(component, probe.behaviour);
            }
            finally
            {
                Object.DestroyImmediate(ui);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SetProperty_PrivateSerializedReference_ResolvesGameObjectComponent(bool objectForm)
        {
            Assert.IsTrue(ComponentOps.SetProperty(probe, "privateLight", Reference(source, objectForm), out string error), error);
            Assert.AreSame(light, probe.PrivateLight);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SetProperty_GameObjectReference_PreservesGameObject(bool objectForm)
        {
            Assert.IsTrue(ComponentOps.SetProperty(probe, "target", Reference(source, objectForm), out string error), error);
            Assert.AreSame(source, probe.target);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SetProperty_NativeObjectProperty_ResolvesIntegerAndObjectForms(bool objectForm)
        {
            var renderer = owner.AddComponent<SpriteRenderer>();
            var texture = new Texture2D(4, 4);
            var sprite = Sprite.Create(texture, new Rect(0, 0, 4, 4), Vector2.zero);
            try
            {
                Assert.IsTrue(ComponentOps.SetProperty(renderer, "sprite", Reference(sprite, objectForm), out string error), error);
                Assert.AreSame(sprite, renderer.sprite);
            }
            finally
            {
                Object.DestroyImmediate(sprite);
                Object.DestroyImmediate(texture);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SetProperty_WrongComponentType_FailsWithoutChangingReference(bool objectForm)
        {
            probe.lightReference = light;
            Assert.IsFalse(
                ComponentOps.SetProperty(probe, nameof(ObjectReferenceProbe.lightReference), Reference(owner.transform, objectForm), out string error)
            );
            Assert.IsNotEmpty(error);
            Assert.AreSame(light, probe.lightReference);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SetProperty_GameObjectWithoutRequiredComponent_FailsWithoutChangingReference(bool objectForm)
        {
            probe.lightReference = light;
            Assert.IsFalse(ComponentOps.SetProperty(probe, nameof(ObjectReferenceProbe.lightReference), Reference(owner, objectForm), out string error));
            Assert.IsNotEmpty(error);
            Assert.AreSame(light, probe.lightReference);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SetProperty_DestroyedReference_FailsWithoutChangingReference(bool objectForm)
        {
            probe.lightReference = light;
            var destroyed = new GameObject("DestroyedReference");
            JToken value = Reference(destroyed, objectForm);
            Object.DestroyImmediate(destroyed);
            Assert.IsFalse(ComponentOps.SetProperty(probe, nameof(ObjectReferenceProbe.lightReference), value, out string error));
            Assert.IsNotEmpty(error);
            Assert.AreSame(light, probe.lightReference);
        }

        [Test]
        public void SetProperty_NullReference_ClearsExistingReference()
        {
            probe.lightReference = light;
            Assert.IsTrue(ComponentOps.SetProperty(probe, nameof(ObjectReferenceProbe.lightReference), JValue.CreateNull(), out string error), error);
            Assert.IsNull(probe.lightReference);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SetProperty_MaterialArray_ResolvesReferencesAndExplicitNull(bool objectForm)
        {
            var renderer = owner.AddComponent<MeshRenderer>();
            var material = new Material(Shader.Find("Hidden/InternalErrorShader"));
            try
            {
                Assert.IsTrue(
                    ComponentOps.SetProperty(renderer, "sharedMaterials", new JArray(Reference(material, objectForm), JValue.CreateNull()), out string error),
                    error
                );
                CollectionAssert.AreEqual(new Material[] { material, null }, renderer.sharedMaterials);
            }
            finally
            {
                Object.DestroyImmediate(material);
            }
        }

        [TestCase("incompatible")]
        [TestCase("unresolved")]
        [TestCase("incompatible-integer")]
        [TestCase("unresolved-integer")]
        [TestCase("boolean")]
        [TestCase("integer-overflow")]
        [TestCase("fractional")]
        [TestCase("object")]
        [TestCase("array")]
        [TestCase("boolean-id")]
        [TestCase("fractional-id")]
        public void SetProperty_MaterialArray_InvalidLateReferencePreservesEntireArray(string invalidKind)
        {
            var renderer = owner.AddComponent<MeshRenderer>();
            var first = new Material(Shader.Find("Hidden/InternalErrorShader"));
            var second = new Material(Shader.Find("Hidden/InternalErrorShader"));
            var destroyed = new GameObject("DestroyedNestedReference");
            JToken unresolved = Reference(destroyed, true);
            Object.DestroyImmediate(destroyed);
            try
            {
                var original = new[] { first, second };
                renderer.sharedMaterials = original;
                JToken invalid = invalidKind switch
                {
                    "incompatible" => Reference(source.transform, true),
                    "unresolved" => unresolved,
                    "incompatible-integer" => Reference(source.transform, false),
                    "unresolved-integer" => unresolved["instanceID"].DeepClone(),
                    "boolean" => new JValue(true),
                    "integer-overflow" => new JValue((long)int.MaxValue + 1),
                    "fractional" => new JValue(1.5),
                    "object" => new JObject { ["unexpected"] = true },
                    "array" => new JArray(),
                    "boolean-id" => new JObject { ["instanceID"] = true },
                    "fractional-id" => new JObject { ["instanceID"] = 1.5 },
                    _ => throw new System.ArgumentOutOfRangeException(nameof(invalidKind)),
                };

                bool success = ComponentOps.SetProperty(renderer, "sharedMaterials", new JArray(Reference(second, true), invalid), out string error);

                CollectionAssert.AreEqual(original, renderer.sharedMaterials, "Invalid input must preserve every existing material reference.");
                Assert.IsFalse(success);
                Assert.IsNotEmpty(error);
                LogAssert.NoUnexpectedReceived();
            }
            finally
            {
                Object.DestroyImmediate(first);
                Object.DestroyImmediate(second);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SetPropertyCommand_InvalidMaterialArrayPreservesReferences(bool bulkProperties)
        {
            var renderer = owner.AddComponent<MeshRenderer>();
            var material = new Material(Shader.Find("Hidden/InternalErrorShader"));
            try
            {
                renderer.sharedMaterials = new[] { material };
                var value = new JArray(JValue.CreateNull(), Reference(source.transform, true));
                var parameters = new JObject
                {
                    ["action"] = "set_property",
                    ["target"] = owner.GetInstanceIDCompat(),
                    ["componentType"] = "MeshRenderer",
                };
                if (bulkProperties)
                    parameters["properties"] = new JObject { ["sharedMaterials"] = value };
                else
                {
                    parameters["property"] = "sharedMaterials";
                    parameters["value"] = value;
                }
                LogAssert.Expect(LogType.Warning, new Regex("\\[ManageComponents\\].*expected 'Material'"));

                var response = JObject.FromObject(ManageComponents.HandleCommand(parameters));

                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                CollectionAssert.AreEqual(new[] { material }, renderer.sharedMaterials);
                StringAssert.Contains("expected 'Material'", response["data"]["errors"].ToString());
                LogAssert.NoUnexpectedReceived();
            }
            finally
            {
                Object.DestroyImmediate(material);
            }
        }

        [Test]
        public void SetProperty_NullReferenceArray_ClearsExistingArray()
        {
            probe.lightReferences = new[] { light };
            Assert.IsTrue(ComponentOps.SetProperty(probe, nameof(ObjectReferenceProbe.lightReferences), JValue.CreateNull(), out string error), error);
            Assert.IsNull(probe.lightReferences);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SetProperty_NestedReferenceData_ResolvesListAndExplicitNull(bool objectForm)
        {
            var value = new JObject
            {
                ["first"] = Reference(light, objectForm),
                ["references"] = new JArray(Reference(source, objectForm), JValue.CreateNull()),
            };

            Assert.IsTrue(ComponentOps.SetProperty(probe, nameof(ObjectReferenceProbe.data), value, out string error), error);
            Assert.AreSame(light, probe.data.first);
            CollectionAssert.AreEqual(new Light[] { light, null }, probe.data.references);
        }

        [TestCase("lightReferences", false)]
        [TestCase("lightReferences", true)]
        [TestCase("privateLights", false)]
        [TestCase("privateLights", true)]
        [TestCase("lightList", false)]
        [TestCase("lightList", true)]
        public void SetPropertyCommand_ReferenceCollectionsAcceptMixedIdsAndNull(string propertyName, bool bulkProperties)
        {
            var value = new JArray(Reference(light, false), Reference(source, true), JValue.CreateNull());
            var parameters = new JObject
            {
                ["action"] = "set_property",
                ["target"] = owner.GetInstanceIDCompat(),
                ["componentType"] = typeof(ObjectReferenceProbe).FullName,
            };
            if (bulkProperties)
                parameters["properties"] = new JObject { [propertyName] = value };
            else
            {
                parameters["property"] = propertyName;
                parameters["value"] = value;
            }

            var response = JObject.FromObject(ManageComponents.HandleCommand(parameters));

            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            var actual =
                propertyName == "lightList" ? probe.lightList.ToArray()
                : propertyName == "privateLights" ? probe.PrivateLights
                : probe.lightReferences;
            CollectionAssert.AreEqual(new Light[] { light, light, null }, actual);
            LogAssert.NoUnexpectedReceived();
        }

        [TestCase("incompatible")]
        [TestCase("unresolved")]
        [TestCase("boolean")]
        public void SetProperty_NestedReferenceData_InvalidLateReferencePreservesExistingData(string invalidKind)
        {
            var original = new ObjectReferenceData
            {
                first = light,
                references = new List<Light> { light, light },
            };
            probe.data = original;
            var destroyed = new GameObject("DestroyedNestedDataReference");
            JToken unresolved = Reference(destroyed, true);
            Object.DestroyImmediate(destroyed);
            JToken invalid = invalidKind switch
            {
                "incompatible" => Reference(source.transform, true),
                "unresolved" => unresolved,
                "boolean" => new JValue(true),
                _ => throw new System.ArgumentOutOfRangeException(nameof(invalidKind)),
            };
            var value = new JObject { ["first"] = JValue.CreateNull(), ["references"] = new JArray(Reference(light, true), invalid) };

            bool success = ComponentOps.SetProperty(probe, nameof(ObjectReferenceProbe.data), value, out string error);

            Assert.AreSame(original, probe.data, "Invalid nested input must preserve the existing DTO.");
            Assert.AreSame(light, probe.data.first);
            CollectionAssert.AreEqual(new[] { light, light }, probe.data.references);
            Assert.IsFalse(success);
            Assert.IsNotEmpty(error);
            LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void DefaultObjectConverter_UnsupportedReferenceRetainsTolerantReadBehavior()
        {
            var serializer = new JsonSerializer();
            serializer.Converters.Add(new UnityEngineObjectConverter());
            LogAssert.Expect(LogType.Warning, new Regex("Unexpected token type 'Boolean' when deserializing Light"));

            Assert.IsNull(new JValue(true).ToObject<Light>(serializer));
        }

        [Test]
        public void SetProperty_IntegerScalar_RemainsScalarAndInvalidBooleanStillFails()
        {
            Assert.IsTrue(ComponentOps.SetProperty(probe, "count", new JValue(-42), out string error), error);
            Assert.AreEqual(-42, probe.count);
            LogAssert.Expect(LogType.Error, new Regex("\\[PropertyConversion\\] Property value conversion failed"));
            Assert.IsFalse(ComponentOps.SetProperty(probe, "count", new JValue(true), out error));
            Assert.AreEqual(-42, probe.count);
        }
    }
}

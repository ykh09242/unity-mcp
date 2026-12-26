using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MCPForUnity.Editor.Tools.Animation;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace MCPForUnityTests.Editor.Tools
{
    public class AnimationClipCollisionAsset : ScriptableObject
    {
        public int marker = 42;
    }

    // This audit compiles these regressions; native animation/asset behavior is not executed here.
    public class AnimationClipIntegrityTests
    {
        private string assetRoot;
        private bool ownsAssetRoot;
        private List<GameObject> ownedObjects;

        [SetUp]
        public void SetUp()
        {
            assetRoot = "Assets/__McpAnimationClipIntegrity_" + Guid.NewGuid().ToString("N");
            ownsAssetRoot = false;
            ownedObjects = new List<GameObject>();
            Assert.IsFalse(AssetDatabase.IsValidFolder(assetRoot));
        }

        [TearDown]
        public void TearDown()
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
                    Assert.IsTrue(assetRoot.StartsWith("Assets/__McpAnimationClipIntegrity_", StringComparison.Ordinal));
                    Assert.IsTrue(AssetDatabase.DeleteAsset(assetRoot), "Delete only the exact owned unique folder.");
                    ownsAssetRoot = false;
                }
            }
        }

        private void EnsureOwnedRoot()
        {
            if (ownsAssetRoot)
                return;
            string guid = AssetDatabase.CreateFolder("Assets", assetRoot.Substring("Assets/".Length));
            ownsAssetRoot = !string.IsNullOrEmpty(guid);
            Assert.IsTrue(ownsAssetRoot, "Capture successful ownership before any later assertion.");
        }

        private static JObject Call(JObject parameters) => JObject.FromObject(ManageAnimation.HandleCommand(parameters));

        private JObject CreateRequest(bool preset = false)
        {
            var request = new JObject
            {
                ["action"] = preset ? "clip_create_preset" : "clip_create",
                ["clip_path"] = assetRoot + "/Fixture.anim",
            };
            if (preset)
                request["preset"] = "bounce";
            return request;
        }

        private AnimationClip CreateClip()
        {
            EnsureOwnedRoot();
            var result = Call(CreateRequest());
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(assetRoot + "/Fixture.anim");
            Assert.IsNotNull(clip);
            Assert.IsTrue(EditorUtility.IsPersistent(clip));
            AnimationUtility.SetEditorCurve(
                clip,
                EditorCurveBinding.FloatCurve("", typeof(Transform), "localPosition.x"),
                new AnimationCurve(new Keyframe(0, 42), new Keyframe(1, 43))
            );
            AnimationUtility.SetAnimationEvents(
                clip,
                new[]
                {
                    new AnimationEvent { time = 0.2f, functionName = "Existing" },
                }
            );
            AssetDatabase.SaveAssets();
            return clip;
        }

        private static JObject Snapshot(AnimationClip clip)
        {
            var settings = AnimationUtility.GetAnimationClipSettings(clip);
            var curves = new JArray();
            foreach (var binding in AnimationUtility.GetCurveBindings(clip).OrderBy(b => b.path + "|" + b.propertyName))
            {
                var curve = AnimationUtility.GetEditorCurve(clip, binding);
                var keys = new JArray();
                foreach (var key in curve.keys)
                    keys.Add(new JArray(key.time, key.value, key.inTangent, key.outTangent, key.inWeight, key.outWeight, (int)key.weightedMode));
                curves.Add(
                    new JObject
                    {
                        ["path"] = binding.path,
                        ["property"] = binding.propertyName,
                        ["type"] = binding.type.FullName,
                        ["keys"] = keys,
                    }
                );
            }
            var events = new JArray();
            foreach (var e in AnimationUtility.GetAnimationEvents(clip))
                events.Add(
                    new JObject
                    {
                        ["time"] = e.time,
                        ["function"] = e.functionName,
                        ["float"] = e.floatParameter,
                        ["int"] = e.intParameter,
                        ["string"] = e.stringParameter,
                    }
                );
            return new JObject
            {
                ["frameRate"] = clip.frameRate,
                ["legacy"] = clip.legacy,
                ["loop"] = settings.loopTime,
                ["stop"] = settings.stopTime,
                ["curves"] = curves,
                ["events"] = events,
            };
        }

        [TestCase("length")]
        [TestCase("frame_rate")]
        [TestCase("preset")]
        [TestCase("loop")]
        public void MalformedCreateSettingDoesNotCreateFolder(string setting)
        {
            var request = CreateRequest();
            request[setting] = "bad";
            var result = Call(request);
            LogAssert.NoUnexpectedReceived();
            ownsAssetRoot = AssetDatabase.IsValidFolder(assetRoot); // Retain cleanup ownership if this regression returns.
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.IsFalse(ownsAssetRoot);
        }

        [Test]
        public void UnknownPresetDoesNotCreateFolder()
        {
            var request = CreateRequest(true);
            request["preset"] = "unknown";
            var result = Call(request);
            ownsAssetRoot = AssetDatabase.IsValidFolder(assetRoot);
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.IsFalse(ownsAssetRoot);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CreateClip_RejectsUnimportedOccupant(bool preset)
        {
            EnsureOwnedRoot();
            string path = assetRoot + "/Fixture.anim";
            byte[] bytes = { 10, 20, 30, 40 };
            foreach (bool orphanMeta in new[] { false, true })
            {
                string occupied = orphanMeta ? path + ".meta" : path;
                File.WriteAllBytes(occupied, bytes);
                try
                {
                    JObject result = Call(CreateRequest(preset));
                    Assert.IsFalse(result.Value<bool>("success"), result.ToString());
                    StringAssert.Contains("already exists", result.Value<string>("message"));
                    CollectionAssert.AreEqual(bytes, File.ReadAllBytes(occupied));
                    Assert.IsFalse(File.Exists(orphanMeta ? path : path + ".meta"));
                }
                finally
                {
                    File.Delete(occupied);
                }
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ExistingNonClipAssetIsPreserved(bool preset)
        {
            EnsureOwnedRoot();
            var original = ScriptableObject.CreateInstance<AnimationClipCollisionAsset>();
            try
            {
                string path = assetRoot + "/Fixture.anim";
                AssetDatabase.CreateAsset(original, path);
                AssetDatabase.SaveAssets();
                Assert.IsTrue(EditorUtility.IsPersistent(original), "The collision fixture must establish a real existing native asset.");
                string guid = AssetDatabase.AssetPathToGUID(path);
                var result = Call(CreateRequest(preset));
                Assert.IsFalse(result.Value<bool>("success"));
                Assert.AreSame(original, AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(path));
                Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));
                Assert.AreEqual(42, original.marker);
            }
            finally
            {
                if (original != null && !EditorUtility.IsPersistent(original))
                    UnityEngine.Object.DestroyImmediate(original);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ExistingClipIsPreserved(bool preset)
        {
            var clip = CreateClip();
            var before = Snapshot(clip);
            string guid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(clip));
            var result = Call(CreateRequest(preset));
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.IsTrue(JToken.DeepEquals(before, Snapshot(clip)));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(clip)));
        }

        [TestCase("clip_set_curve", "string")]
        [TestCase("clip_set_curve", "short-array")]
        [TestCase("clip_set_curve", "null")]
        [TestCase("clip_add_curve", "string")]
        [TestCase("clip_add_curve", "short-array")]
        [TestCase("clip_add_curve", "null")]
        public void MalformedMixedKeyframeRowsPreserveWholeClip(string action, string badShape)
        {
            var clip = CreateClip();
            var before = Snapshot(clip);
            JToken malformed =
                badShape == "string" ? new JValue("bad")
                : badShape == "short-array" ? (JToken)new JArray(0)
                : JValue.CreateNull();
            var result = Call(
                new JObject
                {
                    ["action"] = action,
                    ["clip_path"] = AssetDatabase.GetAssetPath(clip),
                    ["property_path"] = "localPosition.x",
                    ["keys"] = new JArray(new JArray(0, 1), malformed),
                }
            );
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.IsTrue(JToken.DeepEquals(before, Snapshot(clip)), "Preserve actual curves, tangents, events and settings.");
        }

        [Test]
        public void ValidScalarDefaultsAndShorthandExtrasRemainSupported()
        {
            var clip = CreateClip();
            var result = Call(
                new JObject
                {
                    ["action"] = "clip_set_curve",
                    ["clip_path"] = AssetDatabase.GetAssetPath(clip),
                    ["property_path"] = "localPosition.x",
                    ["keys"] = new JArray(
                        new JArray(0, 1, 99),
                        new JObject
                        {
                            ["time"] = 1,
                            ["value"] = 2,
                            ["in_tangent"] = "3",
                        },
                        new JObject { ["time"] = 2 }
                    ),
                }
            );
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var curve = AnimationUtility.GetEditorCurve(clip, EditorCurveBinding.FloatCurve("", typeof(Transform), "localPosition.x"));
            Assert.AreEqual(3, curve.length);
            Assert.AreEqual(1, curve.keys[0].value);
            Assert.AreEqual(3, curve.keys[1].inTangent);
            Assert.AreEqual(0, curve.keys[2].value);
        }

        [TestCase(WeightedMode.None)]
        [TestCase(WeightedMode.In)]
        [TestCase(WeightedMode.Out)]
        [TestCase(WeightedMode.Both)]
        public void ScalarWeightsEnableOnlySuppliedSides(WeightedMode expected)
        {
            var clip = CreateClip();
            var key = new JObject { ["time"] = 0, ["value"] = 1 };
            if ((expected & WeightedMode.In) != 0)
                key["in_weight"] = 0.2f;
            if ((expected & WeightedMode.Out) != 0)
                key["out_weight"] = 0.8f;
            var result = Call(
                new JObject
                {
                    ["action"] = "clip_set_curve",
                    ["clip_path"] = AssetDatabase.GetAssetPath(clip),
                    ["property_path"] = "localPosition.x",
                    ["keys"] = new JArray(key),
                }
            );
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var actual = AnimationUtility.GetEditorCurve(clip, EditorCurveBinding.FloatCurve("", typeof(Transform), "localPosition.x")).keys[0];
            Assert.AreEqual(expected, actual.weightedMode);
            if ((expected & WeightedMode.In) != 0)
                Assert.AreEqual(0.2f, actual.inWeight);
            if ((expected & WeightedMode.Out) != 0)
                Assert.AreEqual(0.8f, actual.outWeight);
        }

        [TestCase(WeightedMode.None)]
        [TestCase(WeightedMode.In)]
        [TestCase(WeightedMode.Out)]
        [TestCase(WeightedMode.Both)]
        public void ExplicitScalarWeightedModeIsPreserved(WeightedMode expected)
        {
            var clip = CreateClip();
            var result = Call(
                new JObject
                {
                    ["action"] = "clip_set_curve",
                    ["clip_path"] = AssetDatabase.GetAssetPath(clip),
                    ["property_path"] = "localPosition.x",
                    ["keys"] = new JArray(
                        new JObject
                        {
                            ["time"] = 0,
                            ["value"] = 1,
                            ["in_weight"] = 0.2f,
                            ["out_weight"] = 0.8f,
                            ["weighted_mode"] = expected.ToString(),
                        }
                    ),
                }
            );
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var actual = AnimationUtility.GetEditorCurve(clip, EditorCurveBinding.FloatCurve("", typeof(Transform), "localPosition.x")).keys[0];
            Assert.AreEqual(expected, actual.weightedMode);
            Assert.AreEqual(0.2f, actual.inWeight);
            Assert.AreEqual(0.8f, actual.outWeight);
        }

        [Test]
        public void LateNonfiniteKeyPreservesWholeClip(
            [Values("clip_set_curve", "clip_add_curve", "clip_set_vector_curve")] string action,
            [Values("time", "value")] string field,
            [Values("NaN", "Infinity", "-Infinity")] string bad
        )
        {
            var clip = CreateClip();
            var before = Snapshot(clip);
            bool vector = action == "clip_set_vector_curve";
            var first = new JObject { ["time"] = 0, ["value"] = vector ? (JToken)new JArray(1, 2, 3) : new JValue(1) };
            var late = new JObject { ["time"] = 1, ["value"] = vector ? (JToken)new JArray(4, 5, 6) : new JValue(4) };
            if (field == "value" && vector)
                ((JArray)late["value"])[1] = bad;
            else
                late[field] = bad;
            var result = Call(
                new JObject
                {
                    ["action"] = action,
                    ["clip_path"] = AssetDatabase.GetAssetPath(clip),
                    ["property_path"] = vector ? "localPosition" : "localPosition.x",
                    ["keys"] = new JArray(first, late),
                }
            );
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            Assert.IsTrue(JToken.DeepEquals(before, Snapshot(clip)), "Reject the complete request before altering any curve, event or setting.");
        }

        [Test]
        public void LateInvalidScalarWeightPreservesWholeClip(
            [Values("clip_set_curve", "clip_add_curve")] string action,
            [Values("in_weight", "out_weight")] string side,
            [Values("NaN", "Infinity", "-Infinity", "-0.1", "1.1")] string bad
        )
        {
            var clip = CreateClip();
            var before = Snapshot(clip);
            var result = Call(
                new JObject
                {
                    ["action"] = action,
                    ["clip_path"] = AssetDatabase.GetAssetPath(clip),
                    ["property_path"] = "localPosition.x",
                    ["keys"] = new JArray(
                        new JObject { ["time"] = 0, ["value"] = 1 },
                        new JObject
                        {
                            ["time"] = 1,
                            ["value"] = 2,
                            [side] = bad,
                        }
                    ),
                }
            );
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            Assert.IsTrue(JToken.DeepEquals(before, Snapshot(clip)), "Validate all supplied weights before changing any curve.");
        }

        [Test]
        public void ScalarWeightEndpointsAreSupported([Values("in_weight", "out_weight")] string side, [Values(0f, 1f)] float weight)
        {
            var clip = CreateClip();
            var result = Call(
                new JObject
                {
                    ["action"] = "clip_set_curve",
                    ["clip_path"] = AssetDatabase.GetAssetPath(clip),
                    ["property_path"] = "localPosition.x",
                    ["keys"] = new JArray(
                        new JObject
                        {
                            ["time"] = 0,
                            ["value"] = 1,
                            [side] = weight,
                        }
                    ),
                }
            );
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var actual = AnimationUtility.GetEditorCurve(clip, EditorCurveBinding.FloatCurve("", typeof(Transform), "localPosition.x")).keys[0];
            Assert.AreEqual(side == "in_weight" ? WeightedMode.In : WeightedMode.Out, actual.weightedMode);
            Assert.AreEqual(weight, side == "in_weight" ? actual.inWeight : actual.outWeight);
        }

        [Test]
        public void InfiniteStepTangentRemainsSupported(
            [Values("in_tangent", "out_tangent")] string side,
            [Values("Infinity", "-Infinity", double.PositiveInfinity, double.NegativeInfinity, float.PositiveInfinity, float.NegativeInfinity)] object tangent
        )
        {
            var clip = CreateClip();
            var result = Call(
                new JObject
                {
                    ["action"] = "clip_set_curve",
                    ["clip_path"] = AssetDatabase.GetAssetPath(clip),
                    ["property_path"] = "localPosition.x",
                    ["keys"] = new JArray(
                        new JObject
                        {
                            ["time"] = 0,
                            ["value"] = 1,
                            [side] = JToken.FromObject(tangent),
                        },
                        new JObject { ["time"] = 1, ["value"] = 2 }
                    ),
                }
            );
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var actual = AnimationUtility.GetEditorCurve(clip, EditorCurveBinding.FloatCurve("", typeof(Transform), "localPosition.x")).keys[0];
            float expected = tangent is string text ? (text.StartsWith("-") ? float.NegativeInfinity : float.PositiveInfinity) : Convert.ToSingle(tangent);
            Assert.AreEqual(expected, side == "in_tangent" ? actual.inTangent : actual.outTangent);
        }

        [Test]
        public void InvalidLateTangentPreservesWholeClip(
            [Values("clip_set_curve", "clip_add_curve")] string action,
            [Values("in_tangent", "out_tangent")] string side,
            [Values("NaN", true, 1e100, "1e100")] object bad
        )
        {
            // Given an existing clip with curves, events and settings.
            var clip = CreateClip();
            var before = Snapshot(clip);
            // When an otherwise valid request contains a malformed tangent on a late key.
            var result = Call(
                new JObject
                {
                    ["action"] = action,
                    ["clip_path"] = AssetDatabase.GetAssetPath(clip),
                    ["property_path"] = "localPosition.x",
                    ["keys"] = new JArray(
                        new JObject { ["time"] = 0, ["value"] = 1 },
                        new JObject
                        {
                            ["time"] = 1,
                            ["value"] = 2,
                            [side] = JToken.FromObject(bad),
                        }
                    ),
                }
            );
            // Then validation fails without changing the clip or reporting an internal error.
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            Assert.IsTrue(JToken.DeepEquals(before, Snapshot(clip)));
            LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void NonfiniteShorthandPreservesWholeClip()
        {
            var clip = CreateClip();
            var before = Snapshot(clip);
            var result = Call(
                new JObject
                {
                    ["action"] = "clip_set_curve",
                    ["clip_path"] = AssetDatabase.GetAssetPath(clip),
                    ["property_path"] = "localPosition.x",
                    ["keys"] = new JArray(new JArray(0, 1), new JArray(1, "NaN")),
                }
            );
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            Assert.IsTrue(JToken.DeepEquals(before, Snapshot(clip)));
        }

        [Test]
        public void ValidVectorCreatesThreeFiniteCurves()
        {
            var clip = CreateClip();
            var result = Call(
                new JObject
                {
                    ["action"] = "clip_set_vector_curve",
                    ["clip_path"] = AssetDatabase.GetAssetPath(clip),
                    ["property"] = "localPosition",
                    ["keys"] = new JArray(
                        new JObject { ["time"] = 0, ["value"] = new JArray(1, 2, 3) },
                        new JObject { ["time"] = 1, ["value"] = new JArray(4, 5, 6) }
                    ),
                }
            );
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            for (int axis = 0; axis < 3; axis++)
            {
                var curve = AnimationUtility.GetEditorCurve(clip, EditorCurveBinding.FloatCurve("", typeof(Transform), "localPosition." + "xyz"[axis]));
                Assert.AreEqual(2, curve.length);
                Assert.AreEqual(axis + 1, curve.keys[0].value);
                Assert.AreEqual(axis + 4, curve.keys[1].value);
            }
        }

        [Test]
        public void LateInvalidVectorPreservesWholeClip()
        {
            var clip = CreateClip();
            var before = Snapshot(clip);
            var result = Call(
                new JObject
                {
                    ["action"] = "clip_set_vector_curve",
                    ["clip_path"] = AssetDatabase.GetAssetPath(clip),
                    ["property"] = "localPosition",
                    ["keys"] = new JArray(
                        new JObject { ["time"] = 0, ["value"] = new JArray(1, 2, 3) },
                        new JObject { ["time"] = 1, ["value"] = new JArray(4, "bad", 6) }
                    ),
                }
            );
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.IsTrue(JToken.DeepEquals(before, Snapshot(clip)));
            LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void LateInvalidEventPreservesWholeClip()
        {
            var clip = CreateClip();
            var before = Snapshot(clip);
            var result = Call(
                new JObject
                {
                    ["action"] = "clip_add_event",
                    ["clip_path"] = AssetDatabase.GetAssetPath(clip),
                    ["function_name"] = "New",
                    ["float_parameter"] = 1,
                    ["int_parameter"] = "bad",
                }
            );
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.IsTrue(JToken.DeepEquals(before, Snapshot(clip)));
            LogAssert.NoUnexpectedReceived();
        }

        [TestCase("bounce")]
        [TestCase("rotate")]
        [TestCase("pulse")]
        [TestCase("fade")]
        [TestCase("shake")]
        [TestCase("hover")]
        [TestCase("spin")]
        [TestCase("sway")]
        [TestCase("bob")]
        [TestCase("wiggle")]
        [TestCase("blink")]
        [TestCase("slide_in")]
        [TestCase("elastic")]
        [TestCase("grow")]
        [TestCase("shrink")]
        public void ValidPresetCreatesPersistentNonLegacyCurves(string preset)
        {
            EnsureOwnedRoot();
            var request = CreateRequest(true);
            request["preset"] = preset.ToUpperInvariant();
            request["loop"] = false;
            var result = Call(request);
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(assetRoot + "/Fixture.anim");
            Assert.IsNotNull(clip);
            Assert.IsTrue(EditorUtility.IsPersistent(clip));
            Assert.IsFalse(clip.legacy);
            Assert.IsFalse(AnimationUtility.GetAnimationClipSettings(clip).loopTime);
            Assert.Greater(AnimationUtility.GetCurveBindings(clip).Length, 0);
        }

        [TestCase("rotate", 0.25f, 90f, true)]
        [TestCase("spin", 0.25f, 90f, false)]
        [TestCase("sway", 0.25f, 1f, false)]
        [TestCase("wiggle", 0f, 1f, false)]
        public void RotationPresetAnimatesTransform(string preset, float sampleTime, float expectedAngle, bool yAxis)
        {
            // Given a preset clip and an owned Transform in its initial rotation.
            EnsureOwnedRoot();
            var request = CreateRequest(true);
            request["preset"] = preset;
            request["duration"] = 1;
            request["amplitude"] = 1;
            var result = Call(request);
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(assetRoot + "/Fixture.anim");
            var target = new GameObject("RotationSample");
            ownedObjects.Add(target);
            // When Unity samples the generated clip onto the Transform.
            clip.SampleAnimation(target, sampleTime);
            // Then the selected axis reaches the intended angle through a real animation binding.
            var expected = Quaternion.Euler(yAxis ? new Vector3(0, expectedAngle, 0) : new Vector3(0, 0, expectedAngle));
            Assert.That(Quaternion.Angle(expected, target.transform.localRotation), Is.LessThan(0.1f));
        }

        [TestCase("clip_set_vector_curve")]
        [TestCase("clip_set_curve")]
        [TestCase("clip_add_curve")]
        public void EulerWriteCannotSilentlyLoseToAnExistingQuaternion(string action)
        {
            var clip = CreateClip();
            string path = AssetDatabase.GetAssetPath(clip);
            var expected = Quaternion.Euler(0, 30, 0);
            for (int axis = 0; axis < 4; axis++)
                AnimationUtility.SetEditorCurve(
                    clip,
                    EditorCurveBinding.FloatCurve("", typeof(Transform), "m_LocalRotation." + "xyzw"[axis]),
                    AnimationCurve.Constant(0, 1, expected[axis])
                );
            AssetDatabase.SaveAssetIfDirty(clip);
            bool vector = action == "clip_set_vector_curve";
            var request = new JObject
            {
                ["action"] = action,
                ["clip_path"] = path,
                ["property_path"] = vector ? "localEulerAngles" : "localEulerAngles.y",
                ["keys"] = vector ? JArray.Parse(@"[{'time':0,'value':[0,90,0]}]") : JArray.Parse("[[0,90]]"),
            };
            var reply = Call(request);
            Assert.IsFalse(reply.Value<bool>("success"), reply.ToString());
            StringAssert.Contains("m_LocalRotation", reply.ToString());
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            var target = new GameObject("Quaternion sample");
            ownedObjects.Add(target);
            clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
            clip.SampleAnimation(target, .5f);
            Assert.Less(Quaternion.Angle(expected, target.transform.localRotation), .1f);
            request["relative_path"] = "Child";
            var control = Call(request);
            Assert.IsTrue(control.Value<bool>("success"), control.ToString());
        }

        [TestCase(true)]
        [TestCase(false)]
        public void EulerCurvesAndReplacementSurviveReload(bool vector)
        {
            var clip = CreateClip();
            string path = AssetDatabase.GetAssetPath(clip);
            var request = new JObject
            {
                ["action"] = vector ? "clip_set_vector_curve" : "clip_set_curve",
                ["clip_path"] = path,
                ["property_path"] = vector ? "localEulerAngles" : "localEulerAngles.y",
                ["keys"] = vector ? JArray.Parse(@"[{'time':0,'value':[0,0,0]},{'time':1,'value':[0,720,0]}]") : JArray.Parse("[[0,0],[1,360]]"),
            };
            var reply = Call(request);
            Assert.IsTrue(reply.Value<bool>("success"), reply.ToString());
            StringAssert.Contains("localEulerAnglesRaw", reply["data"].ToString());
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
            var binding = EditorCurveBinding.FloatCurve("", typeof(Transform), "localEulerAnglesRaw.y");
            Assert.AreEqual(vector ? 720 : 360, AnimationUtility.GetEditorCurve(clip, binding).Evaluate(1));
            var target = new GameObject("Curve sample");
            ownedObjects.Add(target);
            clip.SampleAnimation(target, 0.25f);
            Assert.That(Quaternion.Angle(Quaternion.identity, target.transform.localRotation), Is.GreaterThan(10f));
            request["action"] = "clip_add_curve";
            request["property_path"] = "localEulerAngles.y";
            request["keys"] = JArray.Parse("[[1,82],[2,95]]");
            reply = Call(request);
            Assert.IsTrue(reply.Value<bool>("success"), reply.ToString());
            Assert.AreEqual(1, (int)reply["data"]["added"]);
            Assert.AreEqual(1, (int)reply["data"]["replaced"]);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            Assert.AreEqual(82, AnimationUtility.GetEditorCurve(AssetDatabase.LoadAssetAtPath<AnimationClip>(path), binding).Evaluate(1));
        }

        [TestCase("pulse")]
        [TestCase("rotate")]
        [TestCase("spin")]
        [TestCase("shake")]
        [TestCase("sway")]
        [TestCase("hover")]
        [TestCase("bob")]
        [TestCase("bounce")]
        [TestCase("wiggle")]
        [TestCase("blink")]
        [TestCase("elastic")]
        [TestCase("grow")]
        [TestCase("shrink")]
        [TestCase("slide_in")]
        public void TargetedPresetsRetainPoseOnAllAxes(string preset)
        {
            EnsureOwnedRoot();
            var target = new GameObject("Pose" + Guid.NewGuid().ToString("N"));
            ownedObjects.Add(target);
            var position = target.transform.localPosition = new Vector3(7, 8, 9);
            var rotation = target.transform.localRotation = Quaternion.Euler(10, 20, 30);
            var scale = target.transform.localScale = new Vector3(3, 2, 3);
            var request = CreateRequest(true);
            request["preset"] = preset;
            request["loop"] = false;
            request["target"] = target.name;
            var reply = Call(request);
            Assert.IsTrue(reply.Value<bool>("success"), reply.ToString());
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(assetRoot + "/Fixture.anim");
            clip.SampleAnimation(target, 0);
            if (preset == "shake")
                Assert.Less(Vector3.Distance(position + new Vector3(1, 0, -.5f), target.transform.localPosition), .001f);
            if (preset == "wiggle")
                Assert.Less(Quaternion.Angle(Quaternion.Euler(10, 20, 31), target.transform.localRotation), .1f);
            if (preset is "grow" or "slide_in" or "shake" or "wiggle")
                clip.SampleAnimation(target, 1f);
            Assert.That(Vector3.Distance(position, target.transform.localPosition), Is.LessThan(0.001f));
            Assert.That(Quaternion.Angle(rotation, target.transform.localRotation), Is.LessThan(0.1f));
            Assert.That(Vector3.Distance(scale, target.transform.localScale), Is.LessThan(0.001f));
        }
    }
}

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.RegularExpressions;
using MCPForUnity.Editor.Tools.Physics;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;

namespace MCPForUnityTests.Editor.Tools
{
    public class PhysicsSettingsSimulationIntegrityTests
    {
        private static JObject Send(string action, string dimension, JObject data)
        {
            data["action"] = action;
            data["dimension"] = dimension;
            return JObject.FromObject(ManagePhysics.HandleCommand(data));
        }

        [TestCase("3d")]
        [TestCase("2d")]
        public void DuplicatePhysicsSettingRejectsInEitherOrder(string dimension)
        {
            var before = Send("get_settings", dimension, new JObject())["data"];
            bool original = dimension == "2d" ? Physics2D.queriesHitTriggers : UnityEngine.Physics.queriesHitTriggers;
            try
            {
                foreach (var (first, second) in new[] { ("queriesHitTriggers", "QUERIESHITTRIGGERS"), ("QUERIESHITTRIGGERS", "queriesHitTriggers") })
                {
                    var settings = new JObject { [first] = original, [second] = !original };
                    var result = Send("set_settings", dimension, new JObject { ["settings"] = settings });
                    Assert.IsFalse(result.Value<bool>("success"), result.ToString());
                    StringAssert.Contains(first, result.Value<string>("error"));
                    StringAssert.Contains(second, result.Value<string>("error"));
                    Assert.IsTrue(JToken.DeepEquals(before, Send("get_settings", dimension, new JObject())["data"]));
                }
            }
            finally
            {
                if (dimension == "2d" && Physics2D.queriesHitTriggers != original)
                    Physics2D.queriesHitTriggers = original;
                if (dimension == "3d" && UnityEngine.Physics.queriesHitTriggers != original)
                    UnityEngine.Physics.queriesHitTriggers = original;
            }
        }

        [TestCase("queriesHitTriggers", "'bad'", true)]
        [TestCase("gravity", "[1,2]", false)]
        [TestCase("gravity", "[1,null,3]", false)]
        [TestCase("autoSyncTransforms", "null", false)]
        [TestCase("defaultSolverIterations", "'bad'", true)]
        [TestCase("simulationMode", "'bad'", false)]
        [TestCase("simulationMode", "'99'", false)]
        public void RejectedThreeDSettings_PreserveGlobalState(string key, string value, bool logsError)
        {
            float beforeBounce = UnityEngine.Physics.bounceThreshold;
            var beforeMode = UnityPhysicsCompat.GetPhysicsSimulationMode();
            if (key == "simulationMode" && beforeMode == UnityPhysicsCompat.SimulationMode.Unknown)
                Assert.Ignore("The original mode is unavailable; conditional restoration cannot be guaranteed.");
            var before = Send("get_settings", "3d", new JObject())["data"];
            try
            {
                if (logsError)
                    LogAssert.Expect(LogType.Error, new Regex("\\[ManagePhysics\\] Action 'set_settings' failed:"));
                var response = Send(
                    "set_settings",
                    "3d",
                    new JObject
                    {
                        ["settings"] = new JObject { ["bounceThreshold"] = beforeBounce + 1f, [key] = JToken.Parse(value) },
                    }
                );
                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                Assert.IsTrue(JToken.DeepEquals(before, Send("get_settings", "3d", new JObject())["data"]));
            }
            finally
            {
                if (UnityEngine.Physics.bounceThreshold != beforeBounce)
                    UnityEngine.Physics.bounceThreshold = beforeBounce;
                if (key == "simulationMode" && UnityPhysicsCompat.GetPhysicsSimulationMode() != beforeMode)
                    Assert.IsTrue(UnityPhysicsCompat.TrySetPhysicsSimulationMode(beforeMode), "Restore the original simulation mode.");
            }
        }

        [TestCase("queriesHitTriggers", "'bad'", true)]
        [TestCase("gravity", "[1]", false)]
        [TestCase("gravity", "[1,null]", false)]
        [TestCase("autoSyncTransforms", "null", false)]
        [TestCase("positionIterations", "'bad'", true)]
        [TestCase("autoSyncTransforms", "'bad'", true)]
        public void RejectedTwoDSettings_PreserveGlobalState(string key, string value, bool logsError)
        {
            int beforeIterations = Physics2D.velocityIterations;
            var before = Send("get_settings", "2d", new JObject())["data"];
            try
            {
                if (logsError)
                    LogAssert.Expect(LogType.Error, new Regex("\\[ManagePhysics\\] Action 'set_settings' failed:"));
                var response = Send(
                    "set_settings",
                    "2d",
                    new JObject
                    {
                        ["settings"] = new JObject { ["velocityIterations"] = beforeIterations + 1, [key] = JToken.Parse(value) },
                    }
                );
                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                Assert.IsTrue(JToken.DeepEquals(before, Send("get_settings", "2d", new JObject())["data"]));
            }
            finally
            {
                if (Physics2D.velocityIterations != beforeIterations)
                    Physics2D.velocityIterations = beforeIterations;
            }
        }

        [Test]
        public void ModeCapabilityQuery_DoesNotChangeTheCurrentMode()
        {
            var before = UnityPhysicsCompat.GetPhysicsSimulationMode();
            Assert.IsFalse(UnityPhysicsCompat.CanSetPhysicsSimulationMode((UnityPhysicsCompat.SimulationMode)99));
            Assert.IsFalse(UnityPhysicsCompat.CanSetPhysicsSimulationMode(UnityPhysicsCompat.SimulationMode.Unknown));
            UnityPhysicsCompat.CanSetPhysicsSimulationMode(UnityPhysicsCompat.SimulationMode.FixedUpdate);
            UnityPhysicsCompat.CanSetPhysicsSimulationMode(UnityPhysicsCompat.SimulationMode.Script);
            Assert.AreEqual(before, UnityPhysicsCompat.GetPhysicsSimulationMode());
        }

        [Test]
        public void InvalidSimulationDimension_DoesNotChangeEitherSettingsState()
        {
            var before3 = Send("get_settings", "3d", new JObject())["data"];
            var before2 = Send("get_settings", "2d", new JObject())["data"];
            var response = Send("simulate_step", "4d", new JObject { ["steps"] = 2 });
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.IsTrue(JToken.DeepEquals(before3, Send("get_settings", "3d", new JObject())["data"]));
            Assert.IsTrue(JToken.DeepEquals(before2, Send("get_settings", "2d", new JObject())["data"]));
        }

        [TestCase("2d", "0")]
        [TestCase("2d", "-0.02")]
        [TestCase("2d", "'NaN'")]
        [TestCase("2d", "'Infinity'")]
        [TestCase("2d", "'-Infinity'")]
        [TestCase("2d", "'bad'")]
        [TestCase("2d", "''")]
        [TestCase("2d", "[1]")]
        [TestCase("3d", "0")]
        [TestCase("3d", "-0.02")]
        [TestCase("3d", "'NaN'")]
        [TestCase("3d", "'Infinity'")]
        [TestCase("3d", "'-Infinity'")]
        [TestCase("3d", "'bad'")]
        [TestCase("3d", "''")]
        [TestCase("3d", "[1]")]
        [TestCase("2d", "'bad'", "steps")]
        [TestCase("3d", "'bad'", "steps")]
        [TestCase("2d", "1.5", "steps")]
        [TestCase("3d", "[1]", "steps")]
        public void InvalidSimulationStepSize_DoesNotMoveBodiesOrChangeModes(string dimension, string value, string field = "step_size")
        {
            var go = new GameObject("PhysicsInvalidStep_" + Guid.NewGuid().ToString("N"));
            var beforeMode3 = UnityPhysicsCompat.GetPhysicsSimulationMode();
            var beforeMode2 = Physics2D.simulationMode;
            try
            {
                if (dimension == "2d")
                {
                    var rb = go.AddComponent<Rigidbody2D>();
#if UNITY_6000_0_OR_NEWER
                    rb.linearVelocity = new Vector2(10f, 0f);
#else
                    rb.velocity = new Vector2(10f, 0f);
#endif
                }
                else
                {
                    var rb = go.AddComponent<Rigidbody>();
#if UNITY_6000_0_OR_NEWER
                    rb.linearVelocity = new Vector3(10f, 0f, 0f);
#else
                    rb.velocity = new Vector3(10f, 0f, 0f);
#endif
                }
                var beforePosition = go.transform.position;
                JToken requestedStep = JToken.Parse(value);
                var response = Send("simulate_step", dimension, new JObject { [field] = requestedStep });
                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                StringAssert.Contains(field, response.Value<string>("error"));
                Assert.AreEqual(beforePosition, go.transform.position);
                Assert.AreEqual(beforeMode3, UnityPhysicsCompat.GetPhysicsSimulationMode());
                Assert.AreEqual(beforeMode2, Physics2D.simulationMode);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [TestCase("2d")]
        [TestCase("3d")]
        public void SimulationRecordsBodyPosesInOneUndoGroup(string dimension)
        {
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            string path = "Assets/__Simulation_" + Guid.NewGuid().ToString("N") + ".unity";
            var previous = Physics2D.simulationMode;
            var a = new GameObject("Simulated A");
            var b = new GameObject("Simulated B");
            try
            {
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(a, scene);
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(b, scene);
                a.transform.position = new Vector3(450, 100, 0);
                b.transform.position = new Vector3(460, 100, 0);
                foreach (var go in new[] { a, b })
                    if (dimension == "2d")
                        go.AddComponent<Rigidbody2D>();
                    else
                        go.AddComponent<Rigidbody>();
                Assert.IsTrue(EditorSceneManager.SaveScene(scene, path));
                Assert.IsFalse(scene.isDirty);
                var result = Send("simulate_step", dimension, new JObject { ["steps"] = 10, ["step_size"] = .02f });
                Assert.AreEqual(previous, Physics2D.simulationMode);
                Assert.IsTrue(result.Value<bool>("success"), result.ToString());
                Assert.GreaterOrEqual(result["data"].Value<int>("moved_bodies"), 2);
                Assert.Less(a.transform.position.y, 100);
                Assert.IsTrue(a.scene.isDirty);
                Undo.PerformUndo();
                Assert.AreEqual(100, a.transform.position.y);
                Assert.AreEqual(100, b.transform.position.y);
            }
            finally
            {
                EditorSceneManager.CloseScene(scene, true);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [Test]
        public void SimulationPreservesSettingsValuesAndTheirOriginalDirtyState()
        {
            UnityEngine.Object settings = AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/DynamicsManager.asset")[0];
            bool dirtyBefore = EditorUtility.IsDirty(settings);
            string stateBefore = EditorJsonUtility.ToJson(settings);
            var response = Send("simulate_step", "3d", new JObject { ["steps"] = 1, ["step_size"] = 0.02f });
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(stateBefore, EditorJsonUtility.ToJson(settings), "The temporary simulation mode must be restored.");
            Assert.AreEqual(dirtyBefore, EditorUtility.IsDirty(settings), "Transient simulation must not schedule unchanged project settings for saving.");
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void DirtyStateScopePreservesExistingAndConcurrentChanges(bool originallyDirty, bool changedValue)
        {
            var target = ScriptableObject.CreateInstance<PhysicsDirtyStateProbe>();
            try
            {
                EditorUtility.ClearDirty(target);
                if (originallyDirty)
                    EditorUtility.SetDirty(target);
                Type scopeType = typeof(ManagePhysics).Assembly.GetType("MCPForUnity.Editor.Tools.Physics.PhysicsSimulationOps+SettingsDirtyState");
                Assert.IsNotNull(scopeType);
                using ((IDisposable)Activator.CreateInstance(scopeType, new object[] { target }))
                {
                    if (changedValue)
                        target.value = 42;
                    EditorUtility.SetDirty(target);
                }
                Assert.AreEqual(originallyDirty || changedValue, EditorUtility.IsDirty(target));
                Assert.AreEqual(changedValue ? 42 : 0, target.value, "The scope must never rewrite settings values.");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(target);
            }
        }

        private sealed class PhysicsDirtyStateProbe : ScriptableObject
        {
            public int value;
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ResultCollection_DefaultIdTargetsExactOwnedBodyWithoutSimulating(bool numericToken)
        {
            var go = new GameObject("PhysicsSimulationResult_" + Guid.NewGuid().ToString("N"));
            try
            {
                go.AddComponent<Rigidbody>();
                var type = typeof(ManagePhysics).Assembly.GetType("MCPForUnity.Editor.Tools.Physics.PhysicsSimulationOps");
                var collect = type.GetMethod("CollectTargetRigidbody", BindingFlags.NonPublic | BindingFlags.Static);
                JToken target = numericToken ? new JValue(go.GetInstanceIDCompat()) : new JValue(go.GetInstanceIDCompat().ToString());
                var arguments = new object[] { target, null, "3d" };
                var results = (List<object>)collect.Invoke(null, arguments);
                Assert.AreEqual(1, results.Count);
                Assert.AreEqual(go.GetInstanceIDCompat(), JObject.FromObject(results[0]).Value<int>("instanceID"));
                go.SetActive(false);
                results = (List<object>)collect.Invoke(null, arguments);
                Assert.IsEmpty(results);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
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

namespace MCPForUnityTests.Editor.Tools
{
    [Parallelizable(ParallelScope.None)]
    public class PhysicsBodyJointIntegrityTests
    {
        private readonly PrefabTestSceneFixture sceneFixture = new PrefabTestSceneFixture();
        private readonly List<GameObject> objects = new List<GameObject>();

        [SetUp]
        public void SetUp()
        {
            sceneFixture.PrepareRunnerBootstrap();
            sceneFixture.Create("McpPhysicsBodyJoint_", Guid.NewGuid().ToString("N"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RigidbodyAliasesFailBeforeSettersInEitherOrder(bool twoD)
        {
            var go = Body(twoD);
            var body = twoD ? (Component)go.GetComponent<Rigidbody2D>() : go.GetComponent<Rigidbody>();
            int dirty = EditorUtility.GetDirtyCount(body);
            var before = Send(go, "get_rigidbody", new JObject())["data"];
            foreach (
                var (key, alias) in new[]
                {
                    ("mass", "MASS"),
                    ("drag", "linearDamping"),
                    ("angular_drag", "AngularDamping"),
                    ("linearDamping", "linear_damping"),
                }
            )
            {
                foreach (var (first, second) in new[] { (key, alias), (alias, key) })
                {
                    var properties = new JObject { [first] = 5, [second] = 7 };
                    var result = Send(go, "configure_rigidbody", new JObject { ["properties"] = properties });
                    Assert.IsFalse(result.Value<bool>("success"), result.ToString());
                    StringAssert.Contains(first, result.Value<string>("error"));
                    StringAssert.Contains(second, result.Value<string>("error"));
                    Assert.IsTrue(JToken.DeepEquals(before, Send(go, "get_rigidbody", new JObject())["data"]));
                    Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(body));
                }
            }
            var valid = Send(go, "configure_rigidbody", JObject.Parse("{properties:{MASS:5,drag:1,angular_damping:2}}"));
            Assert.IsTrue(valid.Value<bool>("success"), valid.ToString());
            var after = Send(go, "get_rigidbody", new JObject())["data"];
            Assert.AreEqual(5f, after.Value<float>("mass"));
            Assert.AreEqual(1f, after.Value<float>("linearDamping"));
            Assert.AreEqual(2f, after.Value<float>("angularDamping"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RigidbodyNullFailsBeforeAnySetter(bool twoD)
        {
            var go = Body(twoD);
            var before = Send(go, "get_rigidbody", new JObject())["data"];
            var properties = JObject.Parse(twoD ? "{gravityScale:3,mass:null}" : "{useGravity:false,mass:null}");
            var result = Send(go, "configure_rigidbody", new JObject { ["properties"] = properties });
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("mass", result.Value<string>("error"));
            Assert.IsTrue(JToken.DeepEquals(before, Send(go, "get_rigidbody", new JObject())["data"]));
        }

        [TestCase("motor", "force")]
        [TestCase("limits", "min")]
        [TestCase("spring", "damper")]
        [TestCase("properties", "breakForce")]
        public void JointNullFailsBeforeAnySetter(string section, string key)
        {
            var go = Body();
            var joint = go.AddComponent<HingeJoint>();
            int dirty = EditorUtility.GetDirtyCount(joint);
            if (section == "properties")
                LogAssert.Expect(LogType.Error, new Regex(@"\[ManagePhysics\] Action 'configure_joint' failed:"));
            var result = Send(go, "configure_joint", new JObject { [section] = new JObject { [key] = JValue.CreateNull() } });
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains(key, result.Value<string>("error"));
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(joint));
        }

        [Test]
        public void RigidbodySnapshotReadsTheInstalledMaximumVelocityProperty()
        {
            var go = Body();
            var property = typeof(Rigidbody).GetProperty("maxLinearVelocity");
            var state = Send(go, "get_rigidbody", new JObject());
            Assert.IsTrue(state.Value<bool>("success"), state.ToString());
            if (property?.PropertyType == typeof(float) && property.GetGetMethod() != null)
                Assert.AreEqual((float)property.GetValue(go.GetComponent<Rigidbody>()), state["data"].Value<float>("maxLinearVelocity"));
            else
                Assert.IsNull(state["data"]["maxLinearVelocity"]);
        }

        [Test]
        public void BodyWrite_ObservesExactBodyAndBoundsComponentDiagnostics()
        {
            var go = Body();
            for (int i = 0; i < 17; i++)
                go.AddComponent<BoxCollider>();
            JObject result = Send(go, "configure_rigidbody", new JObject { ["properties"] = new JObject { ["mass"] = 3 } });
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            JObject verification = (JObject)result["data"]["verification"];
            Assert.AreEqual(go.GetComponent<Rigidbody>().GetInstanceIDCompat(), verification.Value<int>("target_instance_id"));
            Assert.IsFalse(verification.Value<bool>("complete"));
            Assert.AreEqual(3f, go.GetComponent<Rigidbody>().mass);
        }

        private GameObject Body(bool twoD = false)
        {
            var go = new GameObject("PhysicsBodyJoint_" + Guid.NewGuid().ToString("N"));
            objects.Add(go);
            if (twoD)
                go.AddComponent<Rigidbody2D>();
            else
                go.AddComponent<Rigidbody>();
            return go;
        }

        private static JObject Send(GameObject go, string action, JObject options)
        {
            options["action"] = action;
            options["target"] = go.GetInstanceIDCompat().ToString();
            options["search_method"] = "by_id";
            return JObject.FromObject(ManagePhysics.HandleCommand(options));
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                foreach (var go in objects)
                    if (go != null)
                        UnityEngine.Object.DestroyImmediate(go);
                objects.Clear();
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

        [TestCase("useGravity")]
        [TestCase("interpolation")]
        [TestCase("collisionDetectionMode")]
        [TestCase("constraints")]
        public void ThreeDLateInvalidValue_PreservesBody(string invalidProperty)
        {
            var go = Body();
            var rb = go.GetComponent<Rigidbody>();
            var before = Send(go, "get_rigidbody", new JObject())["data"];
            int dirty = EditorUtility.GetDirtyCount(rb);
            if (invalidProperty == "useGravity")
                LogAssert.Expect(LogType.Error, new Regex("\\[ManagePhysics\\] Action 'configure_rigidbody' failed:"));
            var response = Send(
                go,
                "configure_rigidbody",
                new JObject
                {
                    ["properties"] = new JObject { ["mass"] = 2, [invalidProperty] = "bad" },
                }
            );
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.IsTrue(JToken.DeepEquals(before, Send(go, "get_rigidbody", new JObject())["data"]));
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(rb));
        }

        [TestCase("simulated")]
        [TestCase("bodyType")]
        [TestCase("collisionDetectionMode")]
        [TestCase("constraints")]
        public void TwoDLateInvalidValue_PreservesBody(string invalidProperty)
        {
            var go = Body(true);
            var rb = go.GetComponent<Rigidbody2D>();
            var before = Send(go, "get_rigidbody", new JObject())["data"];
            int dirty = EditorUtility.GetDirtyCount(rb);
            if (invalidProperty == "simulated")
                LogAssert.Expect(LogType.Error, new Regex("\\[ManagePhysics\\] Action 'configure_rigidbody' failed:"));
            var response = Send(
                go,
                "configure_rigidbody",
                new JObject
                {
                    ["properties"] = new JObject { ["mass"] = 2, [invalidProperty] = "bad" },
                }
            );
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.IsTrue(JToken.DeepEquals(before, Send(go, "get_rigidbody", new JObject())["data"]));
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(rb));
        }

        [TestCase("motor")]
        [TestCase("limits")]
        [TestCase("spring")]
        [TestCase("drive")]
        public void AddJoint_RefusesConfigurationBeforeAddingComponent(string field)
        {
            var go = Body();
            var response = Send(go, "add_joint", new JObject { ["joint_type"] = "hinge", [field] = new JObject() });
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("configure_joint", response.ToString());
            Assert.IsEmpty(go.GetComponents<Joint>());
        }

        [Test]
        public void AddJoint_InvalidKnownProperty_DoesNotCreateComponent()
        {
            var go = Body();
            int dirty = EditorUtility.GetDirtyCount(go);
            LogAssert.Expect(LogType.Error, new Regex("\\[ManagePhysics\\] Action 'add_joint' failed:"));
            var response = Send(go, "add_joint", new JObject { ["joint_type"] = "fixed", ["properties"] = JObject.Parse("{breakForce:2,breakTorque:'bad'}") });
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.IsEmpty(go.GetComponents<Joint>());
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(go));
        }

        [TestCase("{properties:{spring:{damper:5}}}")]
        [TestCase("{spring:{damper:5}}")]
        public void JointPartialSpringPreservesOmittedValues(string options)
        {
            var go = Body();
            var joint = go.AddComponent<HingeJoint>();
            joint.spring = new JointSpring
            {
                spring = 100,
                damper = 1,
                targetPosition = 30,
            };
            var response = Send(go, "configure_joint", JObject.Parse(options));
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(5, joint.spring.damper);
            Assert.AreEqual(100, joint.spring.spring);
            Assert.AreEqual(30, joint.spring.targetPosition);
        }

        [Test]
        public void JointDriveUpdatesEachRequestedAxisWithoutResettingOtherMembers()
        {
            var go = Body();
            var joint = go.AddComponent<ConfigurableJoint>();
            joint.yDrive = new JointDrive
            {
                positionSpring = 12,
                positionDamper = 2,
                maximumForce = 40,
            };
            joint.zDrive = joint.yDrive;
            var response = Send(
                go,
                "configure_joint",
                JObject.Parse("{drive:{xDrive:{positionSpring:3},yDrive:{positionSpring:8}},properties:{zDrive:{positionDamper:7}}}")
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(3, joint.xDrive.positionSpring);
            Assert.AreEqual(8, joint.yDrive.positionSpring);
            Assert.AreEqual(2, joint.yDrive.positionDamper);
            Assert.AreEqual(40, joint.zDrive.maximumForce);
            Assert.AreEqual(7, joint.zDrive.positionDamper);
        }

        [Test]
        public void Joint2DMotorPatchPreservesTorque()
        {
            var go = Body(true);
            var joint = go.AddComponent<HingeJoint2D>();
            joint.motor = new JointMotor2D { motorSpeed = 12, maxMotorTorque = 30 };
            var response = Send(go, "configure_joint", JObject.Parse("{properties:{motor:{motorSpeed:8}}}"));
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(8, joint.motor.motorSpeed);
            Assert.AreEqual(30, joint.motor.maxMotorTorque);
        }

        [TestCase("hinge", "{motor:{force:2},properties:{motor:{Force:4}}}")]
        [TestCase("hinge", "{spring:{damper:1},properties:{useSpring:false}}")]
        [TestCase("spring", "{spring:{targetPosition:1},properties:{minDistance:2}}")]
        [TestCase("configurable", "{drive:{xDrive:{positionSpring:1}},properties:{xDrive:{positionSpring:2}}}")]
        public void OverlappingJointPatchRefusesBeforeMutation(string type, string json)
        {
            var go = Body();
            Assert.IsTrue(Send(go, "add_joint", new JObject { ["joint_type"] = type }).Value<bool>("success"));
            var joint = go.GetComponent<Joint>();
            var before = EditorJsonUtility.ToJson(joint);
            var fields = JObject.Parse(json);
            foreach (var request in new[] { fields, new JObject(fields.Properties().Reverse()) })
            {
                var result = Send(go, "configure_joint", request);
                Assert.IsFalse(result.Value<bool>("success"), result.ToString());
                StringAssert.Contains("conflicts", result.Value<string>("error"));
                Assert.AreEqual(before, EditorJsonUtility.ToJson(joint));
            }
        }

        [Test]
        public void DirectPatchUsesDefaultsAndEarlierSection()
        {
            var go = Body();
            var defaultForce = Body().AddComponent<ConfigurableJoint>().xDrive.maximumForce;
            var result = Send(go, "add_joint", JObject.Parse("{joint_type:'configurable',properties:{xDrive:{positionSpring:2}}}"));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var joint = go.GetComponent<ConfigurableJoint>();
            Assert.AreEqual(defaultForce, joint.xDrive.maximumForce);
            var update = Send(go, "configure_joint", JObject.Parse("{drive:{xDrive:{positionSpring:9}},properties:{xDrive:{positionDamper:7}}}"));
            Assert.IsTrue(update.Value<bool>("success"), update.ToString());
            Assert.AreEqual(9, joint.xDrive.positionSpring);
            Assert.AreEqual(7, joint.xDrive.positionDamper);
        }

        [TestCase("add_joint")]
        [TestCase("configure_joint")]
        public void InvalidNestedMemberIsRejectedBeforeMutation(string action)
        {
            var go = Body();
            var joint = action == "configure_joint" ? go.AddComponent<HingeJoint>() : null;
            var options = JObject.Parse("{joint_type:'hinge',properties:{spring:{dampre:7}}}");
            if (joint != null)
                options["motor"] = JObject.Parse("{force:4}");
            LogAssert.Expect(LogType.Error, new Regex("\\[ManagePhysics\\] Action '" + action + "' failed:"));
            Assert.IsFalse(Send(go, action, options).Value<bool>("success"));
            if (joint != null)
                Assert.IsFalse(joint.useMotor);
            else
                Assert.IsNull(go.GetComponent<Joint>());
        }

        [TestCase("limits")]
        [TestCase("drive")]
        [TestCase("properties")]
        public void JointLateInvalidSection_PreservesMotorAndProperties(string section)
        {
            var go = Body();
            var joint = go.AddComponent<HingeJoint>();
            var motor = joint.motor;
            bool useMotor = joint.useMotor;
            float breakForce = joint.breakForce;
            int dirty = EditorUtility.GetDirtyCount(joint);
            if (section != "drive")
                LogAssert.Expect(LogType.Error, new Regex("\\[ManagePhysics\\] Action 'configure_joint' failed:"));
            var response = Send(
                go,
                "configure_joint",
                new JObject
                {
                    ["joint_type"] = "hinge",
                    ["motor"] = JObject.Parse("{targetVelocity:2,force:3}"),
                    [section] = section == "properties" ? JObject.Parse("{breakForce:2,breakTorque:'bad'}") : JObject.Parse("{min:'bad'}"),
                }
            );
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(motor.targetVelocity, joint.motor.targetVelocity);
            Assert.AreEqual(motor.force, joint.motor.force);
            Assert.AreEqual(useMotor, joint.useMotor);
            Assert.AreEqual(breakForce, joint.breakForce);
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(joint));
        }

        [Test]
        public void ValidJointProperties_PreserveNumericStringZeroAndVectorExtras()
        {
            var go = Body();
            var response = Send(
                go,
                "add_joint",
                new JObject { ["joint_type"] = "fixed", ["properties"] = JObject.Parse("{breakForce:'2',anchor:[1,2,3,4],unknown:1,enableCollision:false}") }
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            var joint = go.GetComponent<FixedJoint>();
            Assert.AreEqual(2f, joint.breakForce);
            Assert.AreEqual(new Vector3(1, 2, 3), joint.anchor);
            Assert.IsFalse(joint.enableCollision);
        }

        [Test]
        public void ValidBodyAndJointSections_PreserveValues()
        {
            var go = Body(true);
            var bodyResponse = Send(go, "configure_rigidbody", new JObject { ["properties"] = JObject.Parse("{mass:'2',gravityScale:-2,simulated:false}") });
            Assert.IsTrue(bodyResponse.Value<bool>("success"), bodyResponse.ToString());
            Assert.AreEqual(2f, go.GetComponent<Rigidbody2D>().mass);
            Assert.AreEqual(-2f, go.GetComponent<Rigidbody2D>().gravityScale);
            Assert.IsFalse(go.GetComponent<Rigidbody2D>().simulated);

            var threeD = Body();
            var joint = threeD.AddComponent<HingeJoint>();
            var response = Send(
                threeD,
                "configure_joint",
                new JObject
                {
                    ["joint_type"] = "hinge",
                    ["motor"] = JObject.Parse("{targetVelocity:'2',force:0,freeSpin:false}"),
                    ["limits"] = JObject.Parse("{min:-2,max:2}"),
                }
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(2f, joint.motor.targetVelocity);
            Assert.AreEqual(0f, joint.motor.force);
            Assert.AreEqual(-2f, joint.limits.min);
            Assert.IsTrue(joint.useMotor);
            Assert.IsTrue(joint.useLimits);
        }

        [TestCase("get_rigidbody")]
        [TestCase("configure_rigidbody")]
        public void DefaultIdTarget_SelectsOwnedBodyDespiteNumericName(string action)
        {
            var go = Body();
            string id = go.GetInstanceIDCompat().ToString();
            if (GameObjectLookup.GetAllSceneObjects(true).Any(other => other.name == id))
                Assert.Ignore("A numeric-name collision already exists; preserve unowned objects.");
            var collision = Body();
            collision.name = id;
            var response = JObject.FromObject(
                ManagePhysics.HandleCommand(
                    new JObject
                    {
                        ["action"] = action,
                        ["target"] = id,
                        ["properties"] = JObject.Parse("{mass:3}"),
                    }
                )
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            if (action == "get_rigidbody")
                Assert.AreEqual(go.GetInstanceIDCompat(), response["data"].Value<int>("instanceID"));
            else
            {
                Assert.AreEqual(3f, go.GetComponent<Rigidbody>().mass);
                Assert.AreEqual(1f, collision.GetComponent<Rigidbody>().mass);
            }
        }

        [Test]
        public void ExplicitPathAndInactivePolicies_ArePreserved()
        {
            var go = Body();
            var response = JObject.FromObject(
                ManagePhysics.HandleCommand(
                    new JObject
                    {
                        ["action"] = "configure_rigidbody",
                        ["target"] = go.name,
                        ["search_method"] = "by_path",
                        ["properties"] = JObject.Parse("{mass:2}"),
                    }
                )
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            go.SetActive(false);
            response = JObject.FromObject(
                ManagePhysics.HandleCommand(
                    new JObject
                    {
                        ["action"] = "configure_rigidbody",
                        ["target"] = go.GetInstanceIDCompat().ToString(),
                        ["properties"] = JObject.Parse("{mass:3}"),
                    }
                )
            );
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(2f, go.GetComponent<Rigidbody>().mass);
        }

        [TestCase("1", 1)]
        [TestCase("0", 0)]
        public void RawJointSelectorCompatibility_SelectsExpectedOwnedJoint(string selector, int expectedIndex)
        {
            var go = Body();
            var first = go.AddComponent<FixedJoint>();
            var second = go.AddComponent<FixedJoint>();
            float firstBefore = first.breakForce;
            float secondBefore = second.breakForce;
            var response = Send(
                go,
                "configure_joint",
                new JObject
                {
                    ["joint_type"] = "fixed",
                    ["componentIndex"] = JToken.Parse(selector),
                    ["properties"] = JObject.Parse("{breakForce:2}"),
                }
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(expectedIndex == 0 ? 2f : firstBefore, first.breakForce);
            Assert.AreEqual(expectedIndex == 1 ? 2f : secondBefore, second.breakForce);
        }

        [TestCase("1", 1)]
        [TestCase("0", 1)]
        public void RawJointRemovalSelectorCompatibility_PreservesEstablishedCounts(string selector, int expectedRemoved)
        {
            var go = Body();
            var first = go.AddComponent<FixedJoint>();
            var second = go.AddComponent<FixedJoint>();
            var response = Send(go, "remove_joint", new JObject { ["joint_type"] = "fixed", ["componentIndex"] = JToken.Parse(selector) });
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(expectedRemoved, response["data"].Value<int>("removedCount"));
            if (selector == "1")
            {
                Assert.IsTrue(first != null);
                Assert.IsTrue(second == null);
            }
            else if (selector == "0")
            {
                Assert.IsTrue(first == null);
                Assert.IsTrue(second != null);
            }
        }

        [TestCase("remove_joint")]
        [TestCase("configure_joint")]
        [TestCase("add_joint")]
        [TestCase("assign_physics_material")]
        public void ConflictingSearchSelectorsCannotChooseNumericNameOrId(string action)
        {
            var go = Body();
            string id = go.GetInstanceIDCompat().ToString();
            if (GameObjectLookup.GetAllSceneObjects(true).Any(other => other.name == id))
                Assert.Ignore("An unowned object already has this numeric name.");
            var other = Body();
            other.name = id;
            var first = go.AddComponent<FixedJoint>();
            var second = other.AddComponent<FixedJoint>();
            var request = new JObject
            {
                ["action"] = action,
                ["target"] = id,
                ["search_method"] = "by_name",
                ["searchMethod"] = "by_id",
                ["joint_type"] = "fixed",
                ["properties"] = new JObject { ["breakForce"] = 2 },
            };
            var reply = JObject.FromObject(ManagePhysics.HandleCommand(request));
            Assert.IsFalse(reply.Value<bool>("success"));
            StringAssert.Contains("Conflicting target", reply.ToString());
            CollectionAssert.AreEqual(new[] { first }, go.GetComponents<FixedJoint>());
            CollectionAssert.AreEqual(new[] { second }, other.GetComponents<FixedJoint>());
            Assert.IsTrue(float.IsInfinity(first.breakForce));
            Assert.IsTrue(float.IsInfinity(second.breakForce));
            if (action == "remove_joint")
            {
                request["search_method"] = "by_id";
                Assert.IsTrue(JObject.FromObject(ManagePhysics.HandleCommand(request)).Value<bool>("success"));
                Assert.AreEqual(0, go.GetComponents<FixedJoint>().Length);
                Assert.AreSame(second, other.GetComponent<FixedJoint>());
            }
        }

        [TestCase("remove_joint")]
        [TestCase("configure_joint")]
        public void InvalidJointSelectorsCannotExpandSelection(string action)
        {
            foreach (
                JObject selector in new[]
                {
                    new JObject { ["joint_type"] = "" },
                    new JObject { ["jointType"] = "fixed", ["joint_type"] = "hinge" },
                    new JObject
                    {
                        ["joint_type"] = "fixed",
                        ["componentIndex"] = 0,
                        ["component_index"] = 1,
                    },
                }
            )
            {
                var go = Body();
                var first = go.AddComponent<FixedJoint>();
                var second = go.AddComponent<FixedJoint>();
                selector["properties"] = new JObject { ["breakForce"] = 2 };
                var response = Send(go, action, selector);
                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                CollectionAssert.AreEqual(new[] { first, second }, go.GetComponents<FixedJoint>());
                Assert.IsTrue(float.IsInfinity(first.breakForce));
                Assert.IsTrue(float.IsInfinity(second.breakForce));
            }
        }

        [TestCase("configure_joint", true)]
        [TestCase("configure_joint", false)]
        [TestCase("remove_joint", true)]
        [TestCase("remove_joint", false)]
        public void BooleanJointSelectorIsRejectedWithoutMutation(string action, bool selector)
        {
            var go = Body();
            var first = go.AddComponent<FixedJoint>();
            var second = go.AddComponent<FixedJoint>();
            string beforeFirst = EditorJsonUtility.ToJson(first);
            string beforeSecond = EditorJsonUtility.ToJson(second);
            int dirty = EditorUtility.GetDirtyCount(go);
            int undo = Undo.GetCurrentGroup();
            LogAssert.Expect(LogType.Error, new Regex("\\[ManagePhysics\\] Action '" + action + "' failed:"));
            var response = Send(
                go,
                action,
                new JObject
                {
                    ["joint_type"] = "fixed",
                    ["componentIndex"] = selector,
                    ["properties"] = new JObject { ["breakForce"] = 2 },
                }
            );
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            CollectionAssert.AreEqual(new[] { first, second }, go.GetComponents<FixedJoint>());
            Assert.AreEqual(beforeFirst, EditorJsonUtility.ToJson(first));
            Assert.AreEqual(beforeSecond, EditorJsonUtility.ToJson(second));
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(go));
            Assert.AreEqual(undo, Undo.GetCurrentGroup());
        }

        [Test]
        public void InvalidDimension_DoesNotModifyBody()
        {
            var go = Body();
            int dirty = EditorUtility.GetDirtyCount(go.GetComponent<Rigidbody>());
            var response = Send(go, "configure_rigidbody", new JObject { ["dimension"] = "4d", ["properties"] = JObject.Parse("{mass:2}") });
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(1f, go.GetComponent<Rigidbody>().mass);
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(go.GetComponent<Rigidbody>()));
        }

        [Test]
        public void ThreeDimensionalRemovalPreservesJointIdentityAndRestoresConnectedBodiesOnUndo()
        {
            var go = Body();
            var first = go.AddComponent<HingeJoint>();
            var second = go.AddComponent<HingeJoint>();
            var fixedJoint = go.AddComponent<FixedJoint>();
            var firstBody = Body().GetComponent<Rigidbody>();
            var secondBody = Body().GetComponent<Rigidbody>();
            first.connectedBody = firstBody;
            second.connectedBody = secondBody;
            fixedJoint.connectedBody = firstBody;

            Undo.IncrementCurrentGroup();
            var defaultRemoval = Send(go, "remove_joint", new JObject { ["joint_type"] = "hinge" });
            Assert.IsTrue(defaultRemoval.Value<bool>("success"), defaultRemoval.ToString());
            Assert.AreEqual(1, defaultRemoval["data"].Value<int>("removedCount"));
            Assert.IsTrue(first == null);
            CollectionAssert.AreEqual(new[] { second }, go.GetComponents<HingeJoint>());
            Assert.AreSame(secondBody, second.connectedBody);
            Undo.PerformUndo();
            CollectionAssert.AreEqual(new[] { firstBody, secondBody }, go.GetComponents<HingeJoint>().Select(joint => joint.connectedBody));

            var retained = go.GetComponents<HingeJoint>()[0];
            Undo.IncrementCurrentGroup();
            var indexedRemoval = Send(go, "remove_joint", new JObject { ["joint_type"] = "hinge", ["component_index"] = 1 });
            Assert.IsTrue(indexedRemoval.Value<bool>("success"), indexedRemoval.ToString());
            Assert.AreEqual(1, indexedRemoval["data"].Value<int>("removedCount"));
            CollectionAssert.AreEqual(new[] { retained }, go.GetComponents<HingeJoint>());
            Assert.AreSame(firstBody, retained.connectedBody);
            Undo.PerformUndo();
            CollectionAssert.AreEqual(new[] { firstBody, secondBody }, go.GetComponents<HingeJoint>().Select(joint => joint.connectedBody));

            Undo.IncrementCurrentGroup();
            var bulkRemoval = Send(go, "remove_joint", new JObject());
            Assert.IsTrue(bulkRemoval.Value<bool>("success"), bulkRemoval.ToString());
            Assert.AreEqual(3, bulkRemoval["data"].Value<int>("removedCount"));
            Assert.IsEmpty(go.GetComponents<Joint>());
            Undo.PerformUndo();
            CollectionAssert.AreEqual(new[] { firstBody, secondBody }, go.GetComponents<HingeJoint>().Select(joint => joint.connectedBody));
            Assert.AreSame(firstBody, go.GetComponent<FixedJoint>().connectedBody);
        }

        [Test]
        public void TwoDimensionalTypedRemovalDefaultsToFirstJoint()
        {
            var go = Body(twoD: true);
            var first = go.AddComponent<HingeJoint2D>();
            var second = go.AddComponent<HingeJoint2D>();
            var firstBody = Body(twoD: true).GetComponent<Rigidbody2D>();
            var secondBody = Body(twoD: true).GetComponent<Rigidbody2D>();
            first.connectedBody = firstBody;
            second.connectedBody = secondBody;
            Undo.IncrementCurrentGroup();
            var response = Send(go, "remove_joint", new JObject { ["joint_type"] = "hinge" });
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(1, response["data"].Value<int>("removedCount"));
            Assert.IsTrue(first == null);
            CollectionAssert.AreEqual(new[] { second }, go.GetComponents<HingeJoint2D>());
            Assert.AreSame(secondBody, second.connectedBody);
            Undo.PerformUndo();
            CollectionAssert.AreEqual(new[] { firstBody, secondBody }, go.GetComponents<HingeJoint2D>().Select(joint => joint.connectedBody));
        }

        [Test]
        public void IndexedDeletion_RemovesOnlyRequestedOwnedJoint()
        {
            var go = Body();
            var first = go.AddComponent<FixedJoint>();
            var second = go.AddComponent<FixedJoint>();
            int dirty = EditorUtility.GetDirtyCount(go);
            var rejected = Send(go, "remove_joint", new JObject { ["joint_type"] = "fixed", ["component_index"] = -1 });
            Assert.IsFalse(rejected.Value<bool>("success"), rejected.ToString());
            CollectionAssert.AreEqual(new[] { first, second }, go.GetComponents<FixedJoint>());
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(go));
            var response = Send(go, "remove_joint", new JObject { ["joint_type"] = "fixed", ["component_index"] = 1 });
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.IsTrue(first != null);
            Assert.IsTrue(second == null);
            CollectionAssert.AreEqual(new[] { first }, go.GetComponents<FixedJoint>());
        }
    }
}

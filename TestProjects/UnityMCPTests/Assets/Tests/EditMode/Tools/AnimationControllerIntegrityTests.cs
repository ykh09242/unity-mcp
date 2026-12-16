using System;
using System.IO;
using System.Linq;
using MCPForUnity.Editor.Tools.Animation;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.TestTools;

namespace MCPForUnityTests.EditMode.Tools
{
    public class AnimationControllerIntegrityTests
    {
        private string _root;
        private string _rootGuid;
        private string _path;
        private AnimatorController _controller;

        [SetUp]
        public void SetUp()
        {
            _root = null;
            _rootGuid = null;
            string folder = "__McpAnimationControllerIntegrity_" + Guid.NewGuid().ToString("N");
            string root = "Assets/" + folder;
            Assert.IsEmpty(AssetDatabase.AssetPathToGUID(root, AssetPathToGUIDOptions.OnlyExistingAssets));
            Assert.IsFalse(AssetDatabase.IsValidFolder(root));
            string guid = AssetDatabase.CreateFolder("Assets", folder);
            Assert.IsNotEmpty(guid);
            _root = root;
            _rootGuid = guid;
            Assert.AreEqual(_rootGuid, AssetDatabase.AssetPathToGUID(_root, AssetPathToGUIDOptions.OnlyExistingAssets));
            Assert.IsTrue(AssetDatabase.IsValidFolder(_root));
            _path = _root + "/Controller.controller";
            _controller = AnimatorController.CreateAnimatorControllerAtPath(_path);
            Assert.IsNotNull(_controller);
            var machine = _controller.layers[0].stateMachine;
            machine.defaultState = machine.AddState("From");
            machine.AddState("To");
            AssetDatabase.SaveAssets();
        }

        [TearDown]
        public void TearDown()
        {
            if (!string.IsNullOrEmpty(_rootGuid) && AssetDatabase.AssetPathToGUID(_root, AssetPathToGUIDOptions.OnlyExistingAssets) == _rootGuid)
                AssetDatabase.DeleteAsset(_root);
        }

        [Test]
        public void SyncedLayerIsDescribedButOnlyItsSourceOwnsStates()
        {
            _controller.AddLayer(
                new AnimatorControllerLayer
                {
                    name = "Follower",
                    syncedLayerIndex = 0,
                    stateMachine = null,
                }
            );
            EditorUtility.SetDirty(_controller);
            AssetDatabase.SaveAssetIfDirty(_controller);
            var info = Send("get_info", new JObject());
            Assert.IsTrue(info.Value<bool>("success"), info.ToString());
            Assert.AreEqual(0, (int)info["data"]["layers"][1]["syncedLayerIndex"]);
            var graph = Send("get_graph", new JObject());
            Assert.IsTrue(graph.Value<bool>("success"), graph.ToString());
            Assert.IsTrue(graph["data"]["entries"].Any(row => (string)row["kind"] == "synced_layer" && (int)row["synced_layer_index"] == 0));
            var add = new JObject { ["state_name"] = "NewState", ["layer_index"] = 1 };
            var bad = Send("add_state", add);
            Assert.IsFalse(bad.Value<bool>("success"));
            StringAssert.Contains("Follower", bad.ToString());
            string before = Snapshot();
            add["layer_name"] = "Follower";
            add.Remove("layer_index");
            Assert.IsFalse(Send("add_state", add).Value<bool>("success"));
            add["layer_index"] = 0;
            Assert.IsFalse(Send("add_state", add).Value<bool>("success"));
            Assert.AreEqual(before, Snapshot());
            add["layer_name"] = _controller.layers[0].name;
            add["layer_index"] = 0;
            var good = Send("add_state", add);
            Assert.IsTrue(good.Value<bool>("success"), good.ToString());
        }

        private JObject Send(string action, JObject properties)
        {
            properties["controller_path"] = _path;
            return JObject.FromObject(ManageAnimation.HandleCommand(new JObject { ["action"] = "controller_" + action, ["properties"] = properties }));
        }

        private string Snapshot()
        {
            // Include every serialized subasset, including AnyState transitions that GetInfo omits.
            return new JObject
            {
                ["info"] = Send("get_info", new JObject()),
                ["guid"] = AssetDatabase.AssetPathToGUID(_path),
                ["dirtyCount"] = EditorUtility.GetDirtyCount(_controller),
                ["file"] = Convert.ToBase64String(File.ReadAllBytes(Path.Combine(Application.dataPath, _path.Substring("Assets/".Length)))),
                ["assets"] = new JArray(
                    AssetDatabase
                        .LoadAllAssetsAtPath(_path)
                        .OrderBy(asset => asset.GetInstanceIDCompat())
                        .Select(asset => new JObject { ["id"] = asset.GetInstanceIDCompat(), ["serialized"] = EditorJsonUtility.ToJson(asset) })
                ),
            }.ToString(Newtonsoft.Json.Formatting.None);
        }

        private void RejectWithoutMutation(string action, JObject properties, string expectedErrorField = null)
        {
            string before = Snapshot();
            JObject response = Send(action, properties);
            Assert.AreEqual(false, response.Value<bool?>("success"), response.ToString());
            if (expectedErrorField != null)
                StringAssert.Contains($"'{expectedErrorField}'", response.Value<string>("error"), response.ToString());
            Assert.AreEqual(before, Snapshot(), "Rejected input changed controller state, subassets, GUID or file bytes.");
            LogAssert.NoUnexpectedReceived();
        }

        [Test]
        [Combinatorial]
        public void NonStringNamesRejectWithoutCreatingControllerSubassets(
            [Values("state_name", "parameter_name", "from_state", "to_state", "parameter", "mode")] string field,
            [Values("1", "false", "[]", "{}")] string raw
        )
        {
            JToken token = JToken.Parse(raw);
            string action =
                field == "state_name" ? "add_state"
                : field == "parameter_name" ? "add_parameter"
                : "add_transition";
            var properties = new JObject { ["from_state"] = "From", ["to_state"] = "To" };
            if (field == "from_state" || field == "to_state")
            {
                _controller.layers[0].stateMachine.AddState(token.ToString());
                AssetDatabase.SaveAssets();
            }
            if (field == "parameter" || field == "mode")
            {
                var condition = new JObject { ["parameter"] = "P", ["mode"] = "greater" };
                condition[field] = token;
                properties["conditions"] = new JArray(condition);
            }
            else
                properties[field] = token;
            RejectWithoutMutation(action, properties);
        }

        [TestCase("parameter", "false")]
        [TestCase("parameter", "{}")]
        [TestCase("mode", "false")]
        [TestCase("mode", "{}")]
        public void NonStringLaterConditionRejectsBeforeCreatingTransition(string field, string raw)
        {
            var later = new JObject { ["parameter"] = "Later", ["mode"] = "greater" };
            later[field] = JToken.Parse(raw);
            RejectWithoutMutation(
                "add_transition",
                new JObject
                {
                    ["from_state"] = "From",
                    ["to_state"] = "To",
                    ["conditions"] = new JArray(new JObject { ["parameter"] = "First" }, later),
                }
            );
        }

        [Test]
        public void StringFalseModeAndUnusedMalformedConditionSettingsRetainTheirMeaning()
        {
            JObject response = Send(
                "add_transition",
                new JObject
                {
                    ["from_state"] = "From",
                    ["to_state"] = "To",
                    ["conditions"] = new JArray(
                        new JObject { ["parameter"] = "P", ["mode"] = "false" },
                        new JObject
                        {
                            ["parameter"] = JValue.CreateNull(),
                            ["mode"] = false,
                            ["threshold"] = "bad",
                        }
                    ),
                }
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            var conditions = _controller.layers[0].stateMachine.states.Single(s => s.state.name == "From").state.transitions.Single().conditions;
            Assert.AreEqual(1, conditions.Length);
            Assert.AreEqual(AnimatorConditionMode.IfNot, conditions[0].mode);
            Assert.AreEqual("P", conditions[0].parameter);
        }

        [TestCase("From", "less_than")]
        [TestCase("AnyState", "less_than")]
        [TestCase("AnyState", "unknown")]
        [TestCase("From", "")]
        public void UnsupportedExplicitConditionModePreservesController(string from, string mode)
        {
            RejectWithoutMutation(
                "add_transition",
                new JObject
                {
                    ["from_state"] = from,
                    ["to_state"] = "To",
                    ["conditions"] = new JArray(
                        new JObject { ["parameter"] = "First", ["mode"] = "less" },
                        JValue.CreateNull(),
                        new JObject { ["parameter"] = "Later", ["mode"] = mode }
                    ),
                },
                "conditions[2].mode"
            );
        }

        [Test]
        public void SupportedConditionModesAndPlaceholdersPersist()
        {
            var modes = new (string Input, AnimatorConditionMode Saved)[]
            {
                ("GrEaTeR", AnimatorConditionMode.Greater),
                ("less", AnimatorConditionMode.Less),
                ("equals", AnimatorConditionMode.Equals),
                ("notequal", AnimatorConditionMode.NotEqual),
                ("not_equal", AnimatorConditionMode.NotEqual),
                ("if", AnimatorConditionMode.If),
                ("true", AnimatorConditionMode.If),
                ("ifnot", AnimatorConditionMode.IfNot),
                ("if_not", AnimatorConditionMode.IfNot),
                ("false", AnimatorConditionMode.IfNot),
                (null, AnimatorConditionMode.Greater),
            };
            var input = new JArray(new JObject { ["parameter"] = "Omitted" }, JValue.CreateNull(), new JObject { ["mode"] = "unused" });
            foreach (var (mode, _) in modes)
                input.Add(new JObject { ["parameter"] = "P", ["mode"] = mode });

            JObject response = Send(
                "add_transition",
                new JObject
                {
                    ["from_state"] = "From",
                    ["to_state"] = "To",
                    ["conditions"] = input,
                }
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(modes.Length + 1, response["data"].Value<int>("conditionCount"));

            AssetDatabase.ImportAsset(_path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            var reloaded = AssetDatabase.LoadAssetAtPath<AnimatorController>(_path);
            var conditions = reloaded.layers[0].stateMachine.states.Single(s => s.state.name == "From").state.transitions.Single().conditions;
            CollectionAssert.AreEqual(new[] { AnimatorConditionMode.Greater }.Concat(modes.Select(mode => mode.Saved)), conditions.Select(c => c.mode));
            Assert.AreEqual("Omitted", conditions[0].parameter);
        }

        [Test]
        [Combinatorial]
        public void NonStringControllerPathRejectsBeforeMissingRequiredEditName(
            [Values("add_state", "add_parameter")] string action,
            [Values("0", "false", "[]", "{}")] string raw
        )
        {
            // Omit the edit name so even the baseline cannot mutate a coincident global asset.
            string before = Snapshot();
            JObject response = JObject.FromObject(
                ManageAnimation.HandleCommand(new JObject { ["action"] = "controller_" + action, ["controller_path"] = JToken.Parse(raw) })
            );
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("'controllerPath' must be a string", response.Value<string>("error"));
            Assert.AreEqual(before, Snapshot());
            LogAssert.NoUnexpectedReceived();
        }

        [TestCase("speed")]
        [TestCase("is_default")]
        public void InvalidLateStateValueDoesNotCreateStateOrSubasset(string property)
        {
            RejectWithoutMutation("add_state", new JObject { ["state_name"] = "New", [property] = "bad" }, property == "is_default" ? "isDefault" : property);
        }

        [TestCase("Missing.anim")]
        [TestCase("../Missing.anim")]
        public void ExplicitUnresolvedClipDoesNotCreateState(string clip)
        {
            RejectWithoutMutation("add_state", new JObject { ["state_name"] = "New", ["clip_path"] = clip.StartsWith("..") ? clip : _root + "/" + clip });
        }

        [TestCase("From")]
        [TestCase("AnyState")]
        public void InvalidTransitionValueDoesNotCreateTransitionSubasset(string from)
        {
            RejectWithoutMutation(
                "add_transition",
                new JObject
                {
                    ["from_state"] = from,
                    ["to_state"] = "To",
                    ["duration"] = "bad",
                },
                "duration"
            );
        }

        [TestCase("From", "object")]
        [TestCase("From", "string")]
        [TestCase("From", "integer")]
        [TestCase("From", "boolean")]
        [TestCase("AnyState", "object")]
        [TestCase("AnyState", "string")]
        [TestCase("AnyState", "integer")]
        [TestCase("AnyState", "boolean")]
        public void InvalidConditionsContainerDoesNotCreateTransitionSubasset(string from, string shape)
        {
            JToken conditions = shape switch
            {
                "object" => new JObject(),
                "string" => new JValue("invalid"),
                "integer" => new JValue(1),
                "boolean" => new JValue(true),
                _ => throw new ArgumentOutOfRangeException(nameof(shape)),
            };
            RejectWithoutMutation(
                "add_transition",
                new JObject
                {
                    ["from_state"] = from,
                    ["to_state"] = "To",
                    ["conditions"] = conditions,
                }
            );
        }

        [TestCase("From", "omitted")]
        [TestCase("From", "null")]
        [TestCase("From", "empty")]
        [TestCase("AnyState", "omitted")]
        [TestCase("AnyState", "null")]
        [TestCase("AnyState", "empty")]
        public void OptionalConditionsContainersKeepUnconditionalTransitionDefaults(string from, string shape)
        {
            var properties = new JObject { ["from_state"] = from, ["to_state"] = "To" };
            if (shape == "null")
                properties["conditions"] = JValue.CreateNull();
            else if (shape == "empty")
                properties["conditions"] = new JArray();
            JObject response = Send("add_transition", properties);
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(0, response["data"].Value<int>("conditionCount"));
            var machine = _controller.layers[0].stateMachine;
            var transition =
                from == "AnyState" ? machine.anyStateTransitions.Single() : machine.states.Single(s => s.state.name == from).state.transitions.Single();
            Assert.IsEmpty(transition.conditions);
            Assert.IsTrue(transition.hasExitTime);
            Assert.AreEqual(0.25f, transition.duration);
            Assert.AreEqual(0.75f, transition.exitTime);
        }

        [TestCase("From")]
        [TestCase("AnyState")]
        public void InvalidLaterConditionDoesNotCreatePartialTransition(string from)
        {
            RejectWithoutMutation(
                "add_transition",
                new JObject
                {
                    ["from_state"] = from,
                    ["to_state"] = "To",
                    ["conditions"] = new JArray(
                        new JObject { ["parameter"] = "First", ["threshold"] = 0 },
                        new JObject { ["parameter"] = "Later", ["threshold"] = "bad" }
                    ),
                },
                "conditions[1].threshold"
            );
        }

        [TestCase("float")]
        [TestCase("int")]
        [TestCase("bool")]
        public void InvalidParameterDefaultDoesNotAddParameter(string type)
        {
            RejectWithoutMutation(
                "add_parameter",
                new JObject
                {
                    ["parameter_name"] = "New",
                    ["parameter_type"] = type,
                    ["default_value"] = "bad",
                },
                "defaultValue"
            );
        }

        [Test]
        public void NullNumericParameterDefaultRemainsRejectedWithoutAddingParameter()
        {
            RejectWithoutMutation("add_parameter", new JObject { ["parameter_name"] = "New", ["default_value"] = JValue.CreateNull() }, "defaultValue");
        }

        [TestCase("float")]
        [TestCase("int")]
        [TestCase("bool")]
        public void ExplicitNullIsRejectedForTypedParameterDefaults(string type)
        {
            RejectWithoutMutation(
                "add_parameter",
                new JObject
                {
                    ["parameter_name"] = "New",
                    ["parameter_type"] = type,
                    ["default_value"] = JValue.CreateNull(),
                },
                "defaultValue"
            );
        }

        [Test]
        public void TriggerAcceptsAnUnusedNullDefault()
        {
            JObject response = Send(
                "add_parameter",
                new JObject
                {
                    ["parameter_name"] = "Fire",
                    ["parameter_type"] = "trigger",
                    ["default_value"] = JValue.CreateNull(),
                }
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            var parameter = _controller.parameters.Single();
            Assert.AreEqual("Fire", parameter.name);
            Assert.AreEqual(AnimatorControllerParameterType.Trigger, parameter.type);
        }

        [Test]
        public void ExistingNonControllerDestinationPreservesObjectGuidAndContents()
        {
            string collision = _root + "/Collision.controller";
            AssetDatabase.CreateFolder(_root, "Collision.controller");
            var existing = AssetDatabase.LoadMainAssetAtPath(collision);
            string guid = AssetDatabase.AssetPathToGUID(collision);
            Assert.IsNotNull(existing);
            Assert.IsFalse(existing is AnimatorController);
            JObject response = JObject.FromObject(
                ManageAnimation.HandleCommand(new JObject { ["action"] = "controller_create", ["controller_path"] = collision })
            );
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreSame(existing, AssetDatabase.LoadMainAssetAtPath(collision));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(collision));
            Assert.IsTrue(AssetDatabase.IsValidFolder(collision));
        }

        [Test]
        public void NewControllerPersistsAtRequestedPathWithBaseLayer()
        {
            string path = _root + "/New.controller";
            JObject response = JObject.FromObject(ManageAnimation.HandleCommand(new JObject { ["action"] = "controller_create", ["controller_path"] = path }));
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            var controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(path);
            Assert.IsNotNull(controller);
            Assert.AreEqual(path, AssetDatabase.GetAssetPath(controller));
            Assert.AreEqual(1, controller.layers.Length);
            Assert.IsTrue(AssetDatabase.Contains(controller.layers[0].stateMachine));
        }

        [Test]
        public void SerializedPropertiesRetainClipZeroSpeedAndFalseDefault()
        {
            string clipPath = _root + "/Motion.anim";
            var clip = new AnimationClip { name = "Motion" };
            AssetDatabase.CreateAsset(clip, clipPath);
            var originalDefault = _controller.layers[0].stateMachine.defaultState;
            var properties = new JObject
            {
                ["controller_path"] = _path,
                ["state_name"] = "New",
                ["clip_path"] = clipPath,
                ["speed"] = "0",
                ["is_default"] = false,
            };
            JObject response = JObject.FromObject(
                ManageAnimation.HandleCommand(new JObject { ["action"] = "controller_add_state", ["properties"] = properties.ToString() })
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            var state = _controller.layers[0].stateMachine.states.Single(s => s.state.name == "New").state;
            Assert.AreSame(clip, state.motion);
            Assert.AreEqual(0f, state.speed);
            Assert.AreSame(originalDefault, _controller.layers[0].stateMachine.defaultState);
        }

        [Test]
        public void DeletedControllerDestinationCanBeRecreated()
        {
            string path = _root + "/Recreated.controller";
            Assert.IsNotNull(AnimatorController.CreateAnimatorControllerAtPath(path));
            AssetDatabase.SaveAssets();
            Assert.IsTrue(AssetDatabase.DeleteAsset(path));
            Assert.IsNull(AssetDatabase.LoadMainAssetAtPath(path));
            Assert.IsEmpty(AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets));
            JObject response = JObject.FromObject(ManageAnimation.HandleCommand(new JObject { ["action"] = "controller_create", ["controller_path"] = path }));
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<AnimatorController>(path));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void OmittedAndNullClipKeepOptionalStateDefaults(bool explicitNull)
        {
            var properties = new JObject { ["state_name"] = "New" };
            if (explicitNull)
                properties["clip_path"] = JValue.CreateNull();
            JObject response = Send("add_state", properties);
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            var state = _controller.layers[0].stateMachine.states.Single(s => s.state.name == "New").state;
            Assert.IsNull(state.motion);
            Assert.AreEqual(1f, state.speed);
        }

        [TestCase("float")]
        [TestCase("integer")]
        [TestCase("boolean")]
        public void ValidZeroAndFalseParameterDefaultsArePreserved(string type)
        {
            JObject response = Send(
                "add_parameter",
                new JObject
                {
                    ["parameter_name"] = "New",
                    ["parameter_type"] = type,
                    ["default_value"] = type == "boolean" ? (JToken)false : (JToken)"0",
                }
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            var parameter = _controller.parameters.Single();
            Assert.AreEqual(0f, parameter.defaultFloat);
            Assert.AreEqual(0, parameter.defaultInt);
            Assert.IsFalse(parameter.defaultBool);
        }

        [Test]
        public void TransitionDefaultsAndIgnoredConditionEntriesRemainCompatible()
        {
            JObject response = Send(
                "add_transition",
                new JObject
                {
                    ["from_state"] = "Any",
                    ["to_state"] = "To",
                    ["has_exit_time"] = false,
                    ["duration"] = "0",
                    ["conditions"] = new JArray(
                        1,
                        new JObject { ["mode"] = "unknown" },
                        new JObject
                        {
                            ["parameter"] = "Speed",
                            ["mode"] = JValue.CreateNull(),
                            ["threshold"] = "-2",
                        }
                    ),
                }
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            var transition = _controller.layers[0].stateMachine.anyStateTransitions.Single();
            Assert.IsFalse(transition.hasExitTime);
            Assert.AreEqual(0f, transition.duration);
            Assert.AreEqual(0.75f, transition.exitTime);
            Assert.AreEqual(AnimatorConditionMode.Greater, transition.conditions.Single().mode);
            Assert.AreEqual(-2f, transition.conditions[0].threshold);
        }

        [TestCase("Additive", AnimatorLayerBlendingMode.Additive)]
        [TestCase("", AnimatorLayerBlendingMode.Override)]
        public void LayerModeCompatibilityAndZeroWeightRemainUnchanged(string mode, AnimatorLayerBlendingMode expected)
        {
            JObject response = Send(
                "add_layer",
                new JObject
                {
                    ["layer_name"] = "Extra",
                    ["blending_mode"] = mode,
                    ["weight"] = 0,
                }
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            var layer = _controller.layers.Last();
            Assert.AreEqual(expected, layer.blendingMode);
            Assert.AreEqual(0f, layer.defaultWeight);
        }

        [Test]
        public void UnknownLayerModeRejectsWithoutControllerMutations()
        {
            string before = Snapshot();
            JObject response = Send(
                "add_layer",
                new JObject
                {
                    ["layer_name"] = "Extra",
                    ["blending_mode"] = "unknown",
                    ["weight"] = 0,
                }
            );
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual("'blendingMode' must be Override or Additive", response.Value<string>("message"));
            Assert.AreEqual(before, Snapshot(), "Rejected mode changed controller state, subassets, GUID or file bytes.");
            LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void RemovingBaseLayerRemainsRejectedWithoutMutations()
        {
            RejectWithoutMutation("remove_layer", new JObject { ["layer_index"] = 0 });
        }

        [Test]
        public void Public1DTreePersistsExplicitThresholdsAndProtectsExistingAutomaticTrees()
        {
            var properties = new JObject { ["state_name"] = "Move", ["blend_parameter"] = "Speed" };
            var created = Send("create_blend_tree_1d", properties);
            Assert.IsTrue(created.Value<bool>("success"), created.ToString());
            string clipPath = _root + "/Motion.anim";
            AssetDatabase.CreateAsset(new AnimationClip(), clipPath);
            properties["clip_path"] = clipPath;
            // Include an out-of-order insertion with the same motion.
            foreach (float threshold in new[] { 1f, 2f, -1f })
            {
                properties["threshold"] = threshold;
                JObject added = Send("add_blend_tree_child", properties);
                Assert.IsTrue(added.Value<bool>("success"), added.ToString());
                Assert.AreEqual(threshold, added["data"].Value<float>("threshold"));
            }
            AssetDatabase.ImportAsset(_path, ImportAssetOptions.ForceUpdate);
            _controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(_path);
            var tree = (BlendTree)_controller.layers[0].stateMachine.states.Single(s => s.state.name == "Move").state.motion;
            Assert.IsFalse(tree.useAutomaticThresholds);
            CollectionAssert.AreEquivalent(new[] { 1f, 2f, -1f }, tree.children.Select(child => child.threshold).ToArray());

            tree.useAutomaticThresholds = true;
            EditorUtility.SetDirty(tree);
            AssetDatabase.SaveAssetIfDirty(tree);
            string before = Snapshot();
            var rejected = Send("add_blend_tree_child", properties);
            Assert.IsFalse(rejected.Value<bool>("success"), rejected.ToString());
            StringAssert.Contains("automatic thresholds", rejected.Value<string>("message"));
            Assert.AreEqual(before, Snapshot());
        }

        [TestCase(false, BlendTreeType.Simple1D)]
        [TestCase(false, BlendTreeType.FreeformCartesian2D)]
        [TestCase(true, BlendTreeType.Simple1D)]
        [TestCase(true, BlendTreeType.FreeformCartesian2D)]
        public void AddBlendTreeChild_OnlyWritesTreesOwnedByRequestedController(bool external, BlendTreeType type)
        {
            var owner = external ? AnimatorController.CreateAnimatorControllerAtPath(_root + "/Owner.controller") : _controller;
            string ownerPath = AssetDatabase.GetAssetPath(owner);
            var tree = new BlendTree
            {
                name = "Move",
                blendType = type,
                useAutomaticThresholds = false,
            };
            AssetDatabase.AddObjectToAsset(tree, owner);
            var state = _controller.layers[0].stateMachine.states.Single(s => s.state.name == "From").state;
            state.motion = tree;
            EditorUtility.SetDirty(state);
            var clip = new AnimationClip();
            string clipPath = _root + "/Child.anim";
            AssetDatabase.CreateAsset(clip, clipPath);
            AssetDatabase.SaveAssets();

            byte[] requestedBytes = File.ReadAllBytes(_path);
            byte[] ownerBytes = File.ReadAllBytes(ownerPath);
            int treeDirty = EditorUtility.GetDirtyCount(tree);
            int ownerDirty = EditorUtility.GetDirtyCount(owner);
            int controllerDirty = EditorUtility.GetDirtyCount(_controller);
            JObject response = Send(
                "add_blend_tree_child",
                new JObject
                {
                    ["state_name"] = state.name,
                    ["clip_path"] = clipPath,
                    ["threshold"] = 2,
                    ["position"] = new JArray(2, 3),
                }
            );
            if (external)
            {
                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                StringAssert.Contains(ownerPath, response.Value<string>("message"));
                Assert.IsEmpty(tree.children);
                Assert.AreEqual(treeDirty, EditorUtility.GetDirtyCount(tree));
                Assert.AreEqual(ownerDirty, EditorUtility.GetDirtyCount(owner));
                Assert.AreEqual(controllerDirty, EditorUtility.GetDirtyCount(_controller));
                CollectionAssert.AreEqual(requestedBytes, File.ReadAllBytes(_path));
                CollectionAssert.AreEqual(ownerBytes, File.ReadAllBytes(ownerPath));
                return;
            }

            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(tree, out string _, out long fileId));
            Assert.AreEqual(fileId.ToString(System.Globalization.CultureInfo.InvariantCulture), response["data"]["verification"].Value<string>("file_id"));
            AssetDatabase.ImportAsset(ownerPath, ImportAssetOptions.ForceUpdate);
            var reloaded = AssetDatabase.LoadAssetAtPath<AnimatorController>(ownerPath);
            var reloadedState = reloaded.layers[0].stateMachine.states.Single(s => s.state.name == "From").state;
            var child = ((BlendTree)reloadedState.motion).children.Single();
            Assert.AreEqual(clipPath, AssetDatabase.GetAssetPath(child.motion));
            if (type == BlendTreeType.Simple1D)
                Assert.AreEqual(2f, child.threshold);
            else
                Assert.AreEqual(new Vector2(2, 3), child.position);
        }

        [TestCase("create_blend_tree_1d")]
        [TestCase("create_blend_tree_2d")]
        public void BlendTreeCreationWithExistingOrdinaryStateNameDoesNotMutateController(string action)
        {
            RejectWithoutMutation(
                action,
                new JObject
                {
                    ["state_name"] = "From",
                    ["blend_parameter"] = "Speed",
                    ["blend_parameter_x"] = "Speed",
                    ["blend_parameter_y"] = "Turn",
                }
            );
        }

        [TestCase("create_blend_tree_1d", "Simple1D")]
        [TestCase("create_blend_tree_2d", "SimpleDirectional2D")]
        public void RepeatedBlendTreeCreationPreservesOriginalStateAndMotion(string action, string blendType)
        {
            var properties = new JObject
            {
                ["state_name"] = "Move",
                ["blend_parameter"] = "Speed",
                ["blend_parameter_x"] = "Speed",
                ["blend_parameter_y"] = "Turn",
            };
            JObject response = Send(action, properties);
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            var state = _controller.layers[0].stateMachine.states.Single(s => s.state.name == "Move").state;
            var motion = state.motion as BlendTree;
            Assert.IsNotNull(motion);
            Assert.AreEqual(state.name, response["data"].Value<string>("stateName"));
            Assert.AreEqual(blendType, motion.blendType.ToString());
            Assert.AreEqual("Speed", motion.blendParameter);
            if (action == "create_blend_tree_2d")
                Assert.AreEqual("Turn", motion.blendParameterY);

            RejectWithoutMutation(action, properties);
            Assert.AreSame(motion, state.motion);
            Assert.AreEqual(3, _controller.layers[0].stateMachine.states.Length);
        }

        [TestCase(1)]
        [TestCase(4)]
        [TestCase(16)]
        public void ControllerInfoPreservesLayerAndGraphCountsAndReadsChangesOnNextCall(int layerCount)
        {
            for (int i = 1; i < layerCount; i++)
            {
                _controller.AddLayer("Layer" + i);
                _controller.layers[i].stateMachine.AddState("Aux");
            }
            _controller.AddParameter("Speed", AnimatorControllerParameterType.Float);
            var machine = _controller.layers[0].stateMachine;
            var transition = machine.defaultState.AddTransition(machine.states.Single(s => s.state.name == "To").state);
            transition.AddCondition(AnimatorConditionMode.Greater, 2f, "Speed");
            AssetDatabase.SaveAssets();

            string before = Snapshot();
            JObject response = Send("get_info", new JObject());
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(layerCount, response["data"].Value<int>("layerCount"));
            Assert.AreEqual(1, response["data"].Value<int>("parameterCount"));
            Assert.AreEqual(layerCount, response["data"]["layers"].Count());
            var firstLayer = response["data"]["layers"][0];
            Assert.AreEqual(2, firstLayer.Value<int>("stateCount"));
            var from = firstLayer["states"].Single(s => s.Value<string>("name") == "From");
            Assert.AreEqual(1, from.Value<int>("transitionCount"));
            Assert.AreEqual(1, from["transitions"][0].Value<int>("conditionCount"));
            Assert.AreEqual(2f, from["transitions"][0]["conditions"][0].Value<float>("threshold"));
            for (int i = 1; i < layerCount; i++)
            {
                Assert.AreEqual("Layer" + i, response["data"]["layers"][i].Value<string>("name"));
                Assert.AreEqual(1, response["data"]["layers"][i].Value<int>("stateCount"));
            }
            Assert.AreEqual(before, Snapshot());

            machine.AddState("Later");
            _controller.AddParameter("Later", AnimatorControllerParameterType.Bool);
            AssetDatabase.SaveAssets();
            before = Snapshot();
            JObject next = Send("get_info", new JObject());
            Assert.AreEqual(3, next["data"]["layers"][0].Value<int>("stateCount"));
            Assert.AreEqual(2, next["data"].Value<int>("parameterCount"));
            Assert.AreEqual(before, Snapshot(), "Controller info must remain a read after graph changes.");
        }
    }
}

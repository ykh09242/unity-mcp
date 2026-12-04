using System.IO;
using System.Linq;
using MCPForUnity.Editor.Tools.Animation;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;

namespace MCPForUnityTests.Editor.Tools
{
    public class ControllerLayerSaveTests : NativeAssetSaveFixture
    {
        [TestCase(false)]
        [TestCase(true)]
        public void ConflictingAssignmentPreservesSceneAndUndo(bool reversed)
        {
            string project = System.Environment.GetEnvironmentVariable("MCP_DEV14_PROJECT_ROOT");
            if (string.IsNullOrEmpty(project) || Path.GetFullPath(project) != Directory.GetParent(UnityEngine.Application.dataPath).FullName)
                Assert.Ignore("Undo verification requires the disposable test project.");
            string path = Folder + "/Assign.controller";
            AnimatorController.CreateAnimatorControllerAtPath(path);
            var first = new UnityEngine.GameObject("AssignmentFirst");
            var second = new UnityEngine.GameObject("AssignmentSecond");
            var marker = new UnityEngine.GameObject("AssignmentUndoMarker");
            try
            {
                var left = first.AddComponent<UnityEngine.Animator>();
                var right = second.AddComponent<UnityEngine.Animator>();
                var bytes = File.ReadAllBytes(path);
                int firstDirty = EditorUtility.GetDirtyCount(left);
                int secondDirty = EditorUtility.GetDirtyCount(right);
                Undo.IncrementCurrentGroup();
                Undo.RegisterCreatedObjectUndo(marker, "Owned assignment test marker");
                Undo.IncrementCurrentGroup();
                var request = new JObject
                {
                    ["action"] = "controller_assign",
                    ["controller_path"] = path,
                    ["target"] = new JObject { ["find"] = reversed ? second.name : first.name },
                    ["properties"] = new JObject { ["target"] = new JObject { ["find"] = reversed ? first.name : second.name } },
                };
                var response = JObject.FromObject(ManageAnimation.HandleCommand(request));
                Assert.IsFalse((bool)response["success"], response.ToString());
                Assert.IsNull(left.runtimeAnimatorController);
                Assert.IsNull(right.runtimeAnimatorController);
                Assert.AreEqual(firstDirty, EditorUtility.GetDirtyCount(left));
                Assert.AreEqual(secondDirty, EditorUtility.GetDirtyCount(right));
                CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
                Undo.PerformUndo();
                Assert.IsTrue(marker == null, "The refusal must leave the previous Undo entry on top.");
            }
            finally
            {
                if (marker != null)
                    UnityEngine.Object.DestroyImmediate(marker);
                UnityEngine.Object.DestroyImmediate(first);
                UnityEngine.Object.DestroyImmediate(second);
            }
        }

        [TestCase("controller_remove_layer", false)]
        [TestCase("controller_remove_layer", true)]
        [TestCase("controller_set_layer_weight", false)]
        [TestCase("controller_set_layer_weight", true)]
        [TestCase("controller_remove_layer", true, true)]
        [TestCase("controller_remove_layer", false, true)]
        [TestCase("controller_set_layer_weight", true, true)]
        [TestCase("controller_set_layer_weight", false, true)]
        public void BothLayerSelectorsMustAgree(string action, bool conflict, bool split = false)
        {
            string path = Folder + "/Selectors.controller";
            var controller = AnimatorController.CreateAnimatorControllerAtPath(path);
            controller.AddLayer("Target");
            controller.AddLayer("Other");
            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssetIfDirty(controller);
            var before = File.ReadAllBytes(path);
            var request = new JObject
            {
                ["action"] = action,
                ["controller_path"] = path,
                ["properties"] = new JObject
                {
                    ["layer_index"] = 1,
                    ["layer_name"] = conflict ? "Other" : "Target",
                    ["weight"] = 0.75,
                },
            };
            if (split)
            {
                ((JObject)request["properties"]).Remove("layer_name");
                request["layerIndex"] = conflict ? 2 : 1;
            }
            var result = JObject.FromObject(ManageAnimation.HandleCommand(request));
            Assert.AreEqual(!conflict, result.Value<bool>("success"), result.ToString());
            if (conflict)
            {
                CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
                Assert.IsFalse(EditorUtility.IsDirty(controller));
            }
            var saved = AssetDatabase.LoadAssetAtPath<AnimatorController>(ReadDiskCopy(path));
            Assert.IsTrue(saved.layers.Any(layer => layer.name == "Other"));
            if (action == "controller_remove_layer")
                Assert.AreEqual(conflict, saved.layers.Any(layer => layer.name == "Target"));
            else if (!conflict)
                Assert.AreEqual(0.75f, saved.layers[1].defaultWeight);
        }

        [TestCase("controller_add_layer", "sibling")]
        [TestCase("controller_add_layer", "clean")]
        [TestCase("controller_remove_layer", "sibling")]
        [TestCase("controller_remove_layer", "clean")]
        [TestCase("controller_set_layer_weight", "sibling")]
        [TestCase("controller_set_layer_weight", "clean")]
        [TestCase("controller_add_layer", "raw")]
        public void LayerEditPreservesPendingChanges(string action, string edit)
        {
            string path = Folder + "/Target.controller";
            bool raw = edit == "raw";
            var controller = AnimatorController.CreateAnimatorControllerAtPath(path);
            var baseMachine = controller.layers[0].stateMachine;
            AnimatorState sibling = null;
            if (!raw)
            {
                sibling = baseMachine.AddState("Unrelated");
                controller.AddLayer("Existing");
                var layers = controller.layers;
                layers[1].defaultWeight = 0.25f;
                controller.layers = layers;
                EditorUtility.SetDirty(controller);
                AssetDatabase.SaveAssetIfDirty(controller);
                Assert.IsTrue(AssetDatabase.LoadAllAssetsAtPath(path).All(obj => !EditorUtility.IsDirty(obj)));
            }
            byte[] before = File.ReadAllBytes(path);
            var initial = Graph(controller);
            string mainId = Identity(controller);
            string baseId = Identity(baseMachine);
            string siblingId = raw ? null : Identity(sibling);
            string selectedId = raw ? null : Identity(controller.layers[1].stateMachine);
            var originalIds = AssetDatabase.LoadAllAssetsAtPath(path).Select(Identity).ToArray();
            if (edit == "sibling")
            {
                sibling.speed = 3.5f;
                EditorUtility.SetDirty(sibling);
            }
            Assert.AreEqual(raw, EditorUtility.IsDirty(controller));
            Assert.AreEqual(raw, EditorUtility.IsDirty(baseMachine));
            if (!raw)
                Assert.AreEqual(edit == "sibling", EditorUtility.IsDirty(sibling));
            EditExternalFile();
            var request = new JObject { ["action"] = action, ["controllerPath"] = path };
            if (raw)
            {
                request["clipPath"] = null;
                request["stateName"] = "OwnedState";
                request["parameterName"] = "OwnedParameter";
                request["layerName"] = "OwnedLayer";
            }
            else
            {
                var properties = new JObject { ["layerName"] = action == "controller_add_layer" ? "Requested" : "Existing" };
                if (action != "controller_remove_layer")
                    properties["weight"] = 0.75f;
                request["properties"] = properties;
            }
            TestContext.WriteLine("request=" + request.ToString(Newtonsoft.Json.Formatting.None));
            var response = JObject.FromObject(ManageAnimation.HandleCommand(request));
            bool success = response.Value<bool>("success");
            bool changed = !before.SequenceEqual(File.ReadAllBytes(path));
            bool dirtyMain = EditorUtility.IsDirty(controller);
            bool dirtyBase = EditorUtility.IsDirty(baseMachine);
            bool dirtySibling = sibling != null && EditorUtility.IsDirty(sibling);
            var live = Graph(controller);
            var retainedIds = AssetDatabase.LoadAllAssetsAtPath(path).Select(Identity).ToArray();
            Assert.AreEqual(mainId, Identity(controller));
            Assert.AreEqual(baseId, Identity(controller.layers[0].stateMachine));
            if (!raw)
            {
                Assert.AreEqual(siblingId, Identity(baseMachine.states.Single().state));
                if (!success || action != "controller_remove_layer")
                    Assert.AreEqual(selectedId, Identity(controller.layers[1].stateMachine));
            }
            AssertExternalFilePreserved();
            var disk = Graph(AssetDatabase.LoadAssetAtPath<AnimatorController>(ReadDiskCopy(path)));
            string observed =
                $"response={response} changed={changed} dirtyMain={dirtyMain} dirtyBase={dirtyBase} dirtySibling={dirtySibling} live={live} disk={disk}";
            TestContext.WriteLine(observed);
            if (raw)
                Assert.IsFalse(success, observed);
            if (edit == "clean")
                Assert.IsTrue(success, observed);
            if (!success)
            {
                StringAssert.IsMatch("(?i)dirty|unsaved|pending", response.ToString(), observed);
                CollectionAssert.AreEquivalent(originalIds, retainedIds, observed);
            }
            var expectedDisk = (JObject)initial.DeepClone();
            var expectedLayers = (JArray)expectedDisk["layers"];
            if (success && action == "controller_add_layer")
                expectedLayers.Add(
                    new JObject
                    {
                        ["name"] = "Requested",
                        ["machine"] = "Requested",
                        ["weight"] = 0.75f,
                    }
                );
            else if (success && action == "controller_remove_layer")
                expectedLayers.RemoveAt(1);
            else if (success)
                expectedLayers[1]["weight"] = 0.75f;
            var expectedLive = (JObject)expectedDisk.DeepClone();
            if (edit == "sibling")
                expectedLive["speeds"][0] = 3.5f;
            if (raw)
                expectedLayers.Clear();
            Assert.IsTrue(JToken.DeepEquals(expectedLive, live), observed);
            Assert.IsTrue(JToken.DeepEquals(expectedDisk, disk), observed);
            Assert.AreEqual(success, changed, observed);
            Assert.AreEqual(raw, dirtyMain, observed);
            Assert.AreEqual(raw, dirtyBase, observed);
            Assert.AreEqual(edit == "sibling", dirtySibling, observed);
        }

        private static JObject Graph(AnimatorController controller) =>
            new JObject
            {
                ["layers"] = new JArray(
                    controller.layers.Select(l => new JObject
                    {
                        ["name"] = l.name,
                        ["machine"] = l.stateMachine.name,
                        ["weight"] = l.defaultWeight,
                    })
                ),
                ["speeds"] = new JArray(controller.layers.SelectMany(l => l.stateMachine.states).Select(s => s.state.speed)),
            };
    }
}

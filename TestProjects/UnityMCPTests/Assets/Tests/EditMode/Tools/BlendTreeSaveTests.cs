using System.IO;
using System.Linq;
using MCPForUnity.Editor.Tools.Animation;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace MCPForUnityTests.Editor.Tools
{
    public class BlendTreeSaveTests : NativeAssetSaveFixture
    {
        public enum Operation
        {
            Create1D,
            Create2D,
            AddTo1D,
            AddTo2D,
        }

        [TestCase(false)]
        [TestCase(true)]
        public void UndoCreationRemovesOnlyTheNewStateAndTreeFromTheSavedController(bool twoDimensions)
        {
            string path = Folder + "/Undo.controller";
            var controller = AnimatorController.CreateAnimatorControllerAtPath(path);
            var machine = controller.layers[0].stateMachine;
            var sibling = machine.AddState("Unrelated");
            var existing = new BlendTree { name = "Keep", hideFlags = HideFlags.HideInHierarchy };
            AssetDatabase.AddObjectToAsset(existing, controller);
            sibling.motion = existing;
            controller.AddParameter("Speed", AnimatorControllerParameterType.Float);
            controller.AddParameter("Turn", AnimatorControllerParameterType.Float);
            EditorUtility.SetDirty(sibling);
            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssetIfDirty(controller);
            string[] before = AssetDatabase.LoadAllAssetsAtPath(path).Select(Identity).ToArray();
            var props = new JObject { ["controller_path"] = path, ["state_name"] = "Requested" };
            if (twoDimensions)
            {
                props["blend_parameter_x"] = "Speed";
                props["blend_parameter_y"] = "Turn";
            }
            else
                props["blend_parameter"] = "Speed";
            Undo.IncrementCurrentGroup();
            var reply = JObject.FromObject(
                ManageAnimation.HandleCommand(
                    new JObject { ["action"] = twoDimensions ? "controller_create_blend_tree_2d" : "controller_create_blend_tree_1d", ["properties"] = props }
                )
            );
            Assert.IsTrue(reply.Value<bool>("success"), reply.ToString());
            Assert.AreEqual(2, AssetDatabase.LoadAllAssetsAtPath(path).OfType<BlendTree>().Count());
            Assert.IsInstanceOf<BlendTree>(machine.states.Single(s => s.state.name == "Requested").state.motion);
            Undo.FlushUndoRecordObjects();
            Undo.PerformUndo();
            AssetDatabase.SaveAssetIfDirty(controller);
            CollectionAssert.AreEquivalent(before, AssetDatabase.LoadAllAssetsAtPath(path).Select(Identity).ToArray());
            var saved = ReadDiskCopy(path);
            Assert.AreEqual("Keep", AssetDatabase.LoadAllAssetsAtPath(saved).OfType<BlendTree>().Single().name);
            var only = AssetDatabase.LoadAssetAtPath<AnimatorController>(saved).layers[0].stateMachine.states.Single().state;
            Assert.AreEqual("Unrelated", only.name);
            Assert.AreEqual("Keep", only.motion.name);
        }

        [Test]
        public void SavePreservesIndependentEdits([Values] Operation operation, [Values("selected", "sibling", "external")] string pending)
        {
            bool adding = operation == Operation.AddTo1D || operation == Operation.AddTo2D;
            bool twoDimensions = operation == Operation.Create2D || operation == Operation.AddTo2D;
            string path = Folder + "/Tree.controller";
            string clipPath = Folder + "/External.anim";
            var controller = AnimatorController.CreateAnimatorControllerAtPath(path);
            var machine = controller.layers[0].stateMachine;
            var sibling = machine.AddState("Unrelated");
            foreach (string axis in new[] { "Speed", "Turn", "OtherAxis" })
                controller.AddParameter(axis, AnimatorControllerParameterType.Float);
            var type = twoDimensions ? BlendTreeType.SimpleDirectional2D : BlendTreeType.Simple1D;
            BlendTree tree = null;
            if (adding)
            {
                var state = machine.AddState("Requested");
                tree = new BlendTree
                {
                    name = "Requested",
                    blendType = type,
                    blendParameter = "Speed",
                    blendParameterY = "Turn",
                    useAutomaticThresholds = false,
                };
                AssetDatabase.AddObjectToAsset(tree, controller);
                state.motion = tree;
                EditorUtility.SetDirty(state);
            }
            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssetIfDirty(controller);
            var existing = AssetDatabase.LoadAllAssetsAtPath(path);
            var identities = existing.Select(Identity).ToArray();
            Assert.IsFalse(existing.Any(EditorUtility.IsDirty));
            var bytes = File.ReadAllBytes(path);

            UnityEngine.Object selected = adding ? (UnityEngine.Object)tree : controller;
            if (pending == "selected")
            {
                if (adding)
                    tree.blendParameter = "OtherAxis";
                else
                    controller.AddParameter("PendingParameter", AnimatorControllerParameterType.Bool);
                EditorUtility.SetDirty(selected);
            }
            if (pending == "sibling")
            {
                sibling.speed = 3.5f;
                EditorUtility.SetDirty(sibling);
            }
            EditExternalFile();
            var properties = new JObject { ["controller_path"] = path, ["state_name"] = "Requested" };
            if (adding)
            {
                properties["clip_path"] = clipPath;
                if (twoDimensions)
                    properties["position"] = new JArray(.25f, .75f);
                else
                    properties["threshold"] = .75f;
            }
            else if (twoDimensions)
            {
                properties["blend_parameter_x"] = "Speed";
                properties["blend_parameter_y"] = "Turn";
            }
            else
                properties["blend_parameter"] = "Speed";
            string action =
                adding ? "controller_add_blend_tree_child"
                : twoDimensions ? "controller_create_blend_tree_2d"
                : "controller_create_blend_tree_1d";
            var request = new JObject { ["action"] = action, ["properties"] = properties };
            TestContext.WriteLine("request=" + request.ToString(Formatting.None));
            var response = JObject.FromObject(ManageAnimation.HandleCommand(request));
            bool changed = !bytes.SequenceEqual(File.ReadAllBytes(path));
            bool dirtySelected = EditorUtility.IsDirty(selected);
            bool dirtySibling = EditorUtility.IsDirty(sibling);
            string diskPath = ReadDiskCopy(path);
            var disk = AssetDatabase.LoadAssetAtPath<AnimatorController>(diskPath);
            var live = Observe(controller);
            var saved = Observe(disk);
            TestContext.WriteLine($"response={response} changed={changed} dirtySelected={dirtySelected} dirtySibling={dirtySibling} live={live} disk={saved}");
            CollectionAssert.AreEqual(identities, existing.Select(Identity).ToArray());
            AssertExternalFilePreserved();

            bool shouldWrite = pending == "external";
            Assert.AreEqual(shouldWrite, response.Value<bool>("success"), response.ToString());
            if (!shouldWrite)
                StringAssert.IsMatch("(?i)dirty|unsaved|pending", response.ToString());
            Assert.AreEqual(shouldWrite, changed);
            Assert.AreEqual(pending == "selected", dirtySelected);
            Assert.AreEqual(pending == "sibling", dirtySibling);
            var liveIds = AssetDatabase.LoadAllAssetsAtPath(path).Select(obj => Identity(obj).Split(':')[1]).ToArray();
            CollectionAssert.AreEquivalent(liveIds, AssetDatabase.LoadAllAssetsAtPath(diskPath).Select(obj => Identity(obj).Split(':')[1]).ToArray());
            Assert.AreEqual(existing.Length + (!adding && shouldWrite ? 2 : 0), liveIds.Length);
            foreach (var view in new[] { live, saved })
            {
                bool inEditor = ReferenceEquals(view, live);
                Assert.AreEqual(inEditor && pending == "sibling" ? 3.5f : 1f, view.Value<float>("siblingSpeed"));
                Assert.AreEqual(inEditor && pending == "selected" && !adding, view.Value<bool>("pendingParameter"));
                bool hasTree = adding || shouldWrite;
                Assert.AreEqual(hasTree ? 2 : 1, view.Value<int>("stateCount"));
                if (!hasTree)
                    continue;
                Assert.AreEqual(type.ToString(), view.Value<string>("type"));
                Assert.AreEqual(inEditor && pending == "selected" && adding ? "OtherAxis" : "Speed", view.Value<string>("axis"));
                if (twoDimensions)
                    Assert.AreEqual("Turn", view.Value<string>("axisY"));
                bool hasChild = adding && shouldWrite;
                Assert.AreEqual(hasChild ? 1 : 0, view.Value<int>("children"));
                if (!hasChild)
                    continue;
                Assert.AreEqual(clipPath, view.Value<string>("motion"));
                if (twoDimensions)
                    Assert.AreEqual(new Vector2(.25f, .75f), new Vector2(view.Value<float>("x"), view.Value<float>("y")));
                else
                    Assert.AreEqual(.75f, view.Value<float>("threshold"));
            }
        }

        private static JObject Observe(AnimatorController controller)
        {
            var states = controller.layers[0].stateMachine.states.Select(s => s.state).ToArray();
            var requested = states.SingleOrDefault(s => s.name == "Requested");
            var view = new JObject
            {
                ["stateCount"] = states.Length,
                ["siblingSpeed"] = states.Single(s => s.name == "Unrelated").speed,
                ["pendingParameter"] = controller.parameters.Any(p => p.name == "PendingParameter"),
            };
            if (requested == null || !(requested.motion is BlendTree tree))
                return view;
            view["type"] = tree.blendType.ToString();
            view["axis"] = tree.blendParameter;
            view["axisY"] = tree.blendParameterY;
            var children = tree.children;
            view["children"] = children.Length;
            if (children.Length == 1)
            {
                view["motion"] = AssetDatabase.GetAssetPath(children[0].motion);
                view["threshold"] = children[0].threshold;
                view["x"] = children[0].position.x;
                view["y"] = children[0].position.y;
            }
            return view;
        }
    }
}

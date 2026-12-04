using System.IO;
using System.Linq;
using MCPForUnity.Editor.Tools.Animation;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace MCPForUnityTests.Editor.Tools
{
    public class SameFileControllerSaveTests : NativeAssetSaveFixture
    {
        private const string Requested = "RequestedChange";
        private const string Pending = "PendingParameter";

        [TestCase("controller_add_parameter", "sibling")]
        [TestCase("controller_add_parameter", "clean")]
        [TestCase("controller_add_state", "sibling")]
        [TestCase("controller_add_state", "clean")]
        [TestCase("controller_add_transition", "sibling")]
        [TestCase("controller_add_transition", "clean")]
        [TestCase("controller_add_parameter", "main")]
        public void AuthoringPreservesPendingEdits(string action, string edit)
        {
            string path = Folder + "/Controller.controller";
            var controller = AnimatorController.CreateAnimatorControllerAtPath(path);
            var machine = controller.layers[0].stateMachine;
            var from = machine.AddState("From");
            var to = machine.AddState("To");
            var unrelated = machine.AddState("Unrelated");
            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssetIfDirty(controller);
            byte[] before = File.ReadAllBytes(path);
            var existing = new UnityEngine.Object[] { controller, machine, from, to, unrelated };
            string[] originalIds = existing.Select(Identity).ToArray();
            Assert.IsTrue(AssetDatabase.LoadAllAssetsAtPath(path).All(obj => !EditorUtility.IsDirty(obj)));
            Assert.AreEqual(1f, unrelated.speed);

            if (edit == "sibling")
            {
                unrelated.speed = 3.5f;
                EditorUtility.SetDirty(unrelated);
            }
            if (edit == "main")
            {
                controller.AddParameter(Pending, AnimatorControllerParameterType.Bool);
                EditorUtility.SetDirty(controller);
            }
            Assert.AreEqual(edit == "sibling", EditorUtility.IsDirty(unrelated));
            Assert.AreEqual(edit == "main", EditorUtility.IsDirty(controller));
            EditExternalFile();
            string[] pendingGraph = Snapshot(path);
            var properties = new JObject();
            var request = new JObject
            {
                ["action"] = action,
                ["controllerPath"] = path,
                ["properties"] = properties,
            };
            if (action == "controller_add_parameter")
                properties["parameterName"] = Requested;
            else if (action == "controller_add_state")
                properties["stateName"] = Requested;
            else
            {
                properties["fromState"] = from.name;
                properties["toState"] = to.name;
            }
            TestContext.WriteLine("request=" + request.ToString(Newtonsoft.Json.Formatting.None));
            JObject response = JObject.FromObject(ManageAnimation.HandleCommand(request));

            bool success = response.Value<bool>("success");
            bool fileChanged = !before.SequenceEqual(File.ReadAllBytes(path));
            bool dirtyMain = EditorUtility.IsDirty(controller);
            bool dirtySibling = EditorUtility.IsDirty(unrelated);
            CollectionAssert.AreEqual(originalIds, existing.Select(Identity).ToArray());
            AssertExternalFilePreserved();
            string[] liveGraph = Snapshot(path);
            var live = State(controller);
            var saved = State(AssetDatabase.LoadAssetAtPath<AnimatorController>(ReadDiskCopy(path)));
            string observed = $"response={response} fileChanged={fileChanged} dirtyMain={dirtyMain} dirtySibling={dirtySibling} live={live} disk={saved}";
            TestContext.WriteLine(observed);
            if (edit == "clean")
                Assert.IsTrue(success, observed);
            if (!success)
            {
                StringAssert.IsMatch("(?i)dirty|unsaved|pending", response.ToString(), observed);
                CollectionAssert.AreEqual(pendingGraph, liveGraph, observed);
            }
            Assert.AreEqual(success, fileChanged, observed);
            var expected = new JObject
            {
                ["states"] = success && action == "controller_add_state" ? "From,RequestedChange,To,Unrelated" : "From,To,Unrelated",
                ["parameters"] = success && action == "controller_add_parameter" ? Requested : "",
                ["transitions"] = success && action == "controller_add_transition" ? "To" : "",
                ["siblingSpeed"] = 1f,
            };
            Assert.IsTrue(JToken.DeepEquals(expected, saved), observed);
            if (edit == "sibling")
                expected["siblingSpeed"] = 3.5f;
            if (edit == "main")
                expected["parameters"] = success ? Pending + "," + Requested : Pending;
            Assert.IsTrue(JToken.DeepEquals(expected, live), observed);
            Assert.AreEqual(edit == "main", dirtyMain, observed);
            Assert.AreEqual(edit == "sibling", dirtySibling, observed);
        }

        private static JObject State(AnimatorController controller)
        {
            var states = controller.layers[0].stateMachine.states.Select(value => value.state).ToArray();
            var from = states.Single(s => s.name == "From");
            return new JObject
            {
                ["states"] = string.Join(",", states.Select(s => s.name).OrderBy(name => name)),
                ["parameters"] = string.Join(",", controller.parameters.Select(p => p.name).OrderBy(name => name)),
                ["transitions"] = string.Join(",", from.transitions.Select(t => t.destinationState.name).OrderBy(name => name)),
                ["siblingSpeed"] = states.Single(s => s.name == "Unrelated").speed,
            };
        }

        private static string[] Snapshot(string path) =>
            AssetDatabase.LoadAllAssetsAtPath(path).Select(obj => Identity(obj) + EditorJsonUtility.ToJson(obj)).OrderBy(s => s).ToArray();
    }
}

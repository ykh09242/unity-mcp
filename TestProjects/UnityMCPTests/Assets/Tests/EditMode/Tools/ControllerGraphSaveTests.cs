using System.IO;
using System.Linq;
using MCPForUnity.Editor.Tools.Animation;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using Object = UnityEngine.Object;

namespace MCPForUnityTests.Editor.Tools
{
    public class ControllerGraphSaveTests : NativeAssetSaveFixture
    {
        [Test]
        public void SavePreservesIndependentState(
            [Values(
                "controller_modify_state",
                "controller_delete_state",
                "controller_modify_transition",
                "controller_delete_transition",
                "animator_set_parameter"
            )]
                string action,
            [Values("sibling", "external")] string pending
        )
        {
            string path = Folder + "/Graph.controller";
            var controller = AnimatorController.CreateAnimatorControllerAtPath(path);
            controller.AddParameter("Speed", AnimatorControllerParameterType.Float);
            var machine = controller.layers[0].stateMachine;
            var sibling = machine.AddState("Unrelated");
            var start = machine.AddState("Start");
            var end = machine.AddState("End");
            var editable = machine.AddState("Editable");
            var transition = start.AddTransition(end);
            transition.duration = .25f;
            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssetIfDirty(controller);
            var existing = AssetDatabase.LoadAllAssetsAtPath(path);
            var identities = existing.Select(Identity).ToArray();
            Assert.IsFalse(existing.Any(EditorUtility.IsDirty));
            var bytes = File.ReadAllBytes(path);
            if (pending == "sibling")
            {
                sibling.speed = 3.5f;
                EditorUtility.SetDirty(sibling);
            }
            EditExternalFile();

            bool stateAction = action.EndsWith("_state", System.StringComparison.Ordinal);
            bool delete = action.StartsWith("controller_delete", System.StringComparison.Ordinal);
            bool parameter = action == "animator_set_parameter";
            string selectedId = Identity(stateAction ? (Object)editable : transition);
            GameObject target = null;
            try
            {
                var properties = new JObject();
                if (parameter)
                {
                    string name = Path.GetFileName(Folder);
                    Assert.IsNull(GameObject.Find(name));
                    target = new GameObject(name);
                    target.AddComponent<Animator>().runtimeAnimatorController = controller;
                    properties["target"] = name;
                    properties["parameter_name"] = "Speed";
                    properties["parameter_type"] = "float";
                    properties["value"] = .75f;
                }
                else
                {
                    var graph = Send("controller_get_graph", new JObject { ["controller_path"] = path });
                    Assert.IsTrue(graph.Value<bool>("success"), graph.ToString());
                    string fileId = selectedId.Split(':')[1];
                    Assert.IsTrue(graph["data"]["entries"].Any(node => node.Value<string>("id") == fileId));
                    properties["controller_path"] = path;
                    properties[stateAction ? "state_id" : "transition_id"] = fileId;
                    properties["expected_revision"] = graph["data"]["revision"];
                    if (!delete)
                        properties["changes"] = stateAction ? new JObject { ["speed"] = 2f } : new JObject { ["duration"] = .75f };
                }
                var response = Send(action, properties);
                bool changed = !bytes.SequenceEqual(File.ReadAllBytes(path));
                bool dirtySibling = EditorUtility.IsDirty(sibling);
                string diskPath = ReadDiskCopy(path);
                var live = Observe(controller);
                var saved = Observe(AssetDatabase.LoadAssetAtPath<AnimatorController>(diskPath));
                TestContext.WriteLine($"response={response} changed={changed} dirtySibling={dirtySibling} live={live} disk={saved}");
                AssertExternalFilePreserved();
                bool shouldWrite = pending == "external";
                Assert.AreEqual(shouldWrite, response.Value<bool>("success"), response.ToString());
                if (!shouldWrite)
                    StringAssert.IsMatch("(?i)dirty|unsaved|pending", response.ToString());
                Assert.AreEqual(shouldWrite, changed);
                Assert.AreEqual(!shouldWrite, dirtySibling);
                if (target != null)
                    Assert.AreSame(controller, target.GetComponent<Animator>().runtimeAnimatorController);
                var retained = identities.Where(id => !(delete && shouldWrite && id == selectedId)).ToArray();
                CollectionAssert.AreEquivalent(retained, AssetDatabase.LoadAllAssetsAtPath(path).Select(Identity).ToArray());
                CollectionAssert.AreEquivalent(
                    retained.Select(id => id.Split(':')[1]).ToArray(),
                    AssetDatabase.LoadAllAssetsAtPath(diskPath).Select(obj => Identity(obj).Split(':')[1]).ToArray()
                );
                var expected = new JObject
                {
                    ["siblingSpeed"] = 1f,
                    ["defaultSpeed"] = 0f,
                    ["selectedSpeed"] = 1f,
                    ["duration"] = .25f,
                };
                if (shouldWrite)
                {
                    if (parameter)
                        expected["defaultSpeed"] = .75f;
                    else if (delete)
                        expected.Remove(stateAction ? "selectedSpeed" : "duration");
                    else if (stateAction)
                        expected["selectedSpeed"] = 2f;
                    else
                        expected["duration"] = .75f;
                }
                Assert.IsTrue(JToken.DeepEquals(expected, saved), saved.ToString());
                if (pending == "sibling")
                    expected["siblingSpeed"] = 3.5f;
                Assert.IsTrue(JToken.DeepEquals(expected, live), live.ToString());
            }
            finally
            {
                if (target != null)
                    Object.DestroyImmediate(target);
            }
        }

        private static JObject Send(string action, JObject properties)
        {
            var request = new JObject { ["action"] = action, ["properties"] = properties };
            TestContext.WriteLine("request=" + request.ToString(Formatting.None));
            return JObject.FromObject(ManageAnimation.HandleCommand(request));
        }

        private static JObject Observe(AnimatorController controller)
        {
            var states = controller.layers[0].stateMachine.states.Select(s => s.state).ToArray();
            var editable = states.SingleOrDefault(s => s.name == "Editable");
            var transition = states.Single(s => s.name == "Start").transitions.SingleOrDefault();
            var result = new JObject
            {
                ["siblingSpeed"] = states.Single(s => s.name == "Unrelated").speed,
                ["defaultSpeed"] = controller.parameters.Single(p => p.name == "Speed").defaultFloat,
            };
            if (editable != null)
                result["selectedSpeed"] = editable.speed;
            if (transition != null)
                result["duration"] = transition.duration;
            return result;
        }
    }
}

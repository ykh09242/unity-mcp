using System.IO;
using System.Linq;
using MCPForUnity.Editor.Tools.Animation;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;

namespace MCPForUnityTests.Editor.Tools
{
    public class ControllerFactoryPersistenceTests : NativeAssetSaveFixture
    {
        [TestCase("controller_add_state")]
        [TestCase("controller_add_parameter")]
        public void RawFactoryPendingBaseLayerSurvivesRefusedAddition(string action)
        {
            string path = Folder + "/Target.controller";
            var controller = AnimatorController.CreateAnimatorControllerAtPath(path);
            var machine = controller.layers.Single().stateMachine;
            Assert.AreEqual("Base Layer", controller.layers.Single().name);
            Assert.AreEqual(0, machine.states.Length);
            Assert.AreEqual(0, controller.parameters.Length);
            Assert.IsTrue(EditorUtility.IsDirty(controller));
            Assert.IsTrue(EditorUtility.IsDirty(machine));
            string controllerIdentity = Identity(controller);
            string machineIdentity = Identity(machine);
            Assert.AreNotEqual(controllerIdentity, machineIdentity);
            var originalObjects = AssetDatabase.LoadAllAssetsAtPath(path).Select(Identity).ToArray();
            byte[] before = File.ReadAllBytes(path);
            EditExternalFile();
            var request = new JObject { ["action"] = action, ["controllerPath"] = path };
            if (action == "controller_add_state")
            {
                request["stateName"] = "OwnedState";
                request["layerName"] = "Base Layer";
            }
            else
                request["parameterName"] = "OwnedParameter";
            TestContext.WriteLine("request=" + request.ToString(Newtonsoft.Json.Formatting.None));
            var response = JObject.FromObject(ManageAnimation.HandleCommand(request));
            bool dirtyMain = EditorUtility.IsDirty(controller);
            bool dirtyMachine = EditorUtility.IsDirty(machine);
            bool bytesChanged = !before.SequenceEqual(File.ReadAllBytes(path));
            var liveLayers = controller.layers;
            int stateCount = machine.states.Length;
            int parameterCount = controller.parameters.Length;
            var retainedObjects = AssetDatabase.LoadAllAssetsAtPath(path).Select(Identity).ToArray();
            Assert.AreEqual(controllerIdentity, Identity(controller));
            Assert.AreEqual(machineIdentity, Identity(liveLayers.Single().stateMachine));
            Assert.AreEqual("Base Layer", liveLayers.Single().name);
            AssertExternalFilePreserved();
            string copy = ReadDiskCopy(path);
            var diskController = AssetDatabase.LoadAssetAtPath<AnimatorController>(copy);
            int diskMachines = AssetDatabase.LoadAllAssetsAtPath(copy).OfType<AnimatorStateMachine>().Count();
            string observed =
                $"response={response} fileChanged={bytesChanged} dirtyMain={dirtyMain} dirtyMachine={dirtyMachine} "
                + $"liveStates={stateCount} liveParameters={parameterCount} diskLayers={diskController.layers.Length} diskMachines={diskMachines}";
            TestContext.WriteLine(observed);
            Assert.IsFalse(response.Value<bool>("success"), observed);
            StringAssert.IsMatch("(?i)dirty|unsaved|pending", response.ToString(), observed);
            Assert.IsFalse(bytesChanged, observed);
            Assert.IsTrue(dirtyMain, observed);
            Assert.IsTrue(dirtyMachine, observed);
            CollectionAssert.AreEquivalent(originalObjects, retainedObjects, observed);
            Assert.AreEqual(0, stateCount, observed);
            Assert.AreEqual(0, parameterCount, observed);
            Assert.AreEqual(0, diskController.layers.Length, observed);
            Assert.AreEqual(0, diskController.parameters.Length, observed);
            Assert.AreEqual(0, diskMachines, observed);
        }
    }
}

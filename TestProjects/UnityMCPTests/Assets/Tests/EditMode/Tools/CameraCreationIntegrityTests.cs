using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Tools.Cameras;
using MCPForUnity.Runtime.Helpers;
using MCPForUnityTests.Editor.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace MCPForUnityTests.Editor.Tools
{
    [Parallelizable(ParallelScope.None)]
    public class CameraCreationIntegrityTests
    {
        private readonly PrefabTestSceneFixture sceneFixture = new PrefabTestSceneFixture();
        private Scene originalScene;
        private Scene ownedScene;
        private UnityEngine.Object[] originalSelection;
        private UnityEngine.Object originalActiveSelection;
        private bool captured;
        private object originalHas;
        private object originalCameraType;
        private object originalBrainType;
        private readonly List<GameObject> ownedObjects = new();
        private const BindingFlags CacheFlags = BindingFlags.NonPublic | BindingFlags.Static;

        [OneTimeSetUp]
        public void PrepareRunnerBootstrap() => sceneFixture.PrepareRunnerBootstrap();

        [OneTimeTearDown]
        public void RestoreRunnerBootstrap() => sceneFixture.RestoreRunnerBootstrap();

        [SetUp]
        public void SetUp()
        {
            captured = false;
            ownedObjects.Clear();
            ownedScene = default;
            if (PrefabStageUtility.GetCurrentPrefabStage() != null)
                Assert.Ignore("An unowned Prefab Stage is open.");
            originalScene = SceneManager.GetActiveScene();
            originalSelection = Selection.objects;
            originalActiveSelection = Selection.activeObject;
            originalHas = Cache("_hasCinemachine").GetValue(null);
            originalCameraType = Cache("_cmCameraType").GetValue(null);
            originalBrainType = Cache("_cmBrainType").GetValue(null);
            captured = true;
            ownedScene = sceneFixture.Create("McpCameraCreation_", Guid.NewGuid().ToString("N"));
        }

        [TearDown]
        public void TearDown()
        {
            if (!captured)
                return;
            try
            {
                foreach (GameObject go in ownedObjects)
                {
                    if (go == null)
                        continue;
                    foreach (Component component in go.GetComponents<Component>())
                        if (component != null)
                            Undo.ClearUndo(component);
                    Undo.ClearUndo(go);
                    UnityEngine.Object.DestroyImmediate(go);
                }
                ownedObjects.Clear();
                if (ownedScene.IsValid() && ownedScene.isLoaded)
                {
                    Assert.AreEqual(0, ownedScene.rootCount, "Unexpected objects retained for diagnosis.");
                    sceneFixture.Close();
                }
            }
            finally
            {
                Cache("_hasCinemachine").SetValue(null, originalHas);
                Cache("_cmCameraType").SetValue(null, originalCameraType);
                Cache("_cmBrainType").SetValue(null, originalBrainType);
                if (originalScene.IsValid() && originalScene.isLoaded)
                    SceneManager.SetActiveScene(originalScene);
                Selection.objects = originalSelection;
                Selection.activeObject = originalActiveSelection;
                captured = false;
            }
        }

        [TestCase(42f)]
        [TestCase(60f)]
        [TestCase(75f)]
        public void BasicCreationAppliesLensAndReturnsOwnedSceneInstance(float fov)
        {
            BasicMode();
            var response = Send("create_camera", new JObject { ["name"] = UniqueName(), ["fieldOfView"] = fov });
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            GameObject go = ReturnedObject(response);
            Assert.AreEqual(ownedScene, go.scene);
            Assert.AreEqual(fov, go.GetComponent<Camera>().fieldOfView);
            Assert.IsFalse(response["data"].Value<bool>("cinemachine"));
        }

        [TestCase("follow")]
        [TestCase("lookAt")]
        [TestCase("look_at")]
        public void MissingTargetFailsBeforeCreation(string field)
        {
            string missing = UniqueName();
            var request = new JObject { ["name"] = UniqueName(), [field] = missing };
            var rejected = Send("create_camera", request);
            Assert.IsFalse(rejected.Value<bool>("success"), rejected.ToString());
            StringAssert.Contains(missing, rejected.ToString());
            Assert.IsEmpty(ownedObjects);
            request[field] = JValue.CreateNull();
            var accepted = Send("create_camera", request);
            Assert.IsTrue(accepted.Value<bool>("success"), accepted.ToString());
        }

        [Test]
        public void BasicDefaultsAndNullOptionalTargetsRemainAccepted()
        {
            BasicMode();
            var response = Send("create_camera", new JObject { ["name"] = UniqueName(), ["follow"] = JValue.CreateNull() });
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Camera camera = ReturnedObject(response).GetComponent<Camera>();
            Assert.AreEqual(60f, camera.fieldOfView);
            Assert.AreEqual(.3f, camera.nearClipPlane);
            Assert.AreEqual(1000f, camera.farClipPlane);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void AmbiguousReferenceDoesNotCreateCamera(bool cinemachine)
        {
            if (!cinemachine)
                BasicMode();
            else if (!CameraHelpers.HasCinemachine)
                Assert.Ignore("Cinemachine is not installed.");
            var first = NewObject();
            var second = NewObject();
            second.name = first.name;
            int undo = Undo.GetCurrentGroup();
            var response = Send(
                "create_camera",
                new JObject
                {
                    ["name"] = UniqueName(),
                    ["follow"] = first.name,
                    ["look_at"] = first.GetInstanceIDCompat(),
                }
            );
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("ambiguous", response.ToString());
            Assert.AreEqual(2, ownedScene.rootCount);
            Assert.AreEqual(undo, Undo.GetCurrentGroup());
        }

        [TestCase(false)]
        [TestCase(true)]
        public void MalformedPropertiesRejectBeforeCreatingObject(bool encoded)
        {
            BasicMode();
            LogAssert.Expect(LogType.Error, new Regex("\\[ManageCamera\\] Action 'create_camera' failed:"));
            var response = Send("create_camera", encoded ? new JValue("not-json") : new JArray());
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(0, ownedScene.rootCount);
        }

        [TestCase("name")]
        [TestCase("path")]
        [TestCase("id")]
        public void ExplicitBrainTargetDoesNotAcknowledgeOtherBrain(string selector)
        {
            SyntheticBrainMode();
            GameObject other = NewObject();
            var otherBrain = other.AddComponent<CameraCreationTestBrain>();
            GameObject target = NewObject();
            Camera camera = target.AddComponent<Camera>();
            string reference =
                selector == "id" ? target.GetInstanceIDCompat().ToString()
                : selector == "path" ? "/" + target.name
                : target.name;
            var response = Send(
                "ensure_brain",
                new JObject
                {
                    ["camera"] = reference,
                    ["defaultBlendStyle"] = "Cut",
                    ["defaultBlendDuration"] = 0,
                }
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(target.GetInstanceIDCompat(), response["data"].Value<int>("instanceID"));
            Assert.IsFalse(response["data"].Value<bool>("alreadyExisted"));
            Assert.AreSame(camera, target.GetComponent<Camera>());
            var brain = target.GetComponent<CameraCreationTestBrain>();
            Assert.IsNotNull(brain);
            Assert.AreEqual(0f, brain.DefaultBlend.Time);
            Assert.AreEqual(CameraCreationTestBlendStyle.Cut, brain.DefaultBlend.Style);
            Assert.AreSame(otherBrain, other.GetComponent<CameraCreationTestBrain>());
            Assert.AreEqual(2f, otherBrain.DefaultBlend.Time);
        }

        [Test]
        public void ExplicitMissingCameraRejectsDespiteExistingBrain()
        {
            SyntheticBrainMode();
            var brain = NewObject().AddComponent<CameraCreationTestBrain>();
            var response = Send("ensure_brain", new JObject { ["camera"] = UniqueName() });
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreSame(brain, brain.gameObject.GetComponent<CameraCreationTestBrain>());
            Assert.AreEqual(1, ownedScene.rootCount);
        }

        [Test]
        public void ExistingSelectedBrainRetainsBlendAndComponentIdentity()
        {
            SyntheticBrainMode();
            GameObject target = NewObject();
            target.AddComponent<Camera>();
            var brain = target.AddComponent<CameraCreationTestBrain>();
            var response = Send("ensure_brain", new JObject { ["camera"] = target.GetInstanceIDCompat().ToString(), ["defaultBlendDuration"] = 0 });
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.IsTrue(response["data"].Value<bool>("alreadyExisted"));
            Assert.AreSame(brain, target.GetComponent<CameraCreationTestBrain>());
            Assert.AreEqual(2f, brain.DefaultBlend.Time);
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void OmittedOrNullCameraAddsBrainToMainCameraAndOnlyOnce(bool explicitNull, bool installedCinemachine)
        {
            if (installedCinemachine)
                UseInstalledCinemachine();
            else
                SyntheticBrainMode();
            if (Camera.main != null)
                Assert.Ignore("An unowned MainCamera is present.");
            var main = NewObject();
            main.tag = "MainCamera";
            var mainCamera = main.AddComponent<Camera>();
            var minimap = NewObject();
            minimap.AddComponent<Camera>().enabled = false;
            var brainType = CameraHelpers.CinemachineBrainType;
            var minimapBrain = minimap.AddComponent(brainType);
            Assert.AreSame(mainCamera, Camera.main);

            JObject props = explicitNull ? new JObject { ["camera"] = JValue.CreateNull() } : new JObject();
            var first = Send("ensure_brain", props);
            Assert.IsTrue(first.Value<bool>("success"), first.ToString());
            Assert.AreEqual(main.GetInstanceIDCompat(), first["data"].Value<int>("instanceID"));
            Assert.IsFalse(first["data"].Value<bool>("alreadyExisted"));
            var mainBrain = main.GetComponent(brainType);
            Assert.IsNotNull(mainBrain);

            var second = Send("ensure_brain", props);
            Assert.IsTrue(second.Value<bool>("success"), second.ToString());
            Assert.AreEqual(main.GetInstanceIDCompat(), second["data"].Value<int>("instanceID"));
            Assert.IsTrue(second["data"].Value<bool>("alreadyExisted"));
            Assert.AreSame(mainBrain, main.GetComponent(brainType));
            Assert.AreSame(minimapBrain, minimap.GetComponent(brainType));

            Undo.PerformUndo();
            Assert.IsNull(main.GetComponent(brainType));
            Assert.AreSame(minimapBrain, minimap.GetComponent(brainType));
            Undo.PerformRedo();
            Assert.IsNotNull(main.GetComponent(brainType));
        }

        [TestCase(true, "defaultBlendDuration")]
        [TestCase(true, "default_blend_duration")]
        [TestCase(false, "defaultBlendDuration")]
        [TestCase(false, "default_blend_duration")]
        public void ExistingBrainIgnoresMalformedOptionalBlendDuration(bool explicitCamera, string durationKey)
        {
            SyntheticBrainMode();
            Assert.IsNull(UnityFindObjectsCompat.FindAny(typeof(CameraCreationTestBrain)), "Unowned test Brain exists.");
            if (!explicitCamera && Camera.main != null)
                Assert.Ignore("An unowned MainCamera is present.");
            GameObject target = NewObject();
            if (!explicitCamera)
                target.tag = "MainCamera";
            target.AddComponent<Camera>();
            var brain = target.AddComponent<CameraCreationTestBrain>();
            int dirtyCount = EditorUtility.GetDirtyCount(target);
            var properties = new JObject { [durationKey] = new JObject() };
            if (explicitCamera)
                properties["camera"] = target.GetInstanceIDCompat().ToString();
            JObject response = Send("ensure_brain", properties);
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.IsTrue(response["data"].Value<bool>("alreadyExisted"));
            Assert.AreSame(brain, target.GetComponent<CameraCreationTestBrain>());
            Assert.AreEqual(2f, brain.DefaultBlend.Time);
            Assert.AreEqual(CameraCreationTestBlendStyle.EaseInOut, brain.DefaultBlend.Style);
            Assert.AreEqual(dirtyCount, EditorUtility.GetDirtyCount(target));
        }

        [TestCase("defaultBlendDuration", false)]
        [TestCase("defaultBlendDuration", true)]
        [TestCase("default_blend_duration", false)]
        [TestCase("default_blend_duration", true)]
        public void NewBrainKeepsNativeBlendDefaultsForOmittedOrNullDuration(string durationKey, bool explicitNull)
        {
            SyntheticBrainMode();
            GameObject target = NewObject();
            Camera camera = target.AddComponent<Camera>();
            var properties = new JObject { ["camera"] = target.GetInstanceIDCompat().ToString() };
            if (explicitNull)
                properties[durationKey] = JValue.CreateNull();
            JObject response = Send("ensure_brain", properties);
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.IsFalse(response["data"].Value<bool>("alreadyExisted"));
            Assert.AreSame(camera, target.GetComponent<Camera>());
            var brain = target.GetComponent<CameraCreationTestBrain>();
            Assert.IsNotNull(brain);
            Assert.AreEqual(2f, brain.DefaultBlend.Time);
            Assert.AreEqual(CameraCreationTestBlendStyle.EaseInOut, brain.DefaultBlend.Style);
        }

        [TestCase("defaultBlendDuration")]
        [TestCase("default_blend_duration")]
        public void NewBrainAcceptsNumericDurationStringsAndCaseInsensitiveStyle(string durationKey)
        {
            SyntheticBrainMode();
            GameObject target = NewObject();
            target.AddComponent<Camera>();
            JObject response = Send(
                "ensure_brain",
                new JObject
                {
                    ["camera"] = target.GetInstanceIDCompat().ToString(),
                    [durationKey] = "0.5",
                    ["default_blend_style"] = "cUt",
                }
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            var brain = target.GetComponent<CameraCreationTestBrain>();
            Assert.IsNotNull(brain);
            Assert.AreEqual(.5f, brain.DefaultBlend.Time);
            Assert.AreEqual(CameraCreationTestBlendStyle.Cut, brain.DefaultBlend.Style);
        }

        [TestCase("fieldOfView")]
        [TestCase("nearClipPlane")]
        [TestCase("farClipPlane")]
        public void MalformedLensRejectsBeforeUnsupportedOwnedCameraLayout(string field)
        {
            UseInstalledCinemachine();
            Cache("_cmCameraType").SetValue(null, typeof(CameraCreationTestCamera));
            LogAssert.Expect(LogType.Error, new Regex("\\[ManageCamera\\] Action 'create_camera' failed:"));
            JObject response = Send(
                "create_camera",
                new JObject
                {
                    ["name"] = UniqueName(),
                    ["preset"] = "static",
                    [field] = "bad",
                }
            );
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("Invalid parameter", response.Value<string>("error"));
            StringAssert.Contains(field, response.Value<string>("error"));
            Assert.AreEqual(0, ownedScene.rootCount);
        }

        [TestCase("omitted")]
        [TestCase("null")]
        [TestCase("partial")]
        public void InstalledCinemachineUnspecifiedLensFieldsKeepNativeDefaults(string mode)
        {
            UseInstalledCinemachine();
            Component nativeCamera = NewObject().AddComponent(CameraHelpers.CinemachineCameraType);
            using var nativeSerialized = new SerializedObject(nativeCamera);
            var nativeLens = nativeSerialized.FindProperty("Lens") ?? nativeSerialized.FindProperty("m_Lens");
            Assert.IsNotNull(nativeLens, "Installed Cinemachine Lens layout precondition.");
            float nativeFov = nativeLens.FindPropertyRelative("FieldOfView").floatValue;
            float nativeNear = nativeLens.FindPropertyRelative("NearClipPlane").floatValue;
            float nativeFar = nativeLens.FindPropertyRelative("FarClipPlane").floatValue;
            var properties = new JObject { ["name"] = UniqueName(), ["preset"] = "static" };
            if (mode == "null")
            {
                properties["fieldOfView"] = JValue.CreateNull();
                properties["nearClipPlane"] = JValue.CreateNull();
                properties["farClipPlane"] = JValue.CreateNull();
            }
            else if (mode == "partial")
                properties["fieldOfView"] = "42.5";
            JObject response = Send("create_camera", properties);
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            using var createdSerialized = new SerializedObject(ReturnedObject(response).GetComponent(CameraHelpers.CinemachineCameraType));
            var createdLens = createdSerialized.FindProperty("Lens") ?? createdSerialized.FindProperty("m_Lens");
            Assert.IsNotNull(createdLens);
            Assert.AreEqual(mode == "partial" ? 42.5f : nativeFov, createdLens.FindPropertyRelative("FieldOfView").floatValue);
            Assert.AreEqual(nativeNear, createdLens.FindPropertyRelative("NearClipPlane").floatValue);
            Assert.AreEqual(nativeFar, createdLens.FindPropertyRelative("FarClipPlane").floatValue);
        }

        [Test]
        public void InstalledCinemachineCreationAppliesExplicitFieldOfView()
        {
            UseInstalledCinemachine();
            var response = Send(
                "create_camera",
                new JObject
                {
                    ["name"] = UniqueName(),
                    ["preset"] = "static",
                    ["priority"] = 0,
                    ["fieldOfView"] = 42,
                }
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            GameObject go = ReturnedObject(response);
            using var serialized = new SerializedObject(go.GetComponent(CameraHelpers.CinemachineCameraType));
            var lens = serialized.FindProperty("Lens") ?? serialized.FindProperty("m_Lens");
            Assert.IsNotNull(lens, "Installed Cinemachine Lens layout precondition.");
            Assert.AreEqual(42f, lens.FindPropertyRelative("FieldOfView").floatValue);
            var legacyPriority = serialized.FindProperty("m_Priority");
            if (legacyPriority != null && legacyPriority.propertyType == SerializedPropertyType.Integer)
                Assert.AreEqual(0, legacyPriority.intValue);
            else
            {
                var priority = serialized.FindProperty("Priority");
                Assert.IsTrue(priority.FindPropertyRelative("Enabled").boolValue);
                Assert.AreEqual(0, priority.FindPropertyRelative("m_Value").intValue);
            }
        }

        [TestCase("follow", "CinemachineFollow", "CinemachineRotationComposer")]
        [TestCase("third_person", "CinemachineThirdPersonFollow", "CinemachineRotationComposer")]
        [TestCase("freelook", "CinemachineOrbitalFollow", "CinemachineRotationComposer")]
        [TestCase("dolly", "CinemachineSplineDolly", "CinemachineRotationComposer")]
        [TestCase("static", null, "CinemachineHardLookAt")]
        [TestCase("top_down", "CinemachineFollow", null)]
        [TestCase("side_scroller", "CinemachinePositionComposer", null)]
        public void PresetUsesInstalledPipelineAndReportsActualComponents(string preset, string bodyName, string aimName)
        {
            UseInstalledCinemachine();
            var body = bodyName == null ? null : CameraHelpers.ResolveProviderType(bodyName);
            var aim = aimName == null ? null : CameraHelpers.ResolveProviderType(aimName);
            var response = Send(
                "create_camera",
                new JObject
                {
                    ["name"] = UniqueName(),
                    ["preset"] = preset,
                    ["priority"] = -4,
                }
            );
            if ((bodyName != null && body == null) || (aimName != null && aim == null))
            {
                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                Assert.AreEqual(0, ownedScene.rootCount);
                return;
            }
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            var camera = ReturnedObject(response).GetComponent(CameraHelpers.CinemachineCameraType);
            Assert.AreEqual(body?.Name, response["data"].Value<string>("body"));
            Assert.AreEqual(aim?.Name, response["data"].Value<string>("aim"));
            // Inspect the provider's runtime pipeline, independent of the tool's lookup.
            var stage = camera.GetType().Assembly.GetType(camera.GetType().Namespace + ".CinemachineCore+Stage");
            var get = camera.GetType().GetMethod("GetCinemachineComponent", new[] { stage });
            Assert.AreEqual(body, get.Invoke(camera, new[] { Enum.Parse(stage, "Body") })?.GetType());
            Assert.AreEqual(aim, get.Invoke(camera, new[] { Enum.Parse(stage, "Aim") })?.GetType());
            var list = Send("list_cameras", new JObject());
            var row = ((JArray)list["data"]["cinemachineCameras"]).FirstOrDefault(c => c.Value<int>("instanceID") == camera.gameObject.GetInstanceIDCompat());
            Assert.IsNotNull(row, list.ToString());
            Assert.AreEqual(-4, row.Value<int>("priority"));
            var ping = Send("ping", new JObject());
            Assert.AreEqual(UnityEditor.PackageManager.PackageInfo.FindForAssembly(camera.GetType().Assembly).version, ping["data"].Value<string>("version"));
        }

        [Test]
        public void UnsupportedOwnedCameraLayoutFailureRemovesOnlyNewObject()
        {
            UseInstalledCinemachine();
            Cache("_cmCameraType").SetValue(null, typeof(CameraCreationTestCamera));
            GameObject existing = NewObject();
            var response = Send(
                "create_camera",
                new JObject
                {
                    ["name"] = UniqueName(),
                    ["preset"] = "static",
                    ["fieldOfView"] = 42,
                }
            );
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("Priority", response.Value<string>("error"));
            Assert.AreEqual(1, ownedScene.rootCount, "Failed operation retained its newly allocated object.");
            Assert.AreSame(existing, ownedScene.GetRootGameObjects()[0]);
        }

        [Test]
        public void ExistingLegacyCameraUsesItsOwnPipelineAndAcceptsPublicNoiseGains()
        {
            UseInstalledCinemachine();
            var legacy = CameraHelpers.LegacyCameraType;
            if (legacy == null)
                Assert.Ignore("The installed package omits legacy virtual cameras.");
            var go = NewObject();
            var camera = go.AddComponent(legacy);
            var request = new JObject { ["target"] = go.GetInstanceIDCompat(), ["searchMethod"] = "by_id" };
            JObject Configure(string action, JObject properties)
            {
                request["action"] = action;
                request["properties"] = properties;
                return JObject.FromObject(ManageCamera.HandleCommand(request));
            }
            var aim = Configure("set_aim", new JObject { ["aimType"] = "CinemachineRotationComposer" });
            Assert.IsTrue(aim.Value<bool>("success"), aim.ToString());
            var noise = Configure("set_noise", new JObject { ["amplitudeGain"] = 2.5f, ["frequencyGain"] = 3 });
            Assert.IsTrue(noise.Value<bool>("success"), noise.ToString());
            var owner = (Transform)legacy.GetMethod("GetComponentOwner").Invoke(camera, null);
            Assert.AreSame(go.transform, owner.parent);
            Assert.IsNotNull(owner.GetComponent(CameraHelpers.ResolveProviderType("CinemachineComposer")));
            var perlin = owner.GetComponent(CameraHelpers.ResolveProviderType("CinemachineBasicMultiChannelPerlin"));
            using var serialized = new SerializedObject(perlin);
            Assert.AreEqual(2.5f, (serialized.FindProperty("AmplitudeGain") ?? serialized.FindProperty("m_AmplitudeGain")).floatValue);
            Assert.AreEqual(3f, (serialized.FindProperty("FrequencyGain") ?? serialized.FindProperty("m_FrequencyGain")).floatValue);
            var list = Send("list_cameras", new JObject());
            Assert.AreEqual(1, ((JArray)list["data"]["cinemachineCameras"]).Count(c => c.Value<int>("instanceID") == go.GetInstanceIDCompat()));
        }

        private JObject Send(string action, JToken properties)
        {
            try
            {
                return JObject.FromObject(ManageCamera.HandleCommand(new JObject { ["action"] = action, ["properties"] = properties }));
            }
            finally
            {
                // Only roots created in this fixture's empty owned scene belong to its cleanup.
                foreach (GameObject root in ownedScene.GetRootGameObjects())
                    if (!ownedObjects.Contains(root))
                        ownedObjects.Add(root);
            }
        }

        private GameObject ReturnedObject(JObject response)
        {
            int id = response["data"].Value<int>("instanceID");
            foreach (GameObject go in ownedObjects)
                if (go.GetInstanceIDCompat() == id)
                    return go;
            Assert.Fail("Returned ID must identify the fixture-owned scene instance.");
            return null;
        }

        private GameObject NewObject()
        {
            var go = new GameObject(UniqueName());
            Assert.AreEqual(ownedScene, go.scene);
            ownedObjects.Add(go);
            return go;
        }

        private static string UniqueName() => "McpCameraCreation_" + Guid.NewGuid().ToString("N");

        private static FieldInfo Cache(string name) => typeof(CameraHelpers).GetField(name, CacheFlags);

        [Test]
        public void TwoBrainsRequireAnExplicitOwner()
        {
            SyntheticBrainMode();
            var first = NewObject().AddComponent<CameraCreationTestBrain>();
            var second = NewObject().AddComponent<CameraCreationTestBrain>();
            var props = new JObject { ["duration"] = .5f };
            var rejected = Send("set_blend", props);
            Assert.IsFalse(rejected.Value<bool>("success"), rejected.ToString());
            StringAssert.Contains(first.gameObject.GetInstanceIDCompat().ToString(), rejected.ToString());
            props["brain"] = second.gameObject.GetInstanceIDCompat();
            var response = Send("set_blend", props);
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(2, first.DefaultBlend.Time);
            Assert.AreEqual(.5f, second.DefaultBlend.Time);
        }

        private static void BasicMode() => Cache("_hasCinemachine").SetValue(null, false);

        private static void SyntheticBrainMode()
        {
            Cache("_hasCinemachine").SetValue(null, true);
            Cache("_cmCameraType").SetValue(null, typeof(CameraCreationTestCamera));
            Cache("_cmBrainType").SetValue(null, typeof(CameraCreationTestBrain));
        }

        private static void UseInstalledCinemachine()
        {
            if (!CameraHelpers.HasCinemachine || CameraHelpers.ResolveProviderType("CinemachineHardLookAt") == null)
                Assert.Ignore("Real Cinemachine camera/brain/static preset is unavailable.");
        }
    }

    public enum CameraCreationTestBlendStyle
    {
        Cut,
        EaseInOut,
    }

    [Serializable]
    public struct CameraCreationTestBlend
    {
        public CameraCreationTestBlendStyle Style;
        public float Time;
    }

    public class CameraCreationTestBrain : MonoBehaviour
    {
        public CameraCreationTestBlend DefaultBlend = new() { Style = CameraCreationTestBlendStyle.EaseInOut, Time = 2 };
    }

    public class CameraCreationTestCamera : MonoBehaviour
    {
        public int Priority;
    }
}

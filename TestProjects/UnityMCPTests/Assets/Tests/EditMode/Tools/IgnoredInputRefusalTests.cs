using MCPForUnity.Editor.Tools;
using MCPForUnity.Editor.Tools.Cameras;
using MCPForUnity.Editor.Tools.GameObjects;
using MCPForUnity.Editor.Tools.Physics;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace MCPForUnityTests.Editor.Tools
{
    /// <summary>
    /// Batch members and raw calls reach the Editor handlers without the server adapters' checks,
    /// so each handler refuses inputs its action would ignore before changing anything.
    /// </summary>
    public class IgnoredInputRefusalTests
    {
        private GameObject _subject;

        [Test]
        public void UnusedOptionsAreRefusedBeforeEditorActions()
        {
            Refused(ExecuteCode.HandleCommand(new JObject { ["action"] = "clear_history", ["index"] = 0 }), "index");
            Refused(ManageEditor.HandleCommand(new JObject { ["action"] = "stop", ["wait_until"] = "first_frame" }), "wait_until");
            Refused(
                MCPForUnity.Editor.Tools.Input.ManageInput.HandleCommand(
                    new JObject
                    {
                        ["action"] = "wheel",
                        ["delta"] = new JArray(0, 1),
                        ["frames"] = 1,
                    }
                ),
                "frames"
            );
            var body = _subject.GetComponent<Rigidbody>();
            float mass = body.mass;
            Refused(
                ManageComponents.HandleCommand(
                    new JObject
                    {
                        ["action"] = "set_property",
                        ["componentType"] = "Rigidbody",
                        ["target"] = Target,
                        ["searchMethod"] = "by_id",
                        ["value"] = JValue.CreateNull(),
                        ["properties"] = new JObject { ["mass"] = mass + 1 },
                    }
                ),
                "value"
            );
            Assert.AreEqual(mass, body.mass);
        }

        [SetUp]
        public void SetUp()
        {
            _subject = new GameObject("IgnoredInputSubject");
            _subject.AddComponent<Rigidbody>();
        }

        [TearDown]
        public void TearDown()
        {
            if (_subject != null)
                Object.DestroyImmediate(_subject);
        }

        private static JObject Refused(object response, string key)
        {
            var result = JObject.FromObject(response);
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains(key, result.Value<string>("error"), result.ToString());
            return result;
        }

        private string Target => _subject.GetInstanceIDCompat().ToString();

        [TestCase("asset", "{action:'delete',search_pattern:'filter'}", "search_pattern")]
        [TestCase("asset", "{action:'delete',filterType:'Material'}", "filter_type")]
        [TestCase("ui", "{action:'delete',element_name:'row'}", "element_name")]
        [TestCase("ui", "{action:'delete',stylesheet:'ignored.uss'}", "stylesheet")]
        [TestCase("scene", "{action:'create',additive:false}", "additive")]
        [TestCase("scene", "{action:'load',name:'UnknownScene',buildIndex:1}", "buildIndex")]
        [TestCase("build", "{action:'profiles',activate:true}", "activate")]
        [TestCase("build", "{action:'platform',scripting_backend:'mono'}", "scripting_backend")]
        [TestCase("build", "{action:'platform',development:false}", "development")]
        [TestCase("simulation", "{action:'delete',profile_revision:'stale'}", "profile_revision")]
        [TestCase("simulation", "{action:'restore',name:'other'}", "name")]
        [TestCase("navigation", "{action:'add',agent_type_id:0}", "agent_type_id")]
        [TestCase("navigation", "{action:'configure',area_mask:1}", "area_mask")]
        [TestCase("navigation", "{action:'bake',agent_type_id:1}", "agent_type_id")]
        [TestCase("timeline", "{action:'bind',track_id:'1',properties:{track_id:'2'}}", "track_id")]
        [TestCase("timeline", "{action:'add_clip',track_id:'1',properties:{track_id:'2'}}", "track_id")]
        [TestCase("texture", "{action:'modify',set_pixels:{w:4,h:4,color:[0,0,0]}}", "setPixels")]
        [TestCase("texture", "{action:'create',pattern:'wrong'}", "pattern")]
        [TestCase("texture", "{action:'apply_gradient',gradient_type:'wrong'}", "gradientType")]
        public void IgnoredOrUnknownFieldsAreRejectedBeforeTargetLookup(string handler, string json, string key)
        {
            var request = JObject.Parse(json);
            object response = handler switch
            {
                "asset" => ManageAsset.HandleCommand(request),
                "ui" => ManageUI.HandleCommand(request),
                "scene" => ManageScene.HandleCommand(request),
                "build" => ManageBuild.HandleCommand(request),
                "simulation" => MCPForUnity.Editor.Tools.SimulationProfiles.ManageSimulationProfiles.HandleCommand(request),
                "navigation" => MCPForUnity.Editor.Tools.Navigation.ManageNavigation.HandleCommand(request),
                "timeline" => MCPForUnity.Editor.Tools.TimelineTools.ManageTimeline.HandleCommand(request),
                "texture" => ManageTexture.HandleCommand(request),
                _ => throw new System.ArgumentException(handler),
            };
            Refused(response, key);
        }

        [TestCase("{}")]
        [TestCase("[]")]
        [TestCase("null")]
        public void NavigationRefusesMalformedActionBeforePackageLookup(string value)
        {
            var request = new JObject { ["action"] = JToken.Parse(value) };
            Refused(MCPForUnity.Editor.Tools.Navigation.ManageNavigation.HandleCommand(request), "action");
            request["action"] = "capabilities";
            var response = JObject.FromObject(MCPForUnity.Editor.Tools.Navigation.ManageNavigation.HandleCommand(request));
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
        }

        [Test]
        public void PackageNumbersOutsideInt64AreRefusedAsParameterErrors()
        {
            var huge = JToken.Parse("999999999999999999999999999999999999999999999999");
            Assert.Throws<System.ArgumentException>(() => MCPForUnity.Editor.Tools.TimelineTools.TimelineAccess.Number(huge, "start", 0, 86400));
            Assert.AreEqual(0.5d, MCPForUnity.Editor.Tools.TimelineTools.TimelineAccess.Number(new JValue(0.5d), "start", 0, 86400));
#if MCP_FOR_UNITY_AI_MODULE
            Assert.Throws<System.ArgumentException>(() => MCPForUnity.Editor.Tools.Navigation.NavigationAccess.Number(huge, "max_distance"));
            Assert.AreEqual(1f, MCPForUnity.Editor.Tools.Navigation.NavigationAccess.Number(new JValue(1), "max_distance"));
#endif
        }

        [TestCase("save_as_prefab")]
        [TestCase("prefabPath")]
        public void ModifyWithCreationFieldPreservesSubject(string key)
        {
            var request = new JObject
            {
                ["action"] = "modify",
                ["target"] = Target,
                ["searchMethod"] = "by_id",
                ["position"] = new JArray(1, 2, 3),
                [key] = key == "prefabPath" ? new JValue("Assets/Unused.prefab") : new JValue(true),
            };
            Refused(ManageGameObject.HandleCommand(request), key == "prefabPath" ? "prefab_path" : key);
            Assert.AreEqual(Vector3.zero, _subject.transform.position);
        }

        [Test]
        public void ComponentAddWithPropertyValue_AddsNothing()
        {
            Refused(
                ManageComponents.HandleCommand(
                    new JObject
                    {
                        ["action"] = "add",
                        ["target"] = Target,
                        ["searchMethod"] = "by_id",
                        ["componentType"] = "BoxCollider",
                        ["property"] = "isTrigger",
                        ["value"] = true,
                    }
                ),
                "property"
            );
            Assert.IsNull(_subject.GetComponent<BoxCollider>());
        }

        [Test]
        public void ComponentRemoveWithProperties_KeepsComponent()
        {
            Refused(
                ManageComponents.HandleCommand(
                    new JObject
                    {
                        ["action"] = "remove",
                        ["target"] = Target,
                        ["searchMethod"] = "by_id",
                        ["componentType"] = "Rigidbody",
                        ["properties"] = new JObject { ["mass"] = 2 },
                    }
                ),
                "properties"
            );
            Assert.IsNotNull(_subject.GetComponent<Rigidbody>());
        }

        [Test]
        public void DuplicateWithModifyFields_CreatesNoCopy()
        {
            int before = _subject.scene.rootCount;
            Refused(
                ManageGameObject.HandleCommand(
                    new JObject
                    {
                        ["action"] = "duplicate",
                        ["target"] = Target,
                        ["searchMethod"] = "by_id",
                        ["rotation"] = new JArray(0, 90, 0),
                        ["sibling_index"] = 0,
                    }
                ),
                "rotation"
            );
            Assert.AreEqual(before, _subject.scene.rootCount);
        }

        [Test]
        public void ModifyWithOffset_LeavesPosition()
        {
            Refused(
                ManageGameObject.HandleCommand(
                    new JObject
                    {
                        ["action"] = "modify",
                        ["target"] = Target,
                        ["searchMethod"] = "by_id",
                        ["offset"] = new JArray(1, 0, 0),
                    }
                ),
                "offset"
            );
            Assert.AreEqual(Vector3.zero, _subject.transform.position);
        }

        [Test]
        public void RendererColorWithProperty_IsRefused()
        {
            Refused(
                ManageMaterial.HandleCommand(
                    new JObject
                    {
                        ["action"] = "set_renderer_color",
                        ["target"] = Target,
                        ["color"] = new JArray(1, 0, 0, 1),
                        ["property"] = "_EmissionColor",
                    }
                ),
                "property"
            );
        }

        [Test]
        public void HierarchyWithSceneSelector_IsRefused()
        {
            Refused(ManageScene.HandleCommand(new JObject { ["action"] = "get_hierarchy", ["scene_name"] = "Other" }), "sceneName");
        }

        [TestCase("camera", "Main")]
        [TestCase("fileName", "unused.png")]
        [TestCase("filename", "unused.png")]
        [TestCase("supersize", 2)]
        [TestCase("superSize", 2)]
        public void SurroundSceneCaptureRefusesIgnoredInput(string key, object value)
        {
            Refused(
                ManageScene.HandleCommand(
                    new JObject
                    {
                        ["action"] = "screenshot",
                        ["batch"] = "surround",
                        [key] = JToken.FromObject(value),
                    }
                ),
                key
            );
        }

        [TestCase(false)]
        [TestCase(true)]
        public void AddIndexPresence(bool withIndex)
        {
            var go = new GameObject("DecemberAdd");
            try
            {
                var pr = new JObject
                {
                    ["action"] = "add",
                    ["target"] = go.GetInstanceIDCompat().ToString(),
                    ["searchMethod"] = "by_id",
                    ["componentType"] = "BoxCollider",
                };
                if (withIndex)
                    pr["component_index"] = 0;
                var result = JObject.FromObject(ManageComponents.HandleCommand(pr));
                Assert.IsTrue(
                    result.Value<bool>("success") == !withIndex && go.GetComponents<BoxCollider>().Length == (withIndex ? 0 : 1),
                    "success=" + result.Value<bool>("success") + ",count=" + go.GetComponents<BoxCollider>().Length
                );
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RenameByName(bool explicitNull)
        {
            var go = new GameObject("Before" + System.Guid.NewGuid().ToString("N"));
            try
            {
                var after = "After" + System.Guid.NewGuid().ToString("N");
                var pr = new JObject
                {
                    ["action"] = "modify",
                    ["name"] = go.name,
                    ["new_name"] = after,
                };
                if (explicitNull)
                    pr["target"] = JValue.CreateNull();
                var result = JObject.FromObject(MCPForUnity.Editor.Tools.GameObjects.ManageGameObject.HandleCommand(pr));
                Assert.IsTrue(
                    result.Value<bool>("success") && go.name == after,
                    "success=" + result.Value<bool>("success") + ",changed=" + (go.name == after) + ",error=" + result["error"]
                );
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [TestCase("{batch:'orbit'}", "batch")]
        [TestCase("{includeImage:false}", "includeImage")]
        [TestCase("{camera:'Main'}", "camera")]
        [TestCase("{captureSource:'scene_view'}", "captureSource")]
        [TestCase("{target:'Main'}", "target")]
        public void MultiviewIgnoredInputs_AreRefusedBeforeCapture(string input, string key)
        {
            var parameters = JObject.Parse(input);
            parameters["action"] = "screenshot_multiview";
            Refused(ManageCamera.HandleCommand(parameters), key);
        }

        [TestCase("filename")]
        [TestCase("fileName")]
        [TestCase("file_name")]
        [TestCase("screenshotFileName")]
        [TestCase("screenshot_file_name")]
        [TestCase("supersize")]
        [TestCase("superSize")]
        [TestCase("super_size")]
        [TestCase("screenshotSuperSize")]
        [TestCase("screenshot_super_size")]
        [TestCase("include_image")]
        [TestCase("timeout_seconds")]
        public void CameraPingRefusesLiteralScreenshotAliases(string key)
        {
            Refused(ManageCamera.HandleCommand(new JObject { ["action"] = "ping", [key] = "unused" }), key);
        }

        [Test]
        public void ScreenshotOrbitFieldsWithoutOrbitBatch_AreRefused()
        {
            Refused(ManageCamera.HandleCommand(new JObject { ["action"] = "screenshot", ["orbitAngles"] = 4 }), "orbitAngles");
        }

        [TestCase("{action:'create',noiseScale:0.2}", "noiseScale")]
        [TestCase("{action:'modify',fillColor:[0,0,0,255]}", "fillColor")]
        [TestCase("{action:'delete',width:8}", "width")]
        [TestCase("{action:'apply_noise',importSettings:{isReadable:false}}", "importSettings")]
        [TestCase("{action:'set_import_settings',octaves:2}", "octaves")]
        public void TextureIgnoredInputs_AreRefusedBeforeWriting(string input, string key)
        {
            var parameters = JObject.Parse(input);
            parameters["path"] = "Assets/IgnoredInputSubject.png";
            Refused(ManageTexture.HandleCommand(parameters), key);
            Assert.IsFalse(System.IO.File.Exists(System.IO.Path.Combine(Application.dataPath, "IgnoredInputSubject.png")));
        }

        [TestCase("{filter_date_after:'2026-12-23'}", "filter_date_after")]
        [TestCase("{filterDateAfter:'2026-12-23'}", "filter_date_after")]
        [TestCase("{filter_date_after:null,filterDateAfter:'2026-12-23'}", "filter_date_after")]
        [TestCase("{filterDateAfter:'2026-12-23',filter_date_after:null}", "filter_date_after")]
        [TestCase("{filterDateAfter:null,filter_date_after:'2026-12-23'}", "filter_date_after")]
        [TestCase("{search_pattern:null,searchPattern:'*.mat'}", "search_pattern")]
        [TestCase("{filter_type:null,filterType:'Material'}", "filter_type")]
        [TestCase("{asset_type:null,assetType:'Material'}", "asset_type")]
        public void AssetDeleteWithSearchFilterPreservesImportedFile(string filters, string key)
        {
            string path = $"Assets/FilteredDelete_{System.Guid.NewGuid():N}.txt";
            using (var file = System.IO.File.Open(path, System.IO.FileMode.CreateNew))
                file.WriteByte(42);
            try
            {
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
                string guid = AssetDatabase.AssetPathToGUID(path);
                Assert.IsNotEmpty(guid);
                var request = JObject.Parse(filters);
                request["action"] = "delete";
                request["path"] = path;
                Refused(ManageAsset.HandleCommand(request), key);
                CollectionAssert.AreEqual(new byte[] { 42 }, System.IO.File.ReadAllBytes(path));
                Assert.AreEqual(path, AssetDatabase.GUIDToAssetPath(guid));
            }
            finally
            {
                AssetDatabase.DeleteAsset(path);
            }
        }

        [Test]
        public void AssetSearchWithConflictingAlias_IsRefused()
        {
            Refused(
                ManageAsset.HandleCommand(
                    new JObject
                    {
                        ["action"] = "search",
                        ["path"] = "Assets",
                        ["assetType"] = "Material",
                        ["filterType"] = "Prefab",
                    }
                ),
                "assetType"
            );
        }

        [TestCase("{force:[0,1,0],explosion_radius:2}", "explosion_radius")]
        [TestCase("{torque:[0,1,0],position:[0,0,0]}", "position")]
        [TestCase("{force_type:'explosion',explosion_force:5,explosion_radius:2,explosion_position:[0,0,0],force:[0,1,0]}", "force")]
        [TestCase("{force:[0,1,0],componentIndex:1}", "componentIndex")]
        public void ApplyForceIgnoredInputs_QueueNoForce(string input, string key)
        {
            var parameters = JObject.Parse(input);
            parameters["action"] = "apply_force";
            parameters["target"] = Target;
            Refused(ManagePhysics.HandleCommand(parameters), key);
#if UNITY_2022_2_OR_NEWER
            Assert.AreEqual(Vector3.zero, _subject.GetComponent<Rigidbody>().GetAccumulatedForce());
#endif
        }
    }
}

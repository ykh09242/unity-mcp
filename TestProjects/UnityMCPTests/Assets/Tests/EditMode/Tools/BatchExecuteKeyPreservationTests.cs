using System.IO;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Editor.Tools.GameObjects;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using TestNamespace;
using UnityEditor;
using UnityEngine;
using UnityEngine.Events;

namespace MCPForUnityTests.Editor.Tools
{
    /// <summary>
    /// Verifies handler-owned parameter contracts, legacy aliases and nested value keys.
    /// </summary>
    public class BatchExecuteKeyPreservationTests
    {
        [TestCase(0)]
        [TestCase(99)]
        [TestCase(-1)]
        public async System.Threading.Tasks.Task ConflictingVfxComponentPreventsEarlierWrites(int index)
        {
            CommandRegistry.Initialize();
            var go = new GameObject("Audit8Fire");
            var first = new GameObject("FirstAudit8");
            var disc = MCPServiceLocator.ToolDiscovery;
            var enabled = disc.IsToolEnabled("manage_vfx");
            disc.SetToolEnabled("manage_vfx", true);
            try
            {
                var ps = go.AddComponent<ParticleSystem>();
                ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                var vfx = new JObject
                {
                    ["tool"] = "manage_vfx",
                    ["params"] = new JObject
                    {
                        ["action"] = "particle_set_main",
                        ["target"] = go.name,
                        ["componentIndex"] = 0,
                        ["properties"] = new JObject { ["componentIndex"] = index },
                        ["duration"] = 4,
                    },
                };
                if (index == -1)
                {
                    ((JObject)vfx["params"]).Remove("properties");
                    ((JObject)vfx["params"]).Remove("componentIndex");
                }
                var begin = new JObject
                {
                    ["tool"] = "manage_gameobject",
                    ["params"] = new JObject
                    {
                        ["action"] = "modify",
                        ["target"] = first.name,
                        ["position"] = new JArray(5, 0, 0),
                    },
                };
                var result = JObject.FromObject(await BatchExecute.HandleCommand(new JObject { ["commands"] = new JArray(begin, vfx) }));
                Assert.AreEqual(index != 99, result.Value<bool>("success"));
                Assert.AreEqual(index == 99 ? 5f : 4f, ps.main.duration);
                Assert.AreEqual(index == 99 ? 0 : 5, first.transform.position.x);
            }
            finally
            {
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(first);
                disc.SetToolEnabled("manage_vfx", enabled);
            }
        }

        [Test]
        public void ConflictingAudioLookupDoesNotPickAnObject()
        {
            var b = new GameObject("OtherAudio8");
            var a = new GameObject(b.GetInstanceIDCompat().ToString());
            try
            {
                b.AddComponent<AudioSource>();
                a.AddComponent<AudioSource>();
                var req = new JObject { ["action"] = "diagnose", ["target"] = a.name };

                foreach (var t in new[] { 1, 2, 3 })
                {
                    req.Remove("search_method");
                    req.Remove("searchMethod");
                    if (t != 1)
                        req["search_method"] = "by_id";
                    if (t != 2)
                        req["searchMethod"] = "by_name";
                    var ret = JObject.FromObject(ManageAudio.HandleCommand(req));
                    Assert.AreEqual(t != 3, ret.Value<bool>("success"));
                    if (t != 3)
                        Assert.AreEqual(t == 1 ? a.GetInstanceIDCompat() : b.GetInstanceIDCompat(), ret.SelectToken("data.source.instance_id").Value<int>());
                }
            }
            finally
            {
                Object.DestroyImmediate(a);
                Object.DestroyImmediate(b);
            }
        }

        [TestCase("unity_instance", false)]
        [TestCase("unityInstance", false)]
        [TestCase("unity_instance", true)]
        [TestCase("unityInstance", true)]
        [TestCase("", false)]
        public async System.Threading.Tasks.Task BatchInstanceRoutingIsCheckedBeforeAnyWrite(string k, bool envelope)
        {
            CommandRegistry.Initialize();
            var go = new GameObject("Marker6Private");
            var first = new GameObject("First6Private");
            try
            {
                JObject Member(GameObject target) =>
                    new JObject
                    {
                        ["tool"] = "manage_gameobject",
                        ["params"] = new JObject
                        {
                            ["target"] = target.name,
                            ["action"] = "modify",
                            ["position"] = new JArray(5, 0, 0),
                        },
                    };
                var second = Member(go);
                if (k != "")
                    (envelope ? second : second["params"])[k] = "ProjectB@test";
                var b = new JObject { ["commands"] = new JArray(Member(first), second) };
                var result = JObject.FromObject(await BatchExecute.HandleCommand(b));
                Assert.AreEqual(k == "", (bool)result["success"]);
                Assert.AreEqual(k == "" ? 5 : 0, first.transform.position.x);
                Assert.AreEqual(k == "" ? 5 : 0, go.transform.position.x);
            }
            finally
            {
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(first);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void VfxSelectorCannotHideBehindAnotherContainer(bool nested)
        {
            var go = new GameObject("Fire6Private");
            try
            {
                var ps = go.AddComponent<ParticleSystem>();
                ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                var args = new JObject
                {
                    ["action"] = "particle_set_main",
                    ["target"] = go.name,
                    ["Properties"] = new JObject { ["componentIndex"] = 99 },
                    ["duration"] = 4,
                };
                if (nested)
                    args = new JObject
                    {
                        ["action"] = "particle_set_main",
                        ["target"] = go.name,
                        ["properties"] = new JObject
                        {
                            ["Properties"] = new JObject { ["componentIndex"] = 99 },
                            ["duration"] = 4,
                        },
                    };
                var old = ps.main.duration;
                var result = JObject.FromObject(MCPForUnity.Editor.Tools.Vfx.ManageVFX.HandleCommand(args));
                Assert.IsFalse((bool)result["success"]);
                Assert.AreEqual(old, ps.main.duration);
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void UiCaptureAliasesCannotDisagree()
        {
            CommandRegistry.Initialize();
            var original = JObject.Parse(@"{'capture_id':'A','captureId':'B','cancel_capture':true}");
            Assert.Throws<System.ArgumentException>(() => BatchExecute.NormalizeParameterKeys(original, "manage_ui"));
        }

        [TestCase("press")]
        [TestCase("move")]
        [TestCase("release")]
        public void TouchContactSurvivesBatchNormalization(string state)
        {
            CommandRegistry.Initialize();
            var request = new JObject
            {
                ["action"] = "touch",
                ["state"] = state,
                ["touch_id"] = 7,
            };
            if (state != "release")
                request["position"] = new JArray(10, 20);
            var normalized = BatchExecute.NormalizeParameterKeys(request, "manage_input");
            var touch = MCPForUnity.Editor.Tools.Input.InputSimulationRequest.Parse(normalized);
            Assert.AreEqual(7, touch.TouchId);
            Assert.AreEqual(state, touch.State);
            var response = JObject.FromObject(MCPForUnity.Editor.Tools.Input.ManageInput.HandleCommand(normalized));
            StringAssert.Contains("requires Play Mode", (string)response["error"]);
        }

        [TestCase("{touch_id:7,touchId:6}")]
        [TestCase("{touchId:6,touch_id:7}")]
        [TestCase("{touch_id:null,touchId:7}")]
        public void ConflictingTouchContactsCannotReachTheBackend(string aliases)
        {
            CommandRegistry.Initialize();
            var request = JObject.Parse(aliases);
            request["action"] = "touch";
            request["state"] = "release";
            Assert.Throws<System.ArgumentException>(() => BatchExecute.NormalizeParameterKeys(request, "manage_input"));
        }

        [TestCase("manage_input", "touch_id")]
        [TestCase("manage_build", "page_size")]
        [TestCase("manage_build", "page_number")]
        [TestCase("manage_build", "history_revision")]
        [TestCase("manage_build", "report_id")]
        [TestCase("manage_build", "report_section")]
        [TestCase("manage_build", "report_revision")]
        [TestCase("manage_build", "baseline_report_id")]
        [TestCase("manage_build", "candidate_report_id")]
        [TestCase("manage_build", "baseline_revision")]
        [TestCase("manage_build", "candidate_revision")]
        [TestCase("manage_profiler", "include_objects")]
        [TestCase("manage_profiler", "include_references")]
        [TestCase("manage_profiler", "object_limit")]
        [TestCase("manage_profiler", "window_id")]
        [TestCase("manage_profiler", "snapshot_limit")]
        [TestCase("manage_profiler", "page_size")]
        [TestCase("manage_profiler", "object_path")]
        [TestCase("manage_profiler", "enable_callstacks")]
        [TestCase("manage_profiler", "log_file")]
        [TestCase("manage_sprite_atlas", "page_size")]
        [TestCase("manage_sprite_atlas", "expected_revision")]
        [TestCase("manage_sprite_atlas", "file_id")]
        [TestCase("manage_sprite_atlas", "build_target")]
        [TestCase("manage_vfx", "size_over_lifetime")]
        [TestCase("manage_vfx", "start_color_line")]
        [TestCase("manage_vfx", "sorting_layer_id")]
        [TestCase("manage_script_quality", "job_id")]
        [TestCase("manage_script_quality", "include_suppressed")]
        [TestCase("manage_build", "build_id")]
        [TestCase("run_tests", "clear_stuck")]
        [TestCase("run_tests", "console_window_id")]
        [TestCase("run_tests", "source_token")]
        [TestCase("execute_menu_item", "wait_for")]
        [TestCase("execute_menu_item_observed", "timeout_ms")]
        [TestCase("inspect_menu_item", "wait_for")]
        [TestCase("inspect_menu_item_declaration", "timeout_ms")]
        [TestCase("evaluate_menu_item", "timeout_ms")]
        [TestCase("manage_sprite", "filter_mode")]
        [TestCase("manage_sprite", "base_name")]
        [TestCase("manage_audio", "mixer_path")]
        [TestCase("manage_profiler", "snapshot_cursor")]
        [TestCase("manage_profiler", "warmup_frames")]
        [TestCase("capture_prefab", "prefab_path")]
        [TestCase("tail_console", "tail_cursor")]
        [TestCase("manage_project_auditor", "audit_id")]
        [TestCase("manage_simulation_profiles", "profile_revision")]
        [TestCase("manage_verification", "expected_hash")]
        public void ExactFieldsKeepTheirWireSpelling(string tool, string key)
        {
            CommandRegistry.Initialize();
            var original = new JObject { [key] = "value" };
            Assert.IsTrue(JToken.DeepEquals(original, BatchExecute.NormalizeParameterKeys(original, tool)));
        }

        [TestCase("manage_ui")]
        [TestCase("ui_source")]
        [TestCase("manage_navigation")]
        [TestCase("manage_timeline")]
        [TestCase("manage_netcode")]
        public void ExactReaderContractsPreserveSelectors(string tool)
        {
            CommandRegistry.Initialize();
            var original = JObject.Parse(@"{'scene_handle':17,'job_id':'b','preview_id':'p','page_size':3,'verify_target':'Absent','strict_style':true}");
            Assert.IsTrue(JToken.DeepEquals(original, BatchExecute.NormalizeParameterKeys(original, tool)));
        }

        [TestCase("manage_gameobject", "delete", "preview", "true")]
        [TestCase("manage_ui", "delete", "preview", "false")]
        [TestCase("manage_physics", "remove_joint", "dimension", "2d")]
        [TestCase("manage_scene", " screenshot ", "captureSource", " scene_view ")]
        [TestCase("manage_camera", "screenshot", "capture_source", "scene_view")]
        public void UnsupportedMemberStopsTheEntireBatch(string tool, string action, string key, string value)
        {
            CommandRegistry.Initialize();
            var args = new JObject { ["action"] = action, [key] = value };
            var commands = new JArray(new JObject { ["tool"] = tool, ["params"] = args });
            var result = JObject.FromObject(BatchExecute.HandleCommand(new JObject { ["commands"] = commands }).GetAwaiter().GetResult());
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("validation", result.ToString().ToLowerInvariant());
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SelectedComponentProperty(bool batch)
        {
            CommandRegistry.Initialize();
            using var consent = new MCPForUnityTests.Editor.Services.ScopedConsentTestState("batch_execute", "manage_components");
            var go = new GameObject("DecemberSelection");
            try
            {
                var first = go.AddComponent<BoxCollider>();
                var second = go.AddComponent<BoxCollider>();
                var pr = new JObject
                {
                    ["action"] = "set_property",
                    ["target"] = go.GetInstanceIDCompat().ToString(),
                    ["searchMethod"] = "by_id",
                    ["property"] = "isTrigger",
                    ["value"] = true,
                };
                pr[batch ? "component_type" : "componentType"] = "UnityEngine.BoxCollider";
                pr[batch ? "component_instance_id" : "componentInstanceID"] = second.GetInstanceIDCompat();
                object response = batch
                    ? BatchExecute
                        .HandleCommand(new JObject { ["commands"] = new JArray(new JObject { ["tool"] = "manage_components", ["params"] = pr }) })
                        .GetAwaiter()
                        .GetResult()
                    : ManageComponents.HandleCommand(pr);
                var result = JObject.FromObject(response);
                Assert.IsTrue(result.Value<bool>("success"), result.ToString());
                Assert.IsTrue(!first.isTrigger && second.isTrigger, "first=" + first.isTrigger + ",second=" + second.isTrigger);
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void AddressablesBatchKeepsEntryAndRevisionKeys()
        {
            var original = new JObject
            {
                ["entry_guid"] = "guid",
                ["expected_revision"] = "revision",
                ["page_size"] = 2,
            };
            Assert.IsTrue(JToken.DeepEquals(original, BatchExecute.NormalizeParameterKeys(original, "manage_addressables")));
        }

        private static JObject SendMediaBatch(string tool, JObject parameters)
        {
            var result = JObject.FromObject(
                BatchExecute
                    .HandleCommand(new JObject { ["commands"] = new JArray(new JObject { ["tool"] = tool, ["params"] = parameters }) })
                    .GetAwaiter()
                    .GetResult()
            );
            var member = result.SelectToken("data.results[0].result") as JObject;
            Assert.IsNotNull(member, result.ToString());
            return member;
        }

        [Test]
        public void BatchSpriteOptInCannotBeIgnoredByDelete()
        {
            using var consent = new MCPForUnityTests.Editor.Services.ScopedConsentTestState("batch_execute", "manage_texture");
            string path = "Assets/__SpriteAlias_" + System.Guid.NewGuid().ToString("N") + ".png";
            var texture = new Texture2D(2, 2);
            try
            {
                File.WriteAllBytes(path, texture.EncodeToPNG());
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
                var refused = SendMediaBatch(
                    "manage_texture",
                    new JObject
                    {
                        ["action"] = "delete",
                        ["path"] = path,
                        ["as_sprite"] = true,
                    }
                );
                Assert.IsFalse(refused.Value<bool>("success"), refused.ToString());
                Assert.IsTrue(File.Exists(path));
                var applied = SendMediaBatch(
                    "manage_texture",
                    new JObject
                    {
                        ["action"] = "set_import_settings",
                        ["path"] = path,
                        ["as_sprite"] = new JObject { ["pixels_per_unit"] = 37 },
                    }
                );
                Assert.IsTrue(applied.Value<bool>("success"), applied.ToString());
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
                var importer = (TextureImporter)AssetImporter.GetAtPath(path);
                Assert.AreEqual(TextureImporterType.Sprite, importer.textureType);
                Assert.AreEqual(37, importer.spritePixelsPerUnit);
            }
            finally
            {
                Object.DestroyImmediate(texture);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [Test]
        public void CameraBatchPreservesPublicCaptureOptions()
        {
            using var consent = new MCPForUnityTests.Editor.Services.ScopedConsentTestState("batch_execute", "manage_camera", "manage_cameras");
            string folder = "Temp/CameraBatch_" + System.Guid.NewGuid().ToString("N");
            try
            {
                foreach (var option in new[] { "screenshot_file_name", "screenshot_super_size" })
                {
                    var refused = SendMediaBatch(
                        "manage_camera",
                        new JObject { ["action"] = "ping", [option] = option.EndsWith("size") ? (JToken)2 : "named" }
                    );
                    Assert.IsFalse(refused.Value<bool>("success"), refused.ToString());
                    CollectionAssert.AreEqual(new[] { option }, refused.SelectToken("data.ignored").ToObject<string[]>());
                }
                var functional = SendMediaBatch("manage_cameras", new JObject { ["action"] = "list_cameras", ["include_image"] = false });
                CollectionAssert.AreEqual(new[] { "include_image" }, functional.SelectToken("data.ignored").ToObject<string[]>());
                // Scene View admission is direct-only. Preserve the native timeout diagnostic separately.
                var invalidTimeout = JObject.FromObject(
                    MCPForUnity.Editor.Tools.Cameras.ManageCamera.HandleCommand(
                        new JObject
                        {
                            ["action"] = "screenshot",
                            ["capture_source"] = "scene_view",
                            ["timeout_seconds"] = 0,
                        }
                    )
                );
                var conflicting = JObject.FromObject(
                    MCPForUnity.Editor.Tools.Cameras.ManageCamera.HandleCommand(
                        new JObject
                        {
                            ["action"] = "screenshot",
                            ["captureSource"] = "scene_view",
                            ["timeout_seconds"] = 1,
                            ["timeoutSeconds"] = 0,
                        }
                    )
                );
                StringAssert.Contains("Conflicting", conflicting.ToString());
                Assert.IsFalse(invalidTimeout.Value<bool>("success"), invalidTimeout.ToString());
                StringAssert.Contains("timeout_seconds", invalidTimeout.ToString());
                testGo.AddComponent<Camera>();
                var captured = SendMediaBatch(
                    "manage_camera",
                    new JObject
                    {
                        ["action"] = "screenshot",
                        ["camera"] = testGo.GetInstanceIDCompat().ToString(),
                        ["screenshot_file_name"] = "named.png",
                        ["screenshot_super_size"] = 2,
                        ["output_folder"] = folder,
                        ["max_resolution"] = 32,
                    }
                );
                Assert.IsTrue(captured.Value<bool>("success"), captured.ToString());
                Assert.AreEqual(2, (int)captured.SelectToken("data.superSize"));
                string output = (string)captured.SelectToken("data.fullPath");
                Assert.AreEqual("named.png", Path.GetFileName(output));
                Assert.IsTrue(File.Exists(output));
            }
            finally
            {
                if (Directory.Exists(folder))
                    Directory.Delete(folder, true);
            }
        }

        private GameObject testGo;
        private MCPForUnityTests.Editor.Services.ScopedConsentTestState scopedConsent;

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            CommandRegistry.Initialize();
        }

        [SetUp]
        public void SetUp()
        {
            scopedConsent = new MCPForUnityTests.Editor.Services.ScopedConsentTestState(
                "batch_execute",
                "manage_gameobject",
                "manage_scene_edits",
                "manage_script"
            );
            testGo = new GameObject("BatchKeyTestGO");
        }

        [TearDown]
        public void TearDown()
        {
            scopedConsent?.Dispose();
            if (testGo != null)
                Object.DestroyImmediate(testGo);
        }

        [TestCase("null")]
        [TestCase("[]")]
        [TestCase("42")]
        [TestCase("{}")]
        [TestCase("{\"tool\":\" \"}")]
        [TestCase("{\"tool\":42}")]
        [TestCase("{\"tool\":{}}")]
        [TestCase("{\"tool\":\"manage_components\",\"params\":[]}")]
        [TestCase("{\"tool\":\"manage_components\",\"params\":true}")]
        [TestCase("{\"tool\":\"manage_components\",\"params\":\"invalid\"}")]
        public void MalformedLaterCommand_PreservesEarlierMutationTarget(string invalidCommandJson)
        {
            var audio = testGo.AddComponent<AudioSource>();
            audio.volume = 0.8f;
            int dirtyCount = EditorUtility.GetDirtyCount(audio);
            var discovery = MCPServiceLocator.ToolDiscovery;
            bool wasEnabled = discovery.IsToolEnabled("manage_components");
            discovery.SetToolEnabled("manage_components", true);
            try
            {
                var response = JObject.FromObject(
                    BatchExecute
                        .HandleCommand(
                            new JObject
                            {
                                ["commands"] = new JArray(
                                    new JObject
                                    {
                                        ["tool"] = "manage_components",
                                        ["params"] = new JObject
                                        {
                                            ["action"] = "set_property",
                                            ["target"] = testGo.GetInstanceIDCompat(),
                                            ["search_method"] = "by_id",
                                            ["component_type"] = "AudioSource",
                                            ["property"] = "volume",
                                            ["value"] = 0.2f,
                                        },
                                    },
                                    JToken.Parse(invalidCommandJson)
                                ),
                            }
                        )
                        .GetAwaiter()
                        .GetResult()
                );

                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                Assert.AreEqual(0, response.SelectToken("data.callSuccessCount").Value<int>());
                Assert.AreEqual(1, response.SelectToken("data.callFailureCount").Value<int>());
                Assert.AreEqual(1, ((JArray)response.SelectToken("data.results")).Count, "Only the malformed command should be reported; none are dispatched.");
                Assert.AreEqual(0.8f, audio.volume, 0.001f, "Every command shape must be validated before the first dispatch.");
                Assert.AreEqual(dirtyCount, EditorUtility.GetDirtyCount(audio));
            }
            finally
            {
                discovery.SetToolEnabled("manage_components", wasEnabled);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void MissingOrNullCommandParameters_RemainSupported(bool explicitNull)
        {
            var discovery = MCPServiceLocator.ToolDiscovery;
            bool wasEnabled = discovery.IsToolEnabled("manage_vfx");
            discovery.SetToolEnabled("manage_vfx", true);
            try
            {
                var command = new JObject { ["tool"] = "manage_vfx" };
                if (explicitNull)
                    command["params"] = JValue.CreateNull();
                var response = JObject.FromObject(BatchExecute.HandleCommand(new JObject { ["commands"] = new JArray(command) }).GetAwaiter().GetResult());
                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                Assert.AreEqual(
                    "Action is required",
                    response.SelectToken("data.results[0].result.message").Value<string>(),
                    "Valid empty envelopes must reach the handler."
                );
            }
            finally
            {
                discovery.SetToolEnabled("manage_vfx", wasEnabled);
            }
        }

        [Test]
        public void NestedValueKeys_WithUnderscores_ArePreservedThroughBatch()
        {
            testGo.AddComponent<UnityEventTestComponent>();
            int targetId = testGo.GetInstanceIDCompat();

            var batchParams = new JObject
            {
                ["commands"] = new JArray
                {
                    new JObject
                    {
                        ["tool"] = "manage_components",
                        ["params"] = new JObject
                        {
                            ["action"] = "set_property",
                            ["target"] = testGo.name,
                            ["search_method"] = "by_name",
                            ["component_type"] = "UnityEventTestComponent",
                            ["property"] = "onSimpleEvent",
                            ["value"] = JObject.Parse(
                                @"{
                                ""m_PersistentCalls"": {
                                    ""m_Calls"": [
                                        {
                                            ""m_Target"": { ""instanceID"": "
                                    + targetId
                                    + @" },
                                            ""m_TargetAssemblyTypeName"": ""UnityEngine.GameObject, UnityEngine"",
                                            ""m_MethodName"": ""SetActive"",
                                            ""m_Mode"": 6,
                                            ""m_Arguments"": { ""m_BoolArgument"": true },
                                            ""m_CallState"": 2
                                        }
                                    ]
                                }
                            }"
                            ),
                        },
                    },
                },
            };

            var result = BatchExecute.HandleCommand(batchParams).GetAwaiter().GetResult();
            var resultObj = JObject.FromObject(result);

            Assert.IsTrue(resultObj.Value<bool>("success"), $"Batch should succeed: {resultObj}");

            // Verify the nested m_PersistentCalls keys were preserved (not mangled to mPersistentCalls)
            var comp = testGo.GetComponent<UnityEventTestComponent>();
            var so = new SerializedObject(comp);
            var callsProp = so.FindProperty("onSimpleEvent.m_PersistentCalls.m_Calls");
            Assert.IsNotNull(callsProp, "m_Calls property should exist");
            Assert.AreEqual(1, callsProp.arraySize, "Should have 1 persistent call");
            Assert.AreEqual("SetActive", callsProp.GetArrayElementAtIndex(0).FindPropertyRelative("m_MethodName").stringValue);
        }

        [Test]
        public void TopLevelParameterKeys_AreStillNormalized()
        {
            testGo.AddComponent<AudioSource>();

            // Use snake_case top-level keys: search_method, component_type
            var batchParams = new JObject
            {
                ["commands"] = new JArray
                {
                    new JObject
                    {
                        ["tool"] = "manage_components",
                        ["params"] = new JObject
                        {
                            ["action"] = "set_property",
                            ["target"] = testGo.name,
                            ["search_method"] = "by_name",
                            ["component_type"] = "AudioSource",
                            ["property"] = "volume",
                            ["value"] = 0.42f,
                        },
                    },
                },
            };

            var result = BatchExecute.HandleCommand(batchParams).GetAwaiter().GetResult();
            var resultObj = JObject.FromObject(result);

            Assert.IsTrue(resultObj.Value<bool>("success"), $"Batch with snake_case top-level keys should succeed: {resultObj}");
            Assert.AreEqual(0.42f, testGo.GetComponent<AudioSource>().volume, 0.001f);
        }

        [Test]
        public void Regression_CreateGameObject_StillWorksViaBatch()
        {
            string goName = "BatchCreatedGO_" + System.Guid.NewGuid().ToString("N").Substring(0, 8);
            GameObject created = null;

            try
            {
                var batchParams = new JObject
                {
                    ["commands"] = new JArray
                    {
                        new JObject
                        {
                            ["tool"] = "manage_gameobject",
                            ["params"] = new JObject
                            {
                                ["action"] = "create",
                                ["name"] = goName,
                                ["primitive_type"] = "Cube",
                            },
                        },
                    },
                };

                var result = BatchExecute.HandleCommand(batchParams).GetAwaiter().GetResult();
                var resultObj = JObject.FromObject(result);

                Assert.IsTrue(resultObj.Value<bool>("success"), $"Batch create GO should succeed: {resultObj}");

                created = GameObject.Find(goName);
                Assert.IsNotNull(created, $"GameObject '{goName}' should exist in scene");
            }
            finally
            {
                if (created != null)
                    Object.DestroyImmediate(created);
            }
        }

        private static JObject SendGameObject(JObject parameters, bool batch)
        {
            if (!batch)
                return JObject.FromObject(ManageGameObject.HandleCommand(parameters));
            var response = JObject.FromObject(
                BatchExecute
                    .HandleCommand(new JObject { ["commands"] = new JArray(new JObject { ["tool"] = "manage_gameobject", ["params"] = parameters }) })
                    .GetAwaiter()
                    .GetResult()
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            return (JObject)response.SelectToken("data.results[0].result");
        }

        private static JObject SendScript(JObject parameters, bool batch)
        {
            if (!batch)
                return JObject.FromObject(ManageScript.HandleCommand(parameters));
            var response = JObject.FromObject(
                BatchExecute
                    .HandleCommand(new JObject { ["commands"] = new JArray(new JObject { ["tool"] = "manage_script", ["params"] = parameters }) })
                    .GetAwaiter()
                    .GetResult()
            );
            return (JObject)response.SelectToken("data.results[0].result");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ScriptReadWindow_HasDirectBatchParity(bool batch)
        {
            string folder = "BatchScript_" + System.Guid.NewGuid().ToString("N");
            string directory = Path.Combine(Application.dataPath, folder);
            Directory.CreateDirectory(directory);
            try
            {
                File.WriteAllText(Path.Combine(directory, "Probe.cs"), "// first\n// second\n// third\n");
                var request = new JObject
                {
                    ["action"] = "read",
                    ["name"] = "Probe",
                    ["path"] = "Assets/" + folder,
                    ["start_line"] = 2,
                    ["line_count"] = 1,
                };
                var result = SendScript(request, batch);
                Assert.IsTrue(result.Value<bool>("success"), result.ToString());
                Assert.IsTrue(result["data"].Value<bool>("lineWindowApplied"));
                Assert.AreEqual("// second\n", result["data"].Value<string>("contents"));
                Assert.AreEqual(2, request.Value<int>("start_line"), "Caller parameters must stay unchanged.");
            }
            finally
            {
                File.Delete(Path.Combine(directory, "Probe.cs"));
                Directory.Delete(directory);
            }
        }

        [TestCase("get_change_set")]
        [TestCase("apply_change_set")]
        [TestCase("recover_change_set")]
        public void ScriptChangeSetId_ReachesTheSameLookupThroughBatch(string action)
        {
            var request = new JObject { ["action"] = action, ["change_set_id"] = System.Guid.NewGuid().ToString("N") };
            var direct = SendScript((JObject)request.DeepClone(), false);
            var batched = SendScript(request, true);
            Assert.AreEqual("change_set_not_found", direct.Value<string>("code"), direct.ToString());
            Assert.AreEqual(direct.Value<string>("code"), batched.Value<string>("code"), batched.ToString());
        }

        [TestCase("custom_contract_probe")]
        [TestCase("gameobject_custom_contract_probe")]
        public void UndeclaredToolPayload_PreservesExactKeysAndExplicitNull(string tool)
        {
            var source = JObject.Parse("{\"user_key\":null,\"userKey\":false,\"nested_value\":{\"m_Field\":1}}");
            var method = typeof(BatchExecute).GetMethod(
                "NormalizeParameterKeys",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic
            );
            var normalized = (JObject)method.Invoke(null, new object[] { source, tool });
            Assert.IsTrue(JToken.DeepEquals(source, normalized), normalized.ToString());
            Assert.AreNotSame(source, normalized);
        }

        [TestCase("manage_ugui")]
        [TestCase("manage_terrain")]
        [TestCase("manage_input_actions")]
        [TestCase("manage_localization")]
        [TestCase("manage_play_scenario")]
        [TestCase("manage_scenario_recording")]
        [TestCase("manage_object_handles_v2")]
        [TestCase("manage_reference_graph")]
        [TestCase("cancel_test_job")]
        [TestCase("export_test_job")]
        public void ExactHandlerKeys_AndNestedPayloadsRemainUnchanged(string tool)
        {
            var source = JObject.Parse(
                "{\"expected_revision\":null,\"expected_data_guid\":\"proof\",\"allow_boundary\":false,\"screen_position\":[1,2],\"device_profiles\":[{\"safe_area\":[0,0,1,2]}]}"
            );
            var method = typeof(BatchExecute).GetMethod(
                "NormalizeParameterKeys",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic
            );
            var normalized = (JObject)method.Invoke(null, new object[] { source, tool });
            Assert.IsTrue(JToken.DeepEquals(source, normalized), normalized.ToString());
            Assert.AreNotSame(source["device_profiles"], normalized["device_profiles"]);
        }

        [TestCase("get_test_job", "page_size")]
        [TestCase("get_compile_job", "compile_id")]
        [TestCase("get_compile_job", "observe_source")]
        [TestCase("refresh_unity", "compile_id")]
        [TestCase("refresh_unity", "force_recompile")]
        [TestCase("capture_ui_snapshot", "component_type")]
        [TestCase("capture_ui_snapshot", "identity_map")]
        [TestCase("manage_scene", "timeout_seconds")]
        [TestCase("manage_editor", "wait_until")]
        [TestCase("manage_editor", "timeout_seconds")]
        [TestCase("manage_editor", "job_id")]
        [TestCase("manage_editor", "restore_token")]
        [TestCase("manage_editor", "aspect_ratio")]
        public void MixedLegacyHandlers_PreserveExactReaderFieldsAndHistoricalCamelCase(string tool, string field)
        {
            var source = new JObject { [field] = JValue.CreateNull(), ["legacy_value"] = false };
            var method = typeof(BatchExecute).GetMethod(
                "NormalizeParameterKeys",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic
            );
            var normalized = (JObject)method.Invoke(null, new object[] { source, tool });
            Assert.AreEqual(JTokenType.Null, normalized[field]?.Type, normalized.ToString());
            Assert.IsFalse(normalized.Value<bool>("legacyValue"));
            Assert.IsNull(normalized["legacy_value"]);
            Assert.IsTrue(source.ContainsKey("legacy_value"), "Normalization must not mutate caller input.");
        }

        [TestCase("get_test_job", "page_size", "pageSize")]
        [TestCase("capture_ui_snapshot", "component_type", "componentType")]
        [TestCase("manage_scene", "timeout_seconds", "timeoutSeconds")]
        [TestCase("manage_editor", "wait_until", "waitUntil")]
        public void MixedExactReaderFields_RetainHistoricalAliasConflictRefusal(string tool, string exact, string alias)
        {
            var source = new JObject { [exact] = JValue.CreateNull(), [alias] = false };
            var original = source.DeepClone();
            var method = typeof(BatchExecute).GetMethod(
                "NormalizeParameterKeys",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic
            );
            var error = Assert.Throws<System.Reflection.TargetInvocationException>(() => method.Invoke(null, new object[] { source, tool }));
            Assert.IsInstanceOf<System.ArgumentException>(error.InnerException);
            StringAssert.Contains("Conflicting aliases", error.InnerException.Message);
            Assert.IsTrue(JToken.DeepEquals(original, source));
        }

        [Test]
        public void ExactObjectHandleSelector_CapturesTheSameNativeObjectThroughBatch()
        {
            using var availability = new MCPForUnityTests.Editor.Services.ScopedRegistryAvailabilityTestState(new[] { "manage_object_handles_v2" });
            var request = new JObject { ["action"] = "capture", ["instance_id"] = testGo.GetInstanceIDCompat() };
            var envelope = JObject.FromObject(
                BatchExecute
                    .HandleCommand(new JObject { ["commands"] = new JArray(new JObject { ["tool"] = "manage_object_handles_v2", ["params"] = request }) })
                    .GetAwaiter()
                    .GetResult()
            );
            Assert.IsTrue(envelope.Value<bool>("success"), envelope.ToString());
            Assert.AreEqual(testGo.GetInstanceIDCompat(), (int)envelope.SelectToken("data.results[0].result.data.instanceID"));
            Assert.IsNotEmpty((string)envelope.SelectToken("data.results[0].result.data.handle"));
        }

        [TestCase("cancel_test_job")]
        [TestCase("export_test_job")]
        [TestCase("manage_play_scenario")]
        [TestCase("manage_scenario_recording")]
        public void ExactJobIdentifiers_ReachTheSameNativeLookupThroughBatch(string tool)
        {
            using var availability = new MCPForUnityTests.Editor.Services.ScopedRegistryAvailabilityTestState(new[] { tool });
            var request = new JObject { ["action"] = "status", ["job_id"] = System.Guid.NewGuid().ToString("N") };
            object direct;
            switch (tool)
            {
                case "cancel_test_job":
                    request.Remove("action");
                    direct = CancelTestJob.HandleCommand(request);
                    break;
                case "export_test_job":
                    request.Remove("action");
                    request["format"] = "nunit";
                    direct = ExportTestJob.HandleCommand(request);
                    break;
                case "manage_play_scenario":
                    direct = ManagePlayScenario.HandleCommand(request);
                    break;
                default:
                    request["recording_id"] = request["job_id"];
                    request.Remove("job_id");
                    direct = ManageScenarioRecording.HandleCommand(request);
                    break;
            }
            var expected = JObject.FromObject(direct);
            Assert.IsFalse(expected.Value<bool>("success"), expected.ToString());
            var envelope = JObject.FromObject(
                BatchExecute
                    .HandleCommand(new JObject { ["commands"] = new JArray(new JObject { ["tool"] = tool, ["params"] = request }) })
                    .GetAwaiter()
                    .GetResult()
            );
            Assert.IsFalse(envelope.Value<bool>("success"), envelope.ToString());
            Assert.IsTrue(JToken.DeepEquals(expected, envelope.SelectToken("data.results[0].result")), envelope.ToString());
        }

        [Test]
        public void CompileJobLookupPreservesTheRequestedIdThroughBatch()
        {
            using var availability = new MCPForUnityTests.Editor.Services.ScopedRegistryAvailabilityTestState(new[] { "get_compile_job" });
            var id = System.Guid.NewGuid().ToString("N");
            var request = new JObject { ["compile_id"] = id, ["observe_source"] = false };
            var envelope = JObject.FromObject(
                BatchExecute
                    .HandleCommand(new JObject { ["commands"] = new JArray(new JObject { ["tool"] = "get_compile_job", ["params"] = request }) })
                    .GetAwaiter()
                    .GetResult()
            );
            Assert.IsTrue(envelope.Value<bool>("success"), envelope.ToString());
            Assert.AreEqual(id, (string)envelope.SelectToken("data.results[0].result.data.compile_id"), envelope.ToString());
        }

        [Test]
        public void BatchedRefreshValidatesTheCleanCompilationFlag()
        {
            using var availability = new MCPForUnityTests.Editor.Services.ScopedRegistryAvailabilityTestState(new[] { "refresh_unity" });
            var request = new JObject { ["scope"] = "assets", ["force_recompile"] = true };
            var expected = JObject.FromObject(RefreshUnity.HandleCommand(request).GetAwaiter().GetResult());
            var envelope = JObject.FromObject(
                BatchExecute
                    .HandleCommand(new JObject { ["commands"] = new JArray(new JObject { ["tool"] = "refresh_unity", ["params"] = request }) })
                    .GetAwaiter()
                    .GetResult()
            );
            Assert.That(expected.Value<string>("error"), Does.Contain("force_recompile requires"));
            Assert.IsTrue(JToken.DeepEquals(expected, envelope.SelectToken("data.results[0].result")), envelope.ToString());
        }

        [TestCase(false)]
        [TestCase(true)]
        public void TerrainLegacySearchAlias_RetainsConflictDetection(bool conflict)
        {
            var source = new JObject
            {
                ["search_method"] = "by_id",
                ["searchMethod"] = conflict ? "by_name" : "by_id",
                ["allow_boundary"] = false,
            };
            var method = typeof(BatchExecute).GetMethod(
                "NormalizeParameterKeys",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic
            );
            if (conflict)
            {
                var error = Assert.Throws<System.Reflection.TargetInvocationException>(() => method.Invoke(null, new object[] { source, "manage_terrain" }));
                Assert.IsInstanceOf<System.ArgumentException>(error.InnerException);
            }
            else
            {
                var normalized = (JObject)method.Invoke(null, new object[] { source, "manage_terrain" });
                Assert.AreEqual("by_id", normalized.Value<string>("searchMethod"));
                Assert.IsNull(normalized["search_method"]);
                Assert.IsFalse(normalized.Value<bool>("allow_boundary"));
            }
            Assert.AreEqual("by_id", source.Value<string>("search_method"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void UguiEqualAndConflictingAliases_HaveDirectBatchParity(bool conflict)
        {
            using var consent = new MCPForUnityTests.Editor.Services.ScopedConsentTestState("batch_execute");
            using var availability = new MCPForUnityTests.Editor.Services.ScopedRegistryAvailabilityTestState(new[] { "manage_ugui" });
            var request = new JObject
            {
                ["action"] = "ping",
                ["include_inactive"] = false,
                ["includeInactive"] = conflict,
            };
            var original = request.DeepClone();
            var direct = JObject.FromObject(ManageUGUI.HandleCommand((JObject)request.DeepClone()));
            var envelope = JObject.FromObject(
                BatchExecute
                    .HandleCommand(new JObject { ["commands"] = new JArray(new JObject { ["tool"] = "manage_ugui", ["params"] = request }) })
                    .GetAwaiter()
                    .GetResult()
            );
            Assert.AreEqual(!conflict, direct.Value<bool>("success"), direct.ToString());
            Assert.AreEqual(direct.Value<bool>("success"), envelope.Value<bool>("success"), envelope.ToString());
            if (conflict)
                StringAssert.Contains("Conflicting aliases", direct.Value<string>("error"));
            else
                Assert.AreEqual("pong", envelope.SelectToken("data.results[0].result.message").Value<string>());
            Assert.IsTrue(JToken.DeepEquals(original, request));
        }

        [TestCase("false")]
        [TestCase("null")]
        public void EqualAliases_AreAcceptedAndPreserveExplicitValues(string value)
        {
            var request = new JObject
            {
                ["action"] = "modify",
                ["target"] = testGo.GetInstanceIDCompat(),
                ["world_position_stays"] = JToken.Parse(value),
                ["worldPositionStays"] = JToken.Parse(value),
            };
            Assert.IsTrue(SendGameObject((JObject)request.DeepClone(), false).Value<bool>("success"));
            Assert.IsTrue(SendGameObject((JObject)request.DeepClone(), true).Value<bool>("success"));
            Assert.AreEqual(JToken.Parse(value).Type, request["world_position_stays"].Type, "Caller payloads must remain unchanged.");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ScenePreviewId_PreservesCanonicalTokenThroughBatch(bool batch)
        {
            var preview = JObject.FromObject(
                ManageSceneEdits.HandleCommand(
                    new JObject
                    {
                        ["action"] = "preview",
                        ["edits"] = new JArray(
                            new JObject
                            {
                                ["target"] = testGo.GetInstanceIDCompat(),
                                ["component_type"] = "Transform",
                                ["property"] = "localPosition",
                                ["value"] = new JArray(3, 2, 1),
                            }
                        ),
                    }
                )
            );
            Assert.IsTrue(preview.Value<bool>("success"), preview.ToString());
            var request = new JObject { ["action"] = "apply", ["preview_id"] = preview.SelectToken("data.preview_id").DeepClone() };
            var response = batch
                ? JObject.FromObject(
                    BatchExecute
                        .HandleCommand(new JObject { ["commands"] = new JArray(new JObject { ["tool"] = "manage_scene_edits", ["params"] = request }) })
                        .GetAwaiter()
                        .GetResult()
                )
                : JObject.FromObject(ManageSceneEdits.HandleCommand(request));
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(new Vector3(3, 2, 1), testGo.transform.localPosition);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ScenePreviewId_ContradictoryNullAliasDoesNotConsumePreview(bool batch)
        {
            var preview = JObject.FromObject(
                ManageSceneEdits.HandleCommand(
                    new JObject
                    {
                        ["action"] = "preview",
                        ["edits"] = new JArray(
                            new JObject
                            {
                                ["target"] = testGo.GetInstanceIDCompat(),
                                ["component_type"] = "Transform",
                                ["property"] = "localPosition",
                                ["value"] = new JArray(6, 5, 4),
                            }
                        ),
                    }
                )
            );
            Assert.IsTrue(preview.Value<bool>("success"), preview.ToString());
            var token = preview.SelectToken("data.preview_id");
            var request = new JObject
            {
                ["action"] = "apply",
                ["preview_id"] = token.DeepClone(),
                ["previewId"] = JValue.CreateNull(),
            };
            var response = batch
                ? JObject.FromObject(
                    BatchExecute
                        .HandleCommand(new JObject { ["commands"] = new JArray(new JObject { ["tool"] = "manage_scene_edits", ["params"] = request }) })
                        .GetAwaiter()
                        .GetResult()
                )
                : JObject.FromObject(ManageSceneEdits.HandleCommand(request));
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(Vector3.zero, testGo.transform.localPosition);
            var valid = JObject.FromObject(ManageSceneEdits.HandleCommand(new JObject { ["action"] = "apply", ["previewId"] = token.DeepClone() }));
            Assert.IsTrue(valid.Value<bool>("success"), valid.ToString());
            Assert.AreEqual(new Vector3(6, 5, 4), testGo.transform.localPosition);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CanonicalTransformOptions_PreserveFalseAndSiblingPlacement(bool batch)
        {
            var parent = new GameObject("ParityParent");
            var sibling = new GameObject("ParitySibling");
            try
            {
                parent.transform.position = new Vector3(10, 0, 0);
                sibling.transform.SetParent(parent.transform, false);
                testGo.transform.localPosition = new Vector3(2, 3, 4);
                var response = SendGameObject(
                    new JObject
                    {
                        ["action"] = "modify",
                        ["target"] = testGo.GetInstanceIDCompat(),
                        ["parent"] = parent.GetInstanceIDCompat(),
                        ["world_position_stays"] = false,
                        ["sibling_index"] = 0,
                    },
                    batch
                );
                Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                Assert.AreEqual(new Vector3(2, 3, 4), testGo.transform.localPosition);
                Assert.AreEqual(0, testGo.transform.GetSiblingIndex());
                Assert.IsTrue(
                    SendGameObject(
                            new JObject
                            {
                                ["action"] = "modify",
                                ["target"] = testGo.GetInstanceIDCompat(),
                                ["parent"] = JValue.CreateNull(),
                            },
                            batch
                        )
                        .Value<bool>("success")
                );
                Assert.IsNull(testGo.transform.parent);
            }
            finally
            {
                testGo.transform.SetParent(null, false);
                Object.DestroyImmediate(parent);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CanonicalDuplicateAndRelativeMove_HaveDirectBatchParity(bool batch)
        {
            GameObject duplicate = null;
            string name = "ParityDuplicate_" + System.Guid.NewGuid().ToString("N");
            try
            {
                var response = SendGameObject(
                    new JObject
                    {
                        ["action"] = "duplicate",
                        ["target"] = testGo.GetInstanceIDCompat(),
                        ["new_name"] = name,
                    },
                    batch
                );
                Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                duplicate = GameObject.Find(name);
                Assert.IsNotNull(duplicate, response.ToString());
                testGo.transform.SetPositionAndRotation(new Vector3(4, 5, 6), Quaternion.Euler(0, 90, 0));
                testGo.transform.localScale = new Vector3(2, 2, 2);
                response = SendGameObject(
                    new JObject
                    {
                        ["action"] = "move_relative",
                        ["target"] = duplicate.GetInstanceIDCompat(),
                        ["reference_object"] = testGo.GetInstanceIDCompat(),
                        ["world_space"] = false,
                        ["offset"] = new JArray(1, 0, 0),
                    },
                    batch
                );
                Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                Assert.That(Vector3.Distance(testGo.transform.TransformPoint(Vector3.right), duplicate.transform.position), Is.LessThan(0.001f));
            }
            finally
            {
                if (duplicate != null)
                    Object.DestroyImmediate(duplicate);
                var leaked = GameObject.Find(testGo.name + "_Copy");
                if (leaked != null)
                    Object.DestroyImmediate(leaked);
            }
        }

        [TestCase("world_position_stays", "worldPositionStays", "false", "true")]
        [TestCase("new_name", "newName", "null", "\"conflict\"")]
        [TestCase("sibling_index", "siblingIndex", "0", "1")]
        [TestCase("reference_object", "referenceObject", "null", "42")]
        [TestCase("world_space", "worldSpace", "false", "true")]
        public void ContradictoryAliases_AreRejectedBeforeDirectOrBatchMutation(string canonical, string alias, string first, string second)
        {
            foreach (bool batch in new[] { false, true })
            {
                var request = new JObject
                {
                    ["action"] = "modify",
                    ["target"] = testGo.GetInstanceIDCompat(),
                    ["name"] = "must-not-rename",
                    [canonical] = JToken.Parse(first),
                    [alias] = JToken.Parse(second),
                };
                JObject response = batch
                    ? JObject.FromObject(
                        BatchExecute
                            .HandleCommand(new JObject { ["commands"] = new JArray(new JObject { ["tool"] = "manage_gameobject", ["params"] = request }) })
                            .GetAwaiter()
                            .GetResult()
                    )
                    : JObject.FromObject(ManageGameObject.HandleCommand(request));
                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                Assert.AreEqual("BatchKeyTestGO", testGo.name);
            }
        }
    }
}

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Editor.Tools.Graphics;
using MCPForUnity.Runtime.Helpers;
using MCPForUnityTests.Editor.Helpers;
using MCPForUnityTests.Editor.Services;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.TestTools;
using static MCPForUnityTests.Editor.TestUtilities;

namespace MCPForUnityTests.Editor.Tools
{
    public sealed class RendererObservationFixture : ScriptableObject
    {
        public UnityEngine.Object[] m_RendererFeatures = new UnityEngine.Object[17];
        public float retained = 3;

        [Serializable]
        public class FeatureSettings
        {
            public float retained = 1;
            public float nestedOnly = 2;
        }

        public FeatureSettings settings = new FeatureSettings();
    }

    public class RenderingObservationIntegrityTests
    {
        [Test]
        public void RendererFeatureAliasesRespectRealTopLevelAndNestedMembers()
        {
            var fixture = ScriptableObject.CreateInstance<RendererObservationFixture>();
            try
            {
                using var serialized = new SerializedObject(fixture);
                foreach (var (first, second) in new[] { ("nestedOnly", "settings.nestedOnly"), ("settings.nestedOnly", "nestedOnly") })
                    Assert.IsNotNull(RendererFeatureOps.CheckFeatureWrites(serialized, new JObject { [first] = 1, [second] = 2 }));
                Assert.IsNull(RendererFeatureOps.CheckFeatureWrites(serialized, new JObject { ["retained"] = 1, ["settings.retained"] = 2 }));
                Assert.IsFalse(serialized.hasModifiedProperties);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(fixture);
            }
        }

        [Test]
        public void RendererObservation_BoundsFeatureSlotsAndRetainsPartialFailure()
        {
            var fixture = ScriptableObject.CreateInstance<RendererObservationFixture>();
            try
            {
                JObject report = RenderingObservation.Renderer(fixture);
                Assert.IsFalse(report.Value<bool>("complete"));
                Assert.AreEqual(16, ((JArray)report["observed_values"]["features"]).Count);
                Assert.AreEqual(17, report["observed_values"].Value<int>("feature_count"));
                JObject properties = RenderingObservation.Properties(fixture, new JObject { ["retained"] = 3, ["missing"] = 9 }, new[] { "missing" });
                Assert.AreEqual("issues_found", properties.Value<string>("status"));
                Assert.IsFalse(properties.Value<bool>("complete"));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(fixture);
            }
        }

        [Test]
        public void CurveAuthoring_BoundsKeysBeforeAllocation()
        {
            var keys = new JArray(Enumerable.Range(0, 257).Select(i => new JObject { ["time"] = i, ["value"] = i }));
            Assert.Throws<ArgumentException>(() => MCPForUnity.Editor.Tools.Vfx.ManageVfxCommon.ParseAnimationCurve(new JObject { ["keys"] = keys }));
        }
    }

    [Parallelizable(ParallelScope.None)]
    public class ManageGraphicsTests
    {
        [Test]
        public void UndoRestoresThePreviousFogAndAmbientSettingsSeparately()
        {
            bool fog = RenderSettings.fog;
            float intensity = RenderSettings.ambientIntensity;
            Assert.IsTrue(JObject.FromObject(SkyboxOps.SetFog(new JObject { ["fog_enabled"] = !fog })).Value<bool>("success"));
            Assert.AreNotEqual(fog, RenderSettings.fog);
            Assert.IsTrue(JObject.FromObject(SkyboxOps.SetAmbient(new JObject { ["intensity"] = intensity == 1 ? 2 : 1 })).Value<bool>("success"));
            Assert.AreNotEqual(intensity, RenderSettings.ambientIntensity);
            Undo.PerformUndo();
            Assert.AreEqual(intensity, RenderSettings.ambientIntensity);
            Assert.AreNotEqual(fog, RenderSettings.fog);
            Undo.PerformUndo();
            Assert.AreEqual(fog, RenderSettings.fog);
        }

        private readonly PrefabTestSceneFixture sceneFixture = new PrefabTestSceneFixture();
        private UnityEngine.SceneManagement.Scene scene;
        private const string TempRoot = "Assets/Temp/ManageGraphicsTests";
        private bool _hasVolumeSystem;
        private bool _hasSceneView;

        [SetUp]
        public void SetUp()
        {
            sceneFixture.PrepareRunnerBootstrap();
            scene = sceneFixture.Create("McpGraphics_", Guid.NewGuid().ToString("N"));
            EnsureFolder(TempRoot);

            var pingResult = ToJObject(ManageGraphics.HandleCommand(new JObject { ["action"] = "ping" }));
            if (pingResult.Value<bool>("success"))
            {
                var data = pingResult["data"];
                _hasVolumeSystem = data?.Value<bool>("hasVolumeSystem") ?? false;
            }

            _hasSceneView = UnityEditor.SceneView.lastActiveSceneView != null;
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
#if UNITY_2022_2_OR_NEWER
                foreach (var go in UnityFindObjectsCompat.FindAll<GameObject>())
#else
                foreach (var go in UnityEngine.Object.FindObjectsOfType<GameObject>())
#endif
                {
                    if (go.scene == scene && go.name.StartsWith("GfxTest_"))
                        UnityEngine.Object.DestroyImmediate(go);
                }

                if (AssetDatabase.IsValidFolder(TempRoot))
                    AssetDatabase.DeleteAsset(TempRoot);
                CleanupEmptyParentFolders(TempRoot);

                // Reset scene debug mode
                ManageGraphics.HandleCommand(new JObject { ["action"] = "stats_set_scene_debug", ["mode"] = "Textured" });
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

        // =====================================================================
        // Dispatch / Error Handling
        // =====================================================================

        [TestCase("manage_graphics")]
        [TestCase("manage_light_baking")]
        public async Task BakeAliasesSelectTheSameModeAndStatusDirectlyAndInBatch(string tool)
        {
            using var consent = new ScopedConsentTestState("batch_execute");
            using var availability = new ScopedRegistryAvailabilityTestState(new[] { tool });
            CommandRegistry.Initialize();
            var previousStart = LightBakingOps.BeginBake;
            var previousRunning = LightBakingOps.IsBakeRunning;
            int starts = 0;
            bool running = false;
            try
            {
                LightBakingOps.IsBakeRunning = () => running;
                LightBakingOps.BeginBake = asynchronous =>
                {
                    starts++;
                    running = asynchronous;
                    return true;
                };
                foreach (string key in new[] { "async_bake", "asyncBake", "async", null })
                {
                    var request = new JObject { ["action"] = "bake_start" };
                    if (key != null)
                        request[key] = false;
                    var status = new JObject { ["action"] = "bake_status" };
                    var batch = new JObject
                    {
                        ["commands"] = new JArray(new JObject { ["tool"] = tool, ["params"] = request }, new JObject { ["tool"] = tool, ["params"] = status }),
                    };
                    var original = batch.DeepClone();
                    int before = starts;
                    bool pending = key == null;
                    running = false;
                    var direct = ToJObject(await CommandRegistry.InvokeCommandAsync(tool, request, CancellationToken.None));
                    Assert.AreEqual(pending ? "async" : "sync", (string)direct.SelectToken("data.mode"), direct.ToString());
                    Assert.AreEqual(pending ? "pending" : null, (string)direct["_mcp_status"]);
                    running = false;
                    var result = ToJObject(await BatchExecute.HandleCommand(batch));
                    Assert.IsTrue(result.Value<bool>("success"), result.ToString());
                    Assert.IsTrue(JToken.DeepEquals(direct, result.SelectToken("data.results[0].result")), result.ToString());
                    Assert.AreEqual(pending, (bool)result.SelectToken("data.results[1].result.data.isRunning"));
                    Assert.AreEqual(before + 2, starts);
                    Assert.IsTrue(JToken.DeepEquals(original, batch));
                }
            }
            finally
            {
                LightBakingOps.BeginBake = previousStart;
                LightBakingOps.IsBakeRunning = previousRunning;
            }
        }

        [TestCase("manage_graphics", "bake_start", "async", "async_bake", "asyncBake")]
        [TestCase("manage_light_baking", "bake_start", "async", "async_bake", "asyncBake")]
        [TestCase("manage_graphics", "feature_add", "type", "feature_type", "featureType")]
        [TestCase("manage_renderer_features", "feature_add", "type", "feature_type", "featureType")]
        public async Task GraphicsAliasesRejectConflictsBeforeAnyBatchMember(string tool, string action, string native, string snake, string camel)
        {
            using var consent = new ScopedConsentTestState("batch_execute");
            using var availability = new ScopedRegistryAvailabilityTestState(new[] { tool, "manage_light_baking" });
            CommandRegistry.Initialize();
            var previousStart = LightBakingOps.BeginBake;
            int starts = 0;
            try
            {
                LightBakingOps.BeginBake = _ => ++starts > 0;
                JToken value = native == "async" ? new JValue(false) : new JValue("A");
                JToken other = native == "async" ? new JValue(true) : new JValue("B");
                foreach (string alias in new[] { snake, camel })
                {
                    var nested = new JObject { [alias] = other };
                    var single = new JObject
                    {
                        ["action"] = action,
                        [alias] = value,
                        ["properties"] = nested,
                    };
                    var expected = new JObject
                    {
                        ["action"] = action,
                        [native] = value,
                        ["properties"] = nested,
                    };
                    Assert.IsTrue(JToken.DeepEquals(expected, ManageGraphics.NormalizeParameterAliases(single)));
                    Assert.IsTrue(JToken.DeepEquals(expected, BatchExecute.NormalizeParameterKeys(single, tool)));
                    single[native] = value;
                    Assert.IsTrue(JToken.DeepEquals(expected, BatchExecute.NormalizeParameterKeys(single, tool)));

                    foreach (bool reverse in new[] { false, true })
                    {
                        var fields = new JObject { ["action"] = action };
                        fields[reverse ? native : alias] = reverse ? other : value;
                        fields[reverse ? alias : native] = reverse ? value : other;
                        var direct = ToJObject(await CommandRegistry.InvokeCommandAsync(tool, fields, CancellationToken.None));
                        StringAssert.Contains("Conflicting aliases", (string)direct["error"]);
                        var first = new JObject
                        {
                            ["tool"] = "manage_light_baking",
                            ["params"] = new JObject { ["action"] = "bake_start" },
                        };
                        var batch = new JObject { ["commands"] = new JArray(first, new JObject { ["tool"] = tool, ["params"] = fields }) };
                        var original = batch.DeepClone();
                        void AssertRejected(object response)
                        {
                            var reply = ToJObject(response);
                            Assert.IsFalse(reply.Value<bool>("success"), reply.ToString());
                            Assert.AreEqual(0, (int)reply.SelectToken("data.attemptedCount"));
                            StringAssert.Contains("Conflicting aliases", (string)reply.SelectToken("data.results[0].error"));
                            Assert.IsTrue(JToken.DeepEquals(original, batch));
                            Assert.AreEqual(0, starts);
                        }
                        AssertRejected(await BatchExecute.HandleCommand(batch));
                        AssertRejected(BatchExecute.ValidateCommand(batch));
                        var targets = (JObject)batch.DeepClone();
                        targets["previewScope"] = "targets";
                        AssertRejected(await BatchExecute.ValidateCommandAsync(targets, CancellationToken.None));
                        var apply = (JObject)batch.DeepClone();
                        apply["preview"] = new JObject();
                        AssertRejected(await BatchExecute.ApplyPreviewCommand(apply, CancellationToken.None, null));
                    }
                }
            }
            finally
            {
                LightBakingOps.BeginBake = previousStart;
            }
        }

        [Test]
        public void HandleCommand_NullParams_ReturnsError()
        {
            var result = ToJObject(ManageGraphics.HandleCommand(null));
            Assert.IsFalse(result.Value<bool>("success"));
        }

        [Test]
        public void HandleCommand_MissingAction_ReturnsError()
        {
            var result = ToJObject(ManageGraphics.HandleCommand(new JObject()));
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(result["error"].ToString(), Does.Contain("action"));
        }

        [Test]
        public void HandleCommand_UnknownAction_ReturnsError()
        {
            var result = ToJObject(ManageGraphics.HandleCommand(new JObject { ["action"] = "bogus_action" }));
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(result["error"].ToString(), Does.Contain("Unknown action"));
        }

        [Test]
        public void Ping_ReturnsPipelineInfo()
        {
            var result = ToJObject(ManageGraphics.HandleCommand(new JObject { ["action"] = "ping" }));
            Assert.IsTrue(result.Value<bool>("success"));
            Assert.That(result["message"].ToString(), Does.Contain("Pipeline"));
            var data = result["data"];
            Assert.IsNotNull(data);
            Assert.IsNotNull(data["pipeline"]);
            Assert.IsNotNull(data["pipelineName"]);
        }

        // =====================================================================
        // Volume Actions
        // =====================================================================

        // Assert.Ignore, not Assume.That: Assume yields Inconclusive, which the Test Runner
        // window renders as a failure and which leaves the run's resultState non-Passed.
        private void RequireVolumeSystem()
        {
            if (!_hasVolumeSystem)
                Assert.Ignore("Volume system not available — skipping.");
        }

        [Test]
        public void VolumeCreate_ProfileInNewNestedFolders_PersistsAndReusesProfile()
        {
            RequireVolumeSystem();
            string folder = $"{TempRoot}/VolumeProfile/Nested";
            string path = $"{folder}/Profile.asset";
            var parameters = new JObject
            {
                ["action"] = "volume_create",
                ["name"] = "GfxTest_NestedProfile",
                ["profile_path"] = path,
            };

            var created = ToJObject(ManageGraphics.HandleCommand(parameters));

            Assert.IsTrue(created.Value<bool>("success"), created.ToString());
            Assert.IsTrue(AssetDatabase.IsValidFolder(folder));
            var profile = AssetDatabase.LoadMainAssetAtPath(path);
            Assert.IsNotNull(profile);
            string folderGuid = AssetDatabase.AssetPathToGUID(folder);
            string profileGuid = AssetDatabase.AssetPathToGUID(path);

            parameters["name"] = "GfxTest_ReusedNestedProfile";
            var reused = ToJObject(ManageGraphics.HandleCommand(parameters));

            Assert.IsTrue(reused.Value<bool>("success"), reused.ToString());
            Assert.AreEqual(folderGuid, AssetDatabase.AssetPathToGUID(folder));
            Assert.AreEqual(profileGuid, AssetDatabase.AssetPathToGUID(path));
            Assert.AreEqual(profile, AssetDatabase.LoadMainAssetAtPath(path));
            UnityEngine.TestTools.LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void VolumeCreate_Global_CreatesVolume()
        {
            RequireVolumeSystem();
            var result = ToJObject(
                ManageGraphics.HandleCommand(
                    new JObject
                    {
                        ["action"] = "volume_create",
                        ["name"] = "GfxTest_Volume",
                        ["is_global"] = true,
                        ["priority"] = 10,
                    }
                )
            );
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.IsTrue(result["data"]["isGlobal"].Value<bool>());
            Assert.AreEqual(10, result["data"]["priority"].Value<int>());
        }

        [Test]
        public void VolumeCreate_WithEffects_AddsEffects()
        {
            RequireVolumeSystem();
            var result = ToJObject(
                ManageGraphics.HandleCommand(
                    new JObject
                    {
                        ["action"] = "volume_create",
                        ["name"] = "GfxTest_VolumeEffects",
                        ["effects"] = new JArray
                        {
                            new JObject { ["type"] = "Bloom", ["intensity"] = 2 },
                            new JObject { ["type"] = "Vignette", ["intensity"] = 0.5 },
                        },
                    }
                )
            );
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var effects = result["data"]["effects"] as JArray;
            Assert.IsNotNull(effects);
            Assert.AreEqual(2, effects.Count);
        }

        [Test]
        public void VolumeCreate_Local_CreatesNonGlobal()
        {
            RequireVolumeSystem();
            var result = ToJObject(
                ManageGraphics.HandleCommand(
                    new JObject
                    {
                        ["action"] = "volume_create",
                        ["name"] = "GfxTest_LocalVol",
                        ["is_global"] = false,
                    }
                )
            );
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.IsFalse(result["data"]["isGlobal"].Value<bool>());
        }

        [Test]
        public void VolumeAddEffect_AddsEffect()
        {
            RequireVolumeSystem();
            CreateTestVolume("GfxTest_AddFx");

            var result = ToJObject(
                ManageGraphics.HandleCommand(
                    new JObject
                    {
                        ["action"] = "volume_add_effect",
                        ["target"] = "GfxTest_AddFx",
                        ["effect"] = "Bloom",
                        ["parameters"] = new JObject { ["intensity"] = 3 },
                    }
                )
            );
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual("Bloom", result["data"]["effect"].ToString());
        }

        [Test]
        public void VolumeAddEffect_Duplicate_ReturnsError()
        {
            RequireVolumeSystem();
            CreateTestVolume("GfxTest_DupFx");
            ManageGraphics.HandleCommand(
                new JObject
                {
                    ["action"] = "volume_add_effect",
                    ["target"] = "GfxTest_DupFx",
                    ["effect"] = "Bloom",
                }
            );

            var result = ToJObject(
                ManageGraphics.HandleCommand(
                    new JObject
                    {
                        ["action"] = "volume_add_effect",
                        ["target"] = "GfxTest_DupFx",
                        ["effect"] = "Bloom",
                    }
                )
            );
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(result["error"].ToString(), Does.Contain("already exists"));
        }

        [Test]
        public void VolumeAddEffect_InvalidEffect_ReturnsError()
        {
            RequireVolumeSystem();
            CreateTestVolume("GfxTest_BadFx");

            var result = ToJObject(
                ManageGraphics.HandleCommand(
                    new JObject
                    {
                        ["action"] = "volume_add_effect",
                        ["target"] = "GfxTest_BadFx",
                        ["effect"] = "FakeEffect",
                    }
                )
            );
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(result["error"].ToString(), Does.Contain("not found"));
        }

        [Test]
        public void VolumeSetEffect_SetsParameters()
        {
            RequireVolumeSystem();
            CreateTestVolume("GfxTest_SetFx");
            ManageGraphics.HandleCommand(
                new JObject
                {
                    ["action"] = "volume_add_effect",
                    ["target"] = "GfxTest_SetFx",
                    ["effect"] = "Bloom",
                }
            );

            var result = ToJObject(
                ManageGraphics.HandleCommand(
                    new JObject
                    {
                        ["action"] = "volume_set_effect",
                        ["target"] = "GfxTest_SetFx",
                        ["effect"] = "Bloom",
                        ["parameters"] = new JObject { ["intensity"] = 5, ["scatter"] = 0.8 },
                    }
                )
            );
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var setParams = result["data"]["set"] as JArray;
            Assert.IsNotNull(setParams);
            Assert.That(setParams.Select(t => t.ToString()), Contains.Item("intensity"));
            Assert.That(setParams.Select(t => t.ToString()), Contains.Item("scatter"));
        }

        [Test]
        public void VolumeSetEffect_InvalidParam_ReportsFailed()
        {
            RequireVolumeSystem();
            CreateTestVolume("GfxTest_BadParam");
            ManageGraphics.HandleCommand(
                new JObject
                {
                    ["action"] = "volume_add_effect",
                    ["target"] = "GfxTest_BadParam",
                    ["effect"] = "Bloom",
                }
            );

            var result = ToJObject(
                ManageGraphics.HandleCommand(
                    new JObject
                    {
                        ["action"] = "volume_set_effect",
                        ["target"] = "GfxTest_BadParam",
                        ["effect"] = "Bloom",
                        ["parameters"] = new JObject { ["nonExistent"] = 42 },
                    }
                )
            );
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.AreEqual("all_failed", result["data"].Value<string>("outcome"));
            var failed = result["data"]["failed"] as JArray;
            Assert.IsNotNull(failed);
            Assert.That(failed.Select(t => t.ToString()), Contains.Item("nonExistent"));
        }

        [TestCase(false, false, "no_changes")]
        [TestCase(false, true, "all_failed")]
        [TestCase(true, false, "applied")]
        [TestCase(true, true, "partial")]
        public void VolumeSetEffect_ReportsAppliedWorkAndPreservesRejectedProfile(bool valid, bool invalid, string outcome)
        {
            RequireVolumeSystem();
            const string name = "GfxTest_ParameterOutcome";
            string profilePath = $"{TempRoot}/ParameterOutcome.asset";
            var created = ToJObject(
                ManageGraphics.HandleCommand(
                    new JObject
                    {
                        ["action"] = "volume_create",
                        ["name"] = name,
                        ["profile_path"] = profilePath,
                    }
                )
            );
            Assert.IsTrue(created.Value<bool>("success"), created.ToString());
            var added = ToJObject(
                ManageGraphics.HandleCommand(
                    new JObject
                    {
                        ["action"] = "volume_add_effect",
                        ["target"] = name,
                        ["effect"] = "Bloom",
                    }
                )
            );
            Assert.IsTrue(added.Value<bool>("success"), added.ToString());
            var profile = AssetDatabase.LoadMainAssetAtPath(profilePath);
            int dirtyBefore = EditorUtility.GetDirtyCount(profile);
            var parameters = new JObject();
            if (valid)
                parameters["intensity"] = 4;
            if (invalid)
                parameters["nonExistent"] = 42;

            var result = ToJObject(
                ManageGraphics.HandleCommand(
                    new JObject
                    {
                        ["action"] = "volume_set_effect",
                        ["target"] = name,
                        ["effect"] = "Bloom",
                        ["parameters"] = parameters,
                    }
                )
            );

            Assert.AreEqual(valid || !invalid, result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(outcome, result["data"].Value<string>("outcome"));
            Assert.AreEqual(valid ? 1 : 0, ((JArray)result["data"]["set"]).Count);
            Assert.AreEqual(invalid ? 1 : 0, ((JArray)result["data"]["failed"]).Count);
            if (!valid)
                Assert.AreEqual(dirtyBefore, EditorUtility.GetDirtyCount(profile));
        }

        [Test]
        public void VolumeRemoveEffect_RemovesEffect()
        {
            RequireVolumeSystem();
            CreateTestVolume("GfxTest_RmFx");
            ManageGraphics.HandleCommand(
                new JObject
                {
                    ["action"] = "volume_add_effect",
                    ["target"] = "GfxTest_RmFx",
                    ["effect"] = "Vignette",
                }
            );

            var result = ToJObject(
                ManageGraphics.HandleCommand(
                    new JObject
                    {
                        ["action"] = "volume_remove_effect",
                        ["target"] = "GfxTest_RmFx",
                        ["effect"] = "Vignette",
                    }
                )
            );
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());

            // Verify it's gone
            var info = ToJObject(ManageGraphics.HandleCommand(new JObject { ["action"] = "volume_get_info", ["target"] = "GfxTest_RmFx" }));
            var effects = info["data"]["effects"] as JArray;
            Assert.IsNotNull(effects);
            Assert.AreEqual(0, effects.Count);
        }

        [Test]
        public void VolumeRemoveEffect_NonExistent_ReturnsError()
        {
            RequireVolumeSystem();
            CreateTestVolume("GfxTest_RmMissing");

            var result = ToJObject(
                ManageGraphics.HandleCommand(
                    new JObject
                    {
                        ["action"] = "volume_remove_effect",
                        ["target"] = "GfxTest_RmMissing",
                        ["effect"] = "DepthOfField",
                    }
                )
            );
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(result["error"].ToString(), Does.Contain("not found"));
        }

        [Test]
        public void VolumeGetInfo_ReturnsEffectList()
        {
            RequireVolumeSystem();
            CreateTestVolume("GfxTest_Info");
            ManageGraphics.HandleCommand(
                new JObject
                {
                    ["action"] = "volume_add_effect",
                    ["target"] = "GfxTest_Info",
                    ["effect"] = "Bloom",
                }
            );

            var result = ToJObject(ManageGraphics.HandleCommand(new JObject { ["action"] = "volume_get_info", ["target"] = "GfxTest_Info" }));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var data = result["data"];
            Assert.AreEqual("GfxTest_Info", data["name"].ToString());
            var effects = data["effects"] as JArray;
            Assert.IsNotNull(effects);
            Assert.AreEqual(1, effects.Count);
            Assert.AreEqual("Bloom", effects[0]["type"].ToString());
        }

        [Test]
        public void VolumeGetInfo_NonExistentTarget_ReturnsError()
        {
            RequireVolumeSystem();
            var result = ToJObject(ManageGraphics.HandleCommand(new JObject { ["action"] = "volume_get_info", ["target"] = "NonExistentVolume" }));
            Assert.IsFalse(result.Value<bool>("success"));
        }

        [Test]
        public void VolumeSetProperties_UpdatesWeightAndPriority()
        {
            RequireVolumeSystem();
            CreateTestVolume("GfxTest_Props");

            var result = ToJObject(
                ManageGraphics.HandleCommand(
                    new JObject
                    {
                        ["action"] = "volume_set_properties",
                        ["target"] = "GfxTest_Props",
                        ["properties"] = new JObject { ["weight"] = 0.5, ["priority"] = 20 },
                    }
                )
            );
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var changed = result["data"]["changed"] as JArray;
            Assert.IsNotNull(changed);
            Assert.That(changed.Select(t => t.ToString()), Contains.Item("weight"));
            Assert.That(changed.Select(t => t.ToString()), Contains.Item("priority"));

            // Verify via get_info
            var info = ToJObject(ManageGraphics.HandleCommand(new JObject { ["action"] = "volume_get_info", ["target"] = "GfxTest_Props" }));
            Assert.AreEqual(0.5f, info["data"]["weight"].Value<float>(), 0.01f);
            Assert.AreEqual(20f, info["data"]["priority"].Value<float>(), 0.01f);
        }

        [TestCase("priority", false)]
        [TestCase("priority", true)]
        [TestCase("is_global", false)]
        [TestCase("is_global", true)]
        [TestCase("blend_distance", false)]
        [TestCase("blend_distance", true)]
        public void VolumeSetProperties_InvalidLaterScalarPreservesAllPropertiesAndDirtyState(string invalidProperty, bool nested)
        {
            RequireVolumeSystem();
            const string name = "GfxTest_RejectedProps";
            CreateTestVolume(name);
            var go = GameObject.Find(name);
            var volume = go.GetComponent(GraphicsHelpers.VolumeType);
            string before = EditorJsonUtility.ToJson(volume);
            int dirtyBefore = EditorUtility.GetDirtyCount(volume);
            bool sceneDirtyBefore = go.scene.isDirty;
            var values = new JObject
            {
                ["weight"] = 0.25f,
                ["priority"] = 2.5f,
                ["is_global"] = false,
                ["blend_distance"] = 3.75f,
            };
            values[invalidProperty] = "bad";
            var request = nested ? new JObject { ["properties"] = values } : values;
            request["action"] = "volume_set_properties";
            request["target"] = name;

            var result = ToJObject(ManageGraphics.HandleCommand(request));

            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains(invalidProperty, result.Value<string>("error"));
            Assert.AreEqual(before, EditorJsonUtility.ToJson(volume));
            Assert.AreEqual(dirtyBefore, EditorUtility.GetDirtyCount(volume));
            Assert.AreEqual(sceneDirtyBefore, go.scene.isDirty);
            UnityEngine.TestTools.LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void VolumeSetProperties_RejectsUnknownKeyBeforeSettingKnownKey()
        {
            RequireVolumeSystem();
            const string name = "GfxTest_UnknownProp";
            CreateTestVolume(name);
            var request = new JObject { ["action"] = "volume_get_info", ["target"] = name };
            var before = ToJObject(ManageGraphics.HandleCommand(request))["data"]["priority"];
            var update = new JObject
            {
                ["action"] = "volume_set_properties",
                ["target"] = name,
                ["properties"] = JObject.Parse("{priority:4,weigth:0}"),
            };
            var result = ToJObject(ManageGraphics.HandleCommand(update));
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("weigth", result.Value<string>("error"));
            Assert.AreEqual(before, ToJObject(ManageGraphics.HandleCommand(request))["data"]["priority"]);
            Assert.IsNull(update["priority"]);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void VolumeSetProperties_NullNumericValuesSkipAndNullBooleanSetsFalse(bool nested)
        {
            RequireVolumeSystem();
            const string name = "GfxTest_NullProps";
            CreateTestVolume(name);
            var original = ToJObject(ManageGraphics.HandleCommand(new JObject { ["action"] = "volume_get_info", ["target"] = name }));
            var values = new JObject
            {
                ["weight"] = JValue.CreateNull(),
                ["priority"] = 2.5f,
                ["is_global"] = JValue.CreateNull(),
                ["blend_distance"] = JValue.CreateNull(),
            };
            var request = nested ? new JObject { ["properties"] = values } : values;
            request["action"] = "volume_set_properties";
            request["target"] = name;

            var result = ToJObject(ManageGraphics.HandleCommand(request));

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            CollectionAssert.AreEqual(new[] { "priority", "isGlobal" }, result["data"]["changed"].Values<string>().ToArray());
            var info = ToJObject(ManageGraphics.HandleCommand(new JObject { ["action"] = "volume_get_info", ["target"] = name }));
            Assert.AreEqual(original["data"]["weight"], info["data"]["weight"]);
            Assert.AreEqual(2.5f, info["data"]["priority"].Value<float>());
            Assert.IsFalse(info["data"]["is_global"].Value<bool>());
            Assert.AreEqual(original["data"]["blend_distance"], info["data"]["blend_distance"]);
            UnityEngine.TestTools.LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void VolumeListEffects_ReturnsAvailableTypes()
        {
            RequireVolumeSystem();
            var result = ToJObject(ManageGraphics.HandleCommand(new JObject { ["action"] = "volume_list_effects" }));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var effects = result["data"]["effects"] as JArray;
            Assert.IsNotNull(effects);
            Assert.Greater(effects.Count, 0);
            Assert.IsNotNull(effects[0]["name"]);
        }

        [Test]
        public void VolumeCreateProfile_NewNestedFolders_DuplicateRefusalPreservesOutput()
        {
            RequireVolumeSystem();
            string folder = $"{TempRoot}/Created/Nested";
            string path = $"{folder}/Profile.asset";
            var parameters = new JObject { ["action"] = "volume_create_profile", ["path"] = path };
            var created = ToJObject(ManageGraphics.HandleCommand(parameters));

            Assert.IsTrue(created.Value<bool>("success"), created.ToString());
            Assert.IsTrue(AssetDatabase.IsValidFolder(folder));
            var profile = AssetDatabase.LoadMainAssetAtPath(path);
            Assert.IsNotNull(profile);
            string folderGuid = AssetDatabase.AssetPathToGUID(folder);
            string profileGuid = AssetDatabase.AssetPathToGUID(path);

            var refused = ToJObject(ManageGraphics.HandleCommand(parameters));

            Assert.IsFalse(refused.Value<bool>("success"));
            Assert.That(refused["error"].ToString(), Does.Contain("already exists"));
            Assert.AreEqual(folderGuid, AssetDatabase.AssetPathToGUID(folder));
            Assert.AreEqual(profileGuid, AssetDatabase.AssetPathToGUID(path));
            Assert.AreEqual(profile, AssetDatabase.LoadMainAssetAtPath(path));
            UnityEngine.TestTools.LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void VolumeCreateProfile_CreatesAsset()
        {
            RequireVolumeSystem();
            string path = $"{TempRoot}/TestProfile";
            var result = ToJObject(ManageGraphics.HandleCommand(new JObject { ["action"] = "volume_create_profile", ["path"] = path }));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());

            string fullPath = result["data"]["path"].ToString();
            Assert.IsTrue(fullPath.EndsWith(".asset"));
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(fullPath));
        }

        // =====================================================================
        // Bake Actions
        // =====================================================================

        [Test]
        public void BakeGetSettings_ReturnsLightmapperInfo()
        {
            var result = ToJObject(ManageGraphics.HandleCommand(new JObject { ["action"] = "bake_get_settings" }));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var data = result["data"];
            Assert.IsNotNull(data["lightmapper"]);
            Assert.IsNotNull(data["lightmapResolution"]);
        }

        [Test]
        public void BakeSetSettings_ChangesAndRestores()
        {
            // Read original
            var original = ToJObject(ManageGraphics.HandleCommand(new JObject { ["action"] = "bake_get_settings" }));
            int origResolution = original["data"]["lightmapResolution"].Value<int>();

            // Change
            var result = ToJObject(
                ManageGraphics.HandleCommand(
                    new JObject
                    {
                        ["action"] = "bake_set_settings",
                        ["settings"] = new JObject { ["lightmapResolution"] = 20 },
                    }
                )
            );
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var changed = result["data"]["changed"] as JArray;
            Assert.That(changed.Select(t => t.ToString()), Contains.Item("lightmapResolution"));

            // Verify
            var verify = ToJObject(ManageGraphics.HandleCommand(new JObject { ["action"] = "bake_get_settings" }));
            Assert.AreEqual(20, verify["data"]["lightmapResolution"].Value<int>());

            // Restore
            ManageGraphics.HandleCommand(
                new JObject
                {
                    ["action"] = "bake_set_settings",
                    ["settings"] = new JObject { ["lightmapResolution"] = origResolution },
                }
            );
        }

        [Test]
        public void BakeStatus_ReportsNotRunning()
        {
            var result = ToJObject(ManageGraphics.HandleCommand(new JObject { ["action"] = "bake_status" }));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.IsNotNull(result["data"]["isRunning"]);
        }

        [Test]
        public void BakeClear_Succeeds()
        {
            var result = ToJObject(ManageGraphics.HandleCommand(new JObject { ["action"] = "bake_clear" }));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
        }

        [Test]
        public void BakeCreateReflectionProbe_CreatesProbe()
        {
            var result = ToJObject(
                ManageGraphics.HandleCommand(
                    new JObject
                    {
                        ["action"] = "bake_create_reflection_probe",
                        ["name"] = "GfxTest_ReflProbe",
                        ["position"] = new JArray(0, 1, 0),
                        ["size"] = new JArray(10, 10, 10),
                        ["resolution"] = 128,
                    }
                )
            );
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var go = GameObject.Find("GfxTest_ReflProbe");
            Assert.IsNotNull(go);
            Assert.IsNotNull(go.GetComponent<ReflectionProbe>());
        }

        [Test]
        public void BakeCreateLightProbeGroup_CreatesGrid()
        {
            var result = ToJObject(
                ManageGraphics.HandleCommand(
                    new JObject
                    {
                        ["action"] = "bake_create_light_probe_group",
                        ["name"] = "GfxTest_LPGroup",
                        ["position"] = new JArray(0, 0, 0),
                        ["grid_size"] = new JArray(2, 2, 2),
                        ["spacing"] = 2,
                    }
                )
            );
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(8, result["data"]["probeCount"].Value<int>());
            var go = GameObject.Find("GfxTest_LPGroup");
            Assert.IsNotNull(go);
            Assert.IsNotNull(go.GetComponent<LightProbeGroup>());
        }

        [Test]
        public void BakeSetProbePositions_SetsPositions()
        {
            ManageGraphics.HandleCommand(
                new JObject
                {
                    ["action"] = "bake_create_light_probe_group",
                    ["name"] = "GfxTest_LPPos",
                    ["grid_size"] = new JArray(1, 1, 1),
                }
            );

            var result = ToJObject(
                ManageGraphics.HandleCommand(
                    new JObject
                    {
                        ["action"] = "bake_set_probe_positions",
                        ["target"] = "GfxTest_LPPos",
                        ["positions"] = new JArray { new JArray(0, 0, 0), new JArray(1, 0, 0), new JArray(0, 1, 0) },
                    }
                )
            );
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(3, result["data"]["probeCount"].Value<int>());
        }

        [Test]
        public void BakeSetProbePositions_WrongComponent_ReturnsError()
        {
            var go = new GameObject("GfxTest_NoProbe");
            var result = ToJObject(
                ManageGraphics.HandleCommand(
                    new JObject
                    {
                        ["action"] = "bake_set_probe_positions",
                        ["target"] = "GfxTest_NoProbe",
                        ["positions"] = new JArray { new JArray(0, 0, 0) },
                    }
                )
            );
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(result["error"].ToString(), Does.Contain("LightProbeGroup"));
        }

        // =====================================================================
        // Stats Actions
        // =====================================================================

        [UnityTest]
        public IEnumerator StatsGet_ReturnsCounters()
        {
            var pending = (Task<object>)ManageGraphics.HandleCommand(new JObject { ["action"] = "stats_get" });
            while (!pending.IsCompleted)
                yield return null;
            var result = ToJObject(pending.GetAwaiter().GetResult());
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.IsNotNull(result["data"]["draw_calls"]);
            Assert.IsNotNull(result["data"]["batches"]);
            Assert.IsNotNull(result["data"]["triangles"]);
        }

        [TestCase("Bogus", false)]
        [TestCase("", false)]
        [TestCase("paRTicles", true)]
        public void StatsListCounters_DoesNotSubstituteRender(string category, bool accepted)
        {
            var result = ToJObject(ManageGraphics.HandleCommand(new JObject { ["action"] = "stats_list_counters", ["category"] = category }));
            Assert.AreEqual(accepted, result.Value<bool>("success"), result.ToString());
            if (accepted)
                StringAssert.Contains(Unity.Profiling.ProfilerCategory.Particles.Name, result.Value<string>("message"));
            else
                StringAssert.Contains("category", result.Value<string>("error"));
        }

        [Test]
        public void StatsListCounters_ReturnsList()
        {
            var result = ToJObject(ManageGraphics.HandleCommand(new JObject { ["action"] = "stats_list_counters" }));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var counters = result["data"]["counters"] as JArray;
            Assert.IsNotNull(counters);
            Assert.Greater(counters.Count, 0);
        }

        [Test]
        public void StatsGetMemory_ReturnsMemoryInfo()
        {
            var result = ToJObject(ManageGraphics.HandleCommand(new JObject { ["action"] = "stats_get_memory" }));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.IsNotNull(result["data"]["totalAllocatedMB"]);
            Assert.IsNotNull(result["data"]["graphicsDriverMB"]);
        }

        [TestCase("Wireframe")]
        [TestCase("wireframe")]
        [TestCase("1")]
        [TestCase("Normal")]
        [TestCase("-1")]
        public void StatsSetSceneDebug_ValidMode_Succeeds(string mode)
        {
            var result = ToJObject(ManageGraphics.HandleCommand(new JObject { ["action"] = "stats_set_scene_debug", ["mode"] = mode }));
            if (_hasSceneView)
                Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            else
                Assert.IsFalse(result.Value<bool>("success"));
        }

        [Test]
        public void StatsSetSceneDebug_InvalidMode_ReturnsError()
        {
            var result = ToJObject(ManageGraphics.HandleCommand(new JObject { ["action"] = "stats_set_scene_debug", ["mode"] = "InvalidMode" }));
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(result["error"].ToString(), Does.Contain("Valid:"));
        }

        [TestCase("999")]
        [TestCase("-2")]
        [TestCase("2147483647")]
        [TestCase("UserDefined")]
        [TestCase("-2147483648")]
        [TestCase("Baked")]
        public void StatsSetSceneDebug_UnavailableModeRejectsWithoutChangingViewOrLogging(string mode)
        {
            var sceneView = UnityEditor.SceneView.lastActiveSceneView;
            var previousMode = sceneView != null ? sceneView.cameraMode : default;

            var result = ToJObject(ManageGraphics.HandleCommand(new JObject { ["action"] = "stats_set_scene_debug", ["mode"] = mode }));

            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains($"'{mode}'", result.Value<string>("error"));
            StringAssert.DoesNotContain("Error in action", result.Value<string>("error"));
            if (sceneView != null)
                Assert.AreEqual(previousMode, sceneView.cameraMode);
            UnityEngine.TestTools.LogAssert.NoUnexpectedReceived();
        }

        // =====================================================================
        // Pipeline Actions
        // =====================================================================

        [Test]
        public void PipelineGetInfo_ReturnsPipelineName()
        {
            var result = ToJObject(ManageGraphics.HandleCommand(new JObject { ["action"] = "pipeline_get_info" }));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.IsNotNull(result["data"]["pipelineName"]);
            Assert.IsNotNull(result["data"]["qualityLevelName"]);
        }

        [Test]
        public void PipelineGetSettings_ReturnsSettings()
        {
            using var pipeline = OwnedUrpPipeline.Create();
            var result = ToJObject(ManageGraphics.HandleCommand(new JObject { ["action"] = "pipeline_get_settings" }));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(pipeline.AssetPath, result["data"]["assetPath"].ToString());
            var settings = result["data"]["settings"];
            Assert.IsNotNull(settings);
            Assert.IsNotNull(settings["renderScale"]);
        }

        [Test]
        public void PipelineSetQuality_InvalidLevel_ReturnsError()
        {
            int originalLevel = QualitySettings.GetQualityLevel();
            var originalPipeline = QualitySettings.renderPipeline;
            var originalActivePipeline = GraphicsSettings.currentRenderPipeline;
            var result = ToJObject(ManageGraphics.HandleCommand(new JObject { ["action"] = "pipeline_set_quality", ["level"] = "NonExistentLevel" }));
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(result["error"].ToString(), Does.Contain("level"));
            Assert.That(result["error"].ToString(), Does.Contain("Invalid quality level"));
            Assert.AreEqual(originalLevel, QualitySettings.GetQualityLevel());
            Assert.IsTrue(QualitySettings.renderPipeline == originalPipeline);
            Assert.IsTrue(GraphicsSettings.currentRenderPipeline == originalActivePipeline);
            UnityEngine.TestTools.LogAssert.NoUnexpectedReceived();
        }

        // =====================================================================
        // Renderer Feature Actions (URP only)
        // =====================================================================

        [Test]
        public void FeatureList_ReturnsFeatures()
        {
            using var pipeline = OwnedUrpPipeline.Create();
            var result = ToJObject(ManageGraphics.HandleCommand(new JObject { ["action"] = "feature_list" }));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.IsNotNull(result["data"]["features"]);
            Assert.IsNotNull(result["data"]["rendererDataName"]);
            Assert.AreEqual(pipeline.RendererName, result["data"]["rendererDataName"].ToString());
            Assert.AreEqual(0, ((JArray)result["data"]["features"]).Count);
        }

        [Test]
        public void FeatureAdd_InvalidType_ReturnsError()
        {
            using var pipeline = OwnedUrpPipeline.Create();
            var result = ToJObject(ManageGraphics.HandleCommand(new JObject { ["action"] = "feature_add", ["type"] = "NonExistentFeature" }));
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(result["error"].ToString(), Does.Contain("not found"));
            Assert.That(result["error"].ToString(), Does.Contain("Available:"));
        }

        [TestCase("unique")]
        [TestCase("duplicate")]
        [TestCase("foreign")]
        public void FeatureRemovePreservesPersistentOwnershipAndUndo(string ownership)
        {
            using var pipeline = OwnedUrpPipeline.Create();
            var featureType = Type.GetType("UnityEngine.Rendering.Universal.RenderObjects, Unity.RenderPipelines.Universal.Runtime");
            Assert.IsNotNull(featureType, "The URP persistence fixture requires its built-in RenderObjects feature.");
            var feature = ScriptableObject.CreateInstance(featureType);
            feature.name = "PersistentOwnershipFeature";
            ScriptableObject owner = pipeline.Renderer;
            string ownerPath = AssetDatabase.GetAssetPath(owner);
            if (ownership == "foreign")
            {
                owner = ScriptableObject.CreateInstance(pipeline.Renderer.GetType());
                ownerPath = pipeline.Root + "/ForeignRenderer.asset";
                AssetDatabase.CreateAsset(owner, ownerPath);
            }
            AssetDatabase.AddObjectToAsset(feature, owner);
            using (var serialized = new SerializedObject(pipeline.Renderer))
            {
                var slots = serialized.FindProperty("m_RendererFeatures");
                var map = serialized.FindProperty("m_RendererFeatureMap");
                int count = ownership == "duplicate" ? 2 : 1;
                slots.arraySize = count;
                map.arraySize = count;
                Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(feature, out string _, out long localId));
                for (int i = 0; i < count; i++)
                {
                    slots.GetArrayElementAtIndex(i).objectReferenceValue = feature;
                    map.GetArrayElementAtIndex(i).longValue = localId;
                }
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }
            EditorUtility.SetDirty(owner);
            EditorUtility.SetDirty(pipeline.Renderer);
            AssetDatabase.SaveAssets();
            Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(feature, out string guid, out long id));
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            try
            {
                var response = ToJObject(ManageGraphics.HandleCommand(new JObject { ["action"] = "feature_remove", ["index"] = 0 }));
                Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                Undo.FlushUndoRecordObjects();
                Undo.CollapseUndoOperations(group);
                AssertFeatureSlots(pipeline.Renderer, ownership == "duplicate" ? 1 : 0, guid, id);
                if (ownership != "unique")
                    AssertPersistentFeature(ownerPath, guid, id);
                else
                    Assert.IsFalse(AssetDatabase.LoadAllAssetsAtPath(ownerPath).Any(value => value != null && value.name == "PersistentOwnershipFeature"));

                Undo.PerformUndo();
                AssertFeatureSlots(pipeline.Renderer, ownership == "duplicate" ? 2 : 1, guid, id);
                AssetDatabase.SaveAssets();
                AssetDatabase.ImportAsset(ownerPath, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
                AssertFeatureSlots(pipeline.Renderer, ownership == "duplicate" ? 2 : 1, guid, id);
                AssertPersistentFeature(ownerPath, guid, id);
                Undo.PerformRedo();
                AssertFeatureSlots(pipeline.Renderer, ownership == "duplicate" ? 1 : 0, guid, id);
                AssetDatabase.SaveAssets();
                AssetDatabase.ImportAsset(ownerPath, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
                string rendererPath = AssetDatabase.GetAssetPath(pipeline.Renderer);
                AssetDatabase.ImportAsset(rendererPath, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
                AssertFeatureSlots(AssetDatabase.LoadAssetAtPath<ScriptableObject>(rendererPath), ownership == "duplicate" ? 1 : 0, guid, id);
                if (ownership != "unique")
                    AssertPersistentFeature(ownerPath, guid, id);
            }
            finally
            {
                Undo.ClearUndo(pipeline.Renderer);
                if (feature != null)
                {
                    Undo.ClearUndo(feature);
                    if (!EditorUtility.IsPersistent(feature))
                        UnityEngine.Object.DestroyImmediate(feature);
                }
            }
        }

        private static void AssertFeatureSlots(ScriptableObject renderer, int count, string guid, long id)
        {
            using var serialized = new SerializedObject(renderer);
            var slots = serialized.FindProperty("m_RendererFeatures");
            Assert.AreEqual(count, slots.arraySize);
            Assert.AreEqual(count, serialized.FindProperty("m_RendererFeatureMap").arraySize);
            for (int i = 0; i < count; i++)
                AssertAssetIdentity(slots.GetArrayElementAtIndex(i).objectReferenceValue, guid, id);
        }

        private static void AssertPersistentFeature(string path, string guid, long id)
        {
            var feature = AssetDatabase.LoadAllAssetsAtPath(path).SingleOrDefault(value => value != null && value.name == "PersistentOwnershipFeature");
            Assert.IsNotNull(feature, "The feature must remain a subasset of its original owner.");
            Assert.IsTrue(AssetDatabase.IsSubAsset(feature));
            AssertAssetIdentity(feature, guid, id);
        }

        private static void AssertAssetIdentity(UnityEngine.Object value, string guid, long id)
        {
            Assert.IsNotNull(value);
            Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(value, out string actualGuid, out long actualId));
            Assert.AreEqual(guid, actualGuid);
            Assert.AreEqual(id, actualId);
        }

        // =====================================================================
        // Helpers
        // =====================================================================

        private sealed class OwnedUrpPipeline : IDisposable
        {
            private readonly PropertyInfo _graphicsPipelineProperty;
            private readonly RenderPipelineAsset _originalGraphicsPipeline;
            private readonly RenderPipelineAsset _originalQualityPipeline;
            private readonly int _originalQualityLevel;
            private string _root;
            private string _rootGuid;
            private ScriptableObject _renderer;
            private RenderPipelineAsset _pipeline;
            private bool _qualityPipelineAssigned;
            private bool _disposed;

            public string AssetPath => _root + "/Pipeline.asset";
            public string RendererName => _renderer.name;
            public ScriptableObject Renderer => _renderer;
            public string Root => _root;

            private OwnedUrpPipeline()
            {
                // Keep the test assembly independent of optional URP assemblies and the
                // defaultRenderPipeline API rename in newer Editors.
                _graphicsPipelineProperty = typeof(GraphicsSettings).GetProperty("defaultRenderPipeline", BindingFlags.Public | BindingFlags.Static)
                    ?? typeof(GraphicsSettings).GetProperty("renderPipelineAsset", BindingFlags.Public | BindingFlags.Static);
                Assert.IsNotNull(_graphicsPipelineProperty, "The Editor must expose its default render pipeline asset.");
                _originalGraphicsPipeline = (RenderPipelineAsset)_graphicsPipelineProperty.GetValue(null);
                _originalQualityPipeline = QualitySettings.renderPipeline;
                _originalQualityLevel = QualitySettings.GetQualityLevel();
            }

            public static OwnedUrpPipeline Create()
            {
                var pipelineType = Type.GetType("UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset, Unity.RenderPipelines.Universal.Runtime");
                var rendererType = Type.GetType("UnityEngine.Rendering.Universal.UniversalRendererData, Unity.RenderPipelines.Universal.Runtime");
                if (pipelineType == null || rendererType == null)
                    Assert.Ignore("The optional URP package is not installed — skipping owned URP fixture.");

                var owned = new OwnedUrpPipeline();
                try
                {
                    owned._root = "Assets/__McpGraphicsUrp_" + Guid.NewGuid().ToString("N");
                    Assert.IsFalse(AssetDatabase.IsValidFolder(owned._root));
                    owned._rootGuid = AssetDatabase.CreateFolder("Assets", owned._root.Substring("Assets/".Length));
                    Assert.IsNotEmpty(owned._rootGuid);
                    Assert.AreEqual(owned._root, AssetDatabase.GUIDToAssetPath(owned._rootGuid));

                    owned._renderer = ScriptableObject.CreateInstance(rendererType);
                    owned._renderer.name = "OwnedGraphicsRenderer";
                    AssetDatabase.CreateAsset(owned._renderer, owned._root + "/Renderer.asset");
                    Assert.IsTrue(EditorUtility.IsPersistent(owned._renderer));
                    var create = pipelineType
                        .GetMethods(BindingFlags.Public | BindingFlags.Static)
                        .SingleOrDefault(method =>
                            method.Name == "Create"
                            && method.ReturnType == pipelineType
                            && method.GetParameters().Length == 1
                            && method.GetParameters()[0].ParameterType.IsInstanceOfType(owned._renderer)
                        );
                    Assert.IsNotNull(create, "Installed URP must expose Create(ScriptableRendererData).");
                    owned._pipeline = (RenderPipelineAsset)create.Invoke(null, new object[] { owned._renderer });
                    owned._pipeline.name = "OwnedGraphicsPipeline";
                    AssetDatabase.CreateAsset(owned._pipeline, owned.AssetPath);
                    Assert.IsTrue(EditorUtility.IsPersistent(owned._pipeline));
                    using (var serialized = new SerializedObject(owned._pipeline))
                    {
                        var renderers = serialized.FindProperty("m_RendererDataList");
                        Assert.IsNotNull(renderers);
                        Assert.AreEqual(1, renderers.arraySize);
                        Assert.IsTrue(renderers.GetArrayElementAtIndex(0).objectReferenceValue == owned._renderer);
                    }

                    // A synchronous API test needs only the current quality override; it
                    // does not render a frame or initialize URP global project settings.
                    owned._qualityPipelineAssigned = true;
                    QualitySettings.renderPipeline = owned._pipeline;
                    Assert.IsTrue(GraphicsSettings.currentRenderPipeline == owned._pipeline);
                    return owned;
                }
                catch
                {
                    owned.Dispose();
                    throw;
                }
            }

            public void Dispose()
            {
                if (_disposed)
                    return;
                _disposed = true;
                if (_qualityPipelineAssigned)
                {
                    if (QualitySettings.GetQualityLevel() != _originalQualityLevel)
                        QualitySettings.SetQualityLevel(_originalQualityLevel, false);
                    QualitySettings.renderPipeline = _originalQualityPipeline;
                    if ((RenderPipelineAsset)_graphicsPipelineProperty.GetValue(null) != _originalGraphicsPipeline)
                        _graphicsPipelineProperty.SetValue(null, _originalGraphicsPipeline);
                    Assert.AreEqual(_originalQualityLevel, QualitySettings.GetQualityLevel());
                    Assert.IsTrue(QualitySettings.renderPipeline == _originalQualityPipeline);
                    Assert.IsTrue((RenderPipelineAsset)_graphicsPipelineProperty.GetValue(null) == _originalGraphicsPipeline);
                }

                if (!string.IsNullOrEmpty(_rootGuid))
                {
                    Assert.That(_root, Does.StartWith("Assets/__McpGraphicsUrp_"));
                    Assert.AreEqual(_root, AssetDatabase.GUIDToAssetPath(_rootGuid));
                    Assert.AreEqual(_rootGuid, AssetDatabase.AssetPathToGUID(_root));
                    Assert.IsTrue(AssetDatabase.DeleteAsset(_root));
                }
                if (_pipeline != null && !EditorUtility.IsPersistent(_pipeline))
                    UnityEngine.Object.DestroyImmediate(_pipeline);
                if (_renderer != null && !EditorUtility.IsPersistent(_renderer))
                    UnityEngine.Object.DestroyImmediate(_renderer);
            }
        }

        private void CreateTestVolume(string name)
        {
            ManageGraphics.HandleCommand(new JObject { ["action"] = "volume_create", ["name"] = name });
        }
    }
}

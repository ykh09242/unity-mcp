using System;
using System.Collections;
using System.Reflection;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Editor.Tools.Build;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Build;

namespace MCPForUnityTests.EditMode.Tools
{
    public class BuildCommandContractTests
    {
        [TestCase("manage_build")]
        [TestCase("manage_packages")]
        public void AmbiguousJobStatusCannotSelectTheActiveJob(string tool)
        {
            foreach (
                var request in new[]
                {
                    new JObject { ["action"] = "status", ["jobId"] = " " },
                    new JObject
                    {
                        ["action"] = "status",
                        ["job_id"] = null,
                        ["jobId"] = "A",
                    },
                    new JObject
                    {
                        ["action"] = "status",
                        ["job_id"] = "A",
                        ["jobId"] = "B",
                    },
                }
            )
            {
                object response = tool == "manage_build" ? ManageBuild.HandleCommand(request) : ManagePackages.HandleCommand(request);
                var value = JObject.FromObject(response);
                Assert.IsFalse(value.Value<bool>("success"));
                StringAssert.Contains("job_id", value.ToString());
            }
        }

        [TestCase("dry_run")]
        [TestCase("dryRun")]
        public void DryRunCannotChangeSettingsThroughBatchOrDirectCalls(string key)
        {
            string original = PlayerSettings.productName;
            CommandRegistry.Initialize();
            using var consent = new MCPForUnityTests.Editor.Services.ScopedConsentTestState("batch_execute", "manage_build");
            try
            {
                var p = new JObject
                {
                    ["action"] = "settings",
                    ["property"] = "product_name",
                    ["value"] = "Simulation",
                    [key] = true,
                };
                Assert.IsFalse(JObject.FromObject(ManageBuild.HandleCommand(p)).Value<bool>("success"));
                var batch = BatchExecute
                    .HandleCommand(new JObject { ["commands"] = new JArray(new JObject { ["tool"] = "manage_build", ["params"] = p }) })
                    .GetAwaiter()
                    .GetResult();
                Assert.IsFalse(JObject.FromObject(batch).Value<bool>("success"));
                Assert.AreEqual(original, PlayerSettings.productName);
            }
            finally
            {
                if (PlayerSettings.productName != original)
                    PlayerSettings.productName = original;
            }
        }

        [TestCase("expected_plan_sha256")]
        [TestCase("expectedPlanSha256")]
        public void HashCannotBeSilentlyDropped(string key)
        {
            var request = new JObject { ["action"] = "build", [key] = new string('a', 64) };
            StringAssert.Contains("build_from_plan", ManageBuild.GuardError(request, "build"));
            Assert.IsNull(ManageBuild.GuardError(request, "build_from_plan"));
        }

        [Test]
        public void MobileServerIsRefusedBeforeAnyPlatformOrPlayerSettingChanges()
        {
            var before = EditorUserBuildSettings.activeBuildTarget;
            var desktop = EditorUserBuildSettings.standaloneBuildSubtarget;
            string originalProduct = PlayerSettings.productName;
            foreach (string action in new[] { "platform", "settings" })
            {
                var request = new JObject
                {
                    ["action"] = action,
                    ["target"] = "android",
                    ["subtarget"] = "server",
                };
                if (action == "settings")
                {
                    request["property"] = "product_name";
                    request["value"] = PlayerSettings.productName + "_Rejected";
                }
                var result = JObject.FromObject(ManageBuild.HandleCommand(request));
                Assert.IsFalse(result.Value<bool>("success"), result.ToString());
                StringAssert.Contains("Standalone", result.ToString());
                Assert.AreEqual(originalProduct, PlayerSettings.productName);
                Assert.AreEqual(before, EditorUserBuildSettings.activeBuildTarget);
                Assert.AreEqual(desktop, EditorUserBuildSettings.standaloneBuildSubtarget);
            }
            Assert.IsNull(BuildTargetMapping.TryResolveNamedBuildTarget("windows64", (int)StandaloneBuildSubtarget.Server, out var server));
            Assert.AreEqual(NamedBuildTarget.Server, server);
        }

        [Test]
        public void ServerDefineWritePreservesStandalonePlayerSettings()
        {
            var player = NamedBuildTarget.Standalone;
            var server = NamedBuildTarget.Server;
            string beforePlayer = PlayerSettings.GetScriptingDefineSymbols(player);
            string beforeServer = PlayerSettings.GetScriptingDefineSymbols(server);
            string value = string.IsNullOrEmpty(beforeServer) ? "MCP_TEST_SERVER_DEFINE" : beforeServer + ";MCP_TEST_SERVER_DEFINE";
            try
            {
                var request = new JObject
                {
                    ["action"] = "settings",
                    ["target"] = "windows64",
                    ["subtarget"] = "server",
                    ["property"] = "defines",
                    ["value"] = value,
                };
                var result = JObject.FromObject(ManageBuild.HandleCommand(request));
                Assert.IsTrue(result.Value<bool>("success"), result.ToString());
                StringAssert.Contains("MCP_TEST_SERVER_DEFINE", PlayerSettings.GetScriptingDefineSymbols(server));
                Assert.AreEqual(beforePlayer, PlayerSettings.GetScriptingDefineSymbols(player));
                foreach (var property in new[] { "bundle_id", "scripting_backend", "architecture" })
                {
                    request.Remove("value");
                    request["property"] = property;
                    var read = JObject.FromObject(ManageBuild.HandleCommand(request));
                    Assert.IsTrue(read.Value<bool>("success"), read.ToString());
                    Assert.AreEqual(
                        JObject.FromObject(BuildSettingsHelper.ReadProperty(property, server))["value"].ToString(),
                        read["data"]["value"].ToString()
                    );
                }
            }
            finally
            {
                PlayerSettings.SetScriptingDefineSymbols(server, beforeServer);
            }
        }

        [Test]
        public void SceneReplacementValidatesEveryPathBeforeChangingContentsOrFlags()
        {
            const string fixture = "Assets/Tests/EditMode/Tools/UIEditingEmptyScene.unity";
            var previous = EditorBuildSettings.scenes;
            try
            {
                Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<SceneAsset>(fixture));
                var registered = new EditorBuildSettingsScene(fixture, false);
                EditorBuildSettings.scenes = new[] { registered };
                var replacements = new JToken[]
                {
                    new JValue(", ,"),
                    new JValue("[\"Assets/Missing.unity\""),
                    new JValue(fixture + ",Assets/Missing.unity"),
                    new JArray(fixture, new JObject { ["path"] = "Assets/Missing.unity", ["enabled"] = false }),
                };
                foreach (var replacement in replacements)
                {
                    var response = JObject.FromObject(ManageBuild.HandleCommand(new JObject { ["action"] = "scenes", ["scenes"] = replacement }));
                    Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                    var retained = EditorBuildSettings.scenes;
                    Assert.AreEqual(1, retained.Length);
                    Assert.AreEqual(fixture, retained[0].path);
                    Assert.AreEqual(registered.guid, retained[0].guid);
                    Assert.IsFalse(retained[0].enabled);
                }
                var cleared = JObject.FromObject(ManageBuild.HandleCommand(new JObject { ["action"] = "scenes", ["scenes"] = new JArray() }));
                Assert.IsTrue(cleared.Value<bool>("success"), cleared.ToString());
                Assert.IsEmpty(EditorBuildSettings.scenes);
            }
            finally
            {
                EditorBuildSettings.scenes = previous;
            }
        }

        [TestCase(BuildTarget.StandaloneWindows)]
        [TestCase(BuildTarget.StandaloneWindows64)]
        [TestCase(BuildTarget.StandaloneOSX)]
        [TestCase(BuildTarget.StandaloneLinux64)]
        public void StandaloneServerBackendTargetsDedicatedServerSettings(BuildTarget target)
        {
            Assert.AreEqual(NamedBuildTarget.Server, BuildTargetMapping.GetNamedBuildTarget(target, StandaloneBuildSubtarget.Server));
            var player = NamedBuildTarget.FromBuildTargetGroup(BuildTargetGroup.Standalone);
            Assert.AreEqual(player, BuildTargetMapping.GetNamedBuildTarget(target, StandaloneBuildSubtarget.Player));
            Assert.AreEqual(player, BuildTargetMapping.GetNamedBuildTarget(target));
        }

        [TestCase(BuildTarget.Android, BuildTargetGroup.Android)]
        [TestCase(BuildTarget.iOS, BuildTargetGroup.iOS)]
        [TestCase(BuildTarget.WebGL, BuildTargetGroup.WebGL)]
        public void NonStandaloneBackendIgnoresStandaloneSubtarget(BuildTarget target, BuildTargetGroup group)
        {
            Assert.AreEqual(NamedBuildTarget.FromBuildTargetGroup(group), BuildTargetMapping.GetNamedBuildTarget(target, StandaloneBuildSubtarget.Server));
        }

        [Test]
        public void PollingMetadataFitsServerRegistrationBudget()
        {
            var metadata = typeof(ManageBuild).GetCustomAttribute<McpForUnityToolAttribute>();
            Assert.IsNotNull(metadata);
            Assert.IsTrue(metadata.RequiresPolling);
            Assert.AreEqual("status", metadata.PollAction);
            Assert.That(metadata.MaxPollSeconds, Is.InRange(1, 600));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void OmittedOrNullSettingsValue_ReadsWithoutClearing(bool explicitNull)
        {
            var target = NamedBuildTarget.FromBuildTargetGroup(BuildPipeline.GetBuildTargetGroup(EditorUserBuildSettings.activeBuildTarget));
            string original = PlayerSettings.GetScriptingDefineSymbols(target);
            var parameters = new JObject { ["action"] = "settings", ["property"] = "defines" };
            if (explicitNull)
                parameters["value"] = JValue.CreateNull();
            var response = JObject.FromObject(ManageBuild.HandleCommand(parameters));
            Assert.IsTrue(response.Value<bool>("success"));
            Assert.AreEqual(original, PlayerSettings.GetScriptingDefineSymbols(target));
        }

        [Test]
        public void ExplicitEmptyDefines_ClearsAndReturnsEmptyValue()
        {
            // Clearing defines on the active group queues a compilation that outlives this synchronous test.
            BuildTarget inactive =
                BuildPipeline.GetBuildTargetGroup(EditorUserBuildSettings.activeBuildTarget) == BuildTargetGroup.Android
                    ? BuildTarget.StandaloneWindows64
                    : BuildTarget.Android;
            var target = NamedBuildTarget.FromBuildTargetGroup(BuildPipeline.GetBuildTargetGroup(inactive));
            string original = PlayerSettings.GetScriptingDefineSymbols(target);
            try
            {
                PlayerSettings.SetScriptingDefineSymbols(target, "MCP_BUILD_CONTRACT_TEST");
                var response = JObject.FromObject(
                    ManageBuild.HandleCommand(
                        new JObject
                        {
                            ["action"] = "settings",
                            ["property"] = "defines",
                            ["target"] = inactive.ToString(),
                            ["value"] = "",
                        }
                    )
                );
                Assert.IsTrue(response.Value<bool>("success"));
                Assert.AreEqual("", response["data"].Value<string>("value"));
                Assert.AreEqual("", PlayerSettings.GetScriptingDefineSymbols(target));
            }
            finally
            {
                PlayerSettings.SetScriptingDefineSymbols(target, original);
            }
        }

        [Test]
        public void ExplicitEmptyBackend_IsRejectedInsteadOfRead()
        {
            var response = JObject.FromObject(
                ManageBuild.HandleCommand(
                    new JObject
                    {
                        ["action"] = "settings",
                        ["property"] = "scripting_backend",
                        ["value"] = "",
                    }
                )
            );
            Assert.IsFalse(response.Value<bool>("success"));
            StringAssert.Contains("Unknown scripting_backend", response.Value<string>("error"));
        }

        [TestCase("{action:'build',profiles:['Assets/Profile.asset']}")]
        [TestCase("{action:'batch',targets:['windows64'],profile:'Assets/Profile.asset'}")]
        [TestCase("{action:'batch',targets:['windows64'],profiles:{path:'Assets/Profile.asset'}}")]
        public void MisplacedProfileArgumentCannotScheduleAnOrdinaryBuild(string json)
        {
            string checkpoint = SessionState.GetString(BuildQueueCheckpoint.StorageKey, "");
            var response = JObject.FromObject(ManageBuild.HandleCommand(JObject.Parse(json)));
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("profile", response.Value<string>("error"));
            Assert.AreEqual(checkpoint, SessionState.GetString(BuildQueueCheckpoint.StorageKey, ""));
        }

#if UNITY_6000_0_OR_NEWER
        [TestCase("target", "android")]
        [TestCase("subtarget", "server")]
        [TestCase("scenes", "[]")]
        public void ExplicitSelectorConflictsWithProfileBeforeAdmission(string selector, string value)
        {
            var profile = UnityEngine.ScriptableObject.CreateInstance<UnityEditor.Build.Profile.BuildProfile>();
            string path = "Assets/__SelectorProfile_" + Guid.NewGuid().ToString("N") + ".asset";
            try
            {
                using var serialized = new SerializedObject(profile);
                serialized.FindProperty("m_BuildTarget").intValue = (int)BuildTarget.StandaloneWindows64;
                serialized.FindProperty("m_Subtarget").intValue = (int)StandaloneBuildSubtarget.Player;
                serialized.ApplyModifiedPropertiesWithoutUndo();
                AssetDatabase.CreateAsset(profile, path);
                string checkpoint = SessionState.GetString(BuildQueueCheckpoint.StorageKey, "");
                var request = new JObject
                {
                    ["action"] = "build",
                    ["profile"] = path,
                    [selector] = value,
                };
                var response = JObject.FromObject(ManageBuild.HandleCommand(request));
                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                StringAssert.Contains(selector, response.Value<string>("error"));
                Assert.AreEqual(checkpoint, SessionState.GetString(BuildQueueCheckpoint.StorageKey, ""));
            }
            finally
            {
                AssetDatabase.DeleteAsset(path);
                if (profile != null)
                    UnityEngine.Object.DestroyImmediate(profile);
            }
        }

        [Test]
        public void ProfileInspectionWorksWithoutTheBuildOverload()
        {
            var installed = BuildProfileApi.Installed;
            string path = "Assets/__ProfileInspection_" + Guid.NewGuid().ToString("N") + ".asset";
            var profile = UnityEngine.ScriptableObject.CreateInstance<UnityEditor.Build.Profile.BuildProfile>();
            try
            {
                AssetDatabase.CreateAsset(profile, path);
                BuildProfileApi.Installed = new BuildProfileApi(profile.GetType(), null);
                var listing = JObject.FromObject(ManageBuild.HandleCommand(new JObject { ["action"] = "profiles" }));
                Assert.IsTrue(listing.Value<bool>("success"), listing.ToString());
                Assert.That(listing["data"]["profiles"].SelectTokens("$[*].path").Values<string>(), Does.Contain(path));
                var details = JObject.FromObject(ManageBuild.HandleCommand(new JObject { ["action"] = "profiles", ["profile"] = path }));
                Assert.IsTrue(details.Value<bool>("success"), details.ToString());
                var rejected = JObject.FromObject(ManageBuild.HandleCommand(new JObject { ["action"] = "build", ["profile"] = path }));
                StringAssert.Contains("Build Profile API unavailable", rejected.Value<string>("error"));
            }
            finally
            {
                BuildProfileApi.Installed = installed;
                AssetDatabase.DeleteAsset(path);
                if (profile != null)
                    UnityEngine.Object.DestroyImmediate(profile);
            }
        }

        [Test]
        public void Batch_EqualProfileNamesRejectBeforeQueueOrStoreChanges()
        {
            string folder = "MCPBatchProfiles-" + Guid.NewGuid().ToString("N");
            string root = "Assets/" + folder;
            AssetDatabase.CreateFolder("Assets", folder);
            try
            {
                AssetDatabase.CreateFolder(root, "QA");
                AssetDatabase.CreateFolder(root, "Prod");
                foreach (string directory in new[] { "QA", "Prod" })
                {
                    var profile = UnityEngine.ScriptableObject.CreateInstance<UnityEditor.Build.Profile.BuildProfile>();
                    var serialized = new SerializedObject(profile);
                    serialized.FindProperty("m_BuildTarget").intValue = (int)EditorUserBuildSettings.activeBuildTarget;
                    serialized.ApplyModifiedPropertiesWithoutUndo();
                    AssetDatabase.CreateAsset(profile, $"{root}/{directory}/Release.asset");
                }
                AssetDatabase.SaveAssets();
                string checkpoint = SessionState.GetString("MCPForUnity.Build.QueuedV1", "");
                var store = (IDictionary)typeof(BuildJobStore).GetField("_batchJobs", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
                int count = store.Count;
                var response = JObject.FromObject(
                    ManageBuild.HandleCommand(
                        new JObject { ["action"] = "batch", ["profiles"] = new JArray($"{root}/QA/Release.asset", $"{root}/Prod/Release.asset") }
                    )
                );
                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                StringAssert.Contains("conflicting output locations", response.Value<string>("error"));
                Assert.AreEqual(count, store.Count);
                Assert.AreEqual(checkpoint, SessionState.GetString("MCPForUnity.Build.QueuedV1", ""));
            }
            finally
            {
                AssetDatabase.DeleteAsset(root);
            }
        }

        [Test]
        public void MissingProfile_RejectsBeforeChangingScriptingBackend()
        {
            var target = NamedBuildTarget.FromBuildTargetGroup(BuildPipeline.GetBuildTargetGroup(EditorUserBuildSettings.activeBuildTarget));
            var original = PlayerSettings.GetScriptingBackend(target);
            string requested = original == ScriptingImplementation.IL2CPP ? "mono" : "il2cpp";
            try
            {
                var response = JObject.FromObject(
                    ManageBuild.HandleCommand(
                        new JObject
                        {
                            ["action"] = "build",
                            ["profile"] = "Assets/MCPMissingBuildProfile-" + Guid.NewGuid().ToString("N") + ".asset",
                            ["scripting_backend"] = requested,
                        }
                    )
                );
                Assert.IsFalse(response.Value<bool>("success"));
                StringAssert.Contains("Build profile not found", response.Value<string>("error"));
                Assert.AreEqual(original, PlayerSettings.GetScriptingBackend(target));
            }
            finally
            {
                PlayerSettings.SetScriptingBackend(target, original);
            }
        }
#endif

        [Test]
        public void Batch_RepeatedTargetAliasesRejectsBeforeQueueOrStoreChanges()
        {
            string name = EditorUserBuildSettings.activeBuildTarget.ToString();
            string checkpoint = SessionState.GetString("MCPForUnity.Build.QueuedV1", "");
            var store = (IDictionary)typeof(BuildJobStore).GetField("_batchJobs", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            int count = store.Count;
            var response = JObject.FromObject(
                ManageBuild.HandleCommand(new JObject { ["action"] = "batch", ["targets"] = new JArray(name, name.ToLowerInvariant()) })
            );
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("conflicting output locations", response.Value<string>("error"));
            Assert.AreEqual(count, store.Count);
            Assert.AreEqual(checkpoint, SessionState.GetString("MCPForUnity.Build.QueuedV1", ""));
        }

        [Test]
        public void BatchOutputCollision_NormalizesProfileDestinationsAndAllowsDistinctPaths()
        {
            var find = typeof(ManageBuild).GetMethod("FindBatchOutputCollision", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(find);
            string first = System.IO.Path.Combine("Builds", "Release", "Game");
            string equivalent = System.IO.Path.Combine("Builds", "Other", "..", "Release", "Game");
            string distinct = System.IO.Path.Combine("Builds", "Debug", "Game");
            Assert.IsNotNull(find.Invoke(null, new object[] { new[] { first, equivalent } }));
            Assert.IsNull(find.Invoke(null, new object[] { new[] { first, distinct } }));
        }

        [TestCase(BuildJobState.Pending)]
        [TestCase(BuildJobState.Building)]
        [TestCase(BuildJobState.Succeeded)]
        [TestCase(BuildJobState.Failed)]
        [TestCase(BuildJobState.Cancelled)]
        public void BatchStatus_RemainsPendingUntilTerminal(BuildJobState state)
        {
            string id = "mcp-test-batch-" + Guid.NewGuid().ToString("N");
            BuildJobStore.AddBatchJob(new BatchJob(id) { State = state });
            try
            {
                var response = JObject.FromObject(ManageBuild.HandleCommand(new JObject { ["action"] = "status", ["job_id"] = id }));
                Assert.IsTrue(response.Value<bool>("success"));
                Assert.AreEqual(id, response["data"].Value<string>("job_id"));
                Assert.AreEqual(state.ToString().ToLowerInvariant(), response["data"].Value<string>("result"));
                Assert.AreEqual(state == BuildJobState.Pending || state == BuildJobState.Building ? "pending" : null, response.Value<string>("_mcp_status"));
            }
            finally
            {
                var store = (IDictionary)typeof(BuildJobStore).GetField("_batchJobs", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
                store.Remove(id);
            }
        }
    }
}

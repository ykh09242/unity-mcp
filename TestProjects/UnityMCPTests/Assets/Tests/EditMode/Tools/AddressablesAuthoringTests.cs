using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using MCPForUnity.Editor.Services.Transport.Transports;
using MCPForUnity.Editor.Tools.Addressables;
using MCPForUnity.Runtime.Helpers;
using MCPForUnityTests.Editor.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using StdioPeer = MCPForUnityTests.Editor.Services.StdioBridgeReconnectTests;

namespace MCPForUnityTests.Editor.Tools
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal sealed class PrefabWorkflowImportObserver : AssetPostprocessor
    {
        internal static Action<string[]> Imported;

        private static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom) => Imported?.Invoke(imported);
    }

    public class AddressablesCompatibilityTests
    {
        private static object Policy(string name, params object[] args)
        {
            Type type = Type.GetType("MCPForUnity.Editor.Tools.Addressables.AddressablesCompatibility, MCPForUnity.Editor", true);
            return type.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, args);
        }

        private static void ReportShape(JObject report, bool modern)
        {
            Type type = Type.GetType("MCPForUnity.Editor.Tools.Addressables.AddressablesLayout, MCPForUnity.Editor", true);
            type.GetMethod("RequireSupportedReportShape", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { report, modern });
        }

        [TestCase(null, false, true)]
        [TestCase(null, true, false)]
        [TestCase("[]", true, true)]
        [TestCase("[]", false, true)]
        [TestCase("null", true, false)]
        [TestCase("{}", true, false)]
        [TestCase("[{}]", true, false)]
        [TestCase("[{}]", false, false)]
        [TestCase("\"unsupported\"", true, false)]
        public void ContentDirectoryReportShapeRequiresEmptySupportedEvidence(string contentDirectories, bool modern, bool accepted)
        {
            var report = new JObject { ["DuplicatedAssets"] = new JArray(), ["Groups"] = new JArray() };
            if (contentDirectories != null)
                report["ContentDirectories"] = JToken.Parse(contentDirectories);
            if (accepted)
                Assert.DoesNotThrow(() => ReportShape(report, modern));
            else
            {
                var error = Assert.Throws<TargetInvocationException>(() => ReportShape(report, modern));
                Assert.AreEqual(
                    "addressables_layout_schema_unsupported",
                    error.InnerException.GetType().GetField("Code", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(error.InnerException)
                );
            }
        }

        [TestCase(null, true)]
        [TestCase("\"\"", true)]
        [TestCase("\"owned-directory\"", false)]
        [TestCase("1", false)]
        [TestCase("{}", false)]
        [TestCase("false", false)]
        public void GroupContentDirectoryCoverageIsCheckedInlineAndInManagedReferences(string value, bool accepted)
        {
            foreach (bool referenced in new[] { false, true })
            {
                var group = new JObject { ["ContentDirectoryName"] = value == null ? JValue.CreateNull() : JToken.Parse(value) };
                var report = new JObject
                {
                    ["DuplicatedAssets"] = new JArray(),
                    ["Groups"] = new JArray(),
                    ["ContentDirectories"] = new JArray(),
                };
                if (referenced)
                    report["references"] = new JObject { ["RefIds"] = new JArray(new JObject { ["data"] = group }) };
                else
                    ((JArray)report["Groups"]).Add(group);
                if (accepted)
                    Assert.DoesNotThrow(() => ReportShape(report, true));
                else
                {
                    var error = Assert.Throws<TargetInvocationException>(() => ReportShape(report, true));
                    Assert.AreEqual(
                        "addressables_layout_schema_unsupported",
                        error.InnerException.GetType().GetField("Code", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(error.InnerException)
                    );
                }
            }
        }

        private sealed class EditApi
        {
            internal int Calls;

            public void SetAddress(string address, bool postEvent) => Calls++;

            public void SetAddress(string address) => Calls++;

            public bool SetValue(string profile, string name, string value)
            {
                Calls++;
                return true;
            }

            public static void StaticEdit(string value) { }

            public void GenericEdit<T>(string value) => Calls++;
        }

        [Test]
        public void EditCapabilityResolutionChecksExactSignatureWithoutInvokingIt()
        {
            var target = new EditApi();
            var method = (MethodInfo)Policy("RequireMethod", target, "set_address", "SetAddress", typeof(void), new[] { typeof(string), typeof(bool) });
            Assert.AreEqual(2, method.GetParameters().Length);
            Assert.AreEqual(0, target.Calls, "Capability checks must never invoke native edits.");
        }

        [TestCase("SetAddress", "move_entry")]
        [TestCase("SetValue", "set_profile_value")]
        [TestCase("StaticEdit", "set_address")]
        [TestCase("Missing", "set_address")]
        public void MissingOrIncompatibleEditApisRefuseBeforeInvocation(string method, string action)
        {
            var target = new EditApi();
            var error = Assert.Throws<TargetInvocationException>(() =>
                Policy("RequireMethod", target, action, method, typeof(void), new[] { typeof(string), typeof(string), typeof(string) })
            );
            Assert.AreEqual(
                "addressables_api_unsupported",
                error.InnerException.GetType().GetField("Code", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(error.InnerException)
            );
            StringAssert.Contains(action, error.InnerException.Message);
            Assert.AreEqual(0, target.Calls);
        }

        [TestCase("StaticEdit")]
        [TestCase("GenericEdit")]
        public void StaticAndOpenGenericMethodsAreNotNativeEditCapabilities(string method)
        {
            var target = new EditApi();
            var error = Assert.Throws<TargetInvocationException>(() =>
                Policy("RequireMethod", target, "set_address", method, typeof(void), new[] { typeof(string) })
            );
            Assert.AreEqual(
                "addressables_api_unsupported",
                error.InnerException.GetType().GetField("Code", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(error.InnerException)
            );
            Assert.AreEqual(0, target.Calls);
        }

        [Test]
        public void MissingLayoutSchemaRefusesWithAnActionSpecificCapabilityError()
        {
            Type type = Type.GetType("MCPForUnity.Editor.Tools.Addressables.AddressablesLayout, MCPForUnity.Editor", true);
            var error = Assert.Throws<TargetInvocationException>(() =>
                type.GetMethod("RequireSchema", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { typeof(object) })
            );
            Assert.AreEqual(
                "addressables_api_unsupported",
                error.InnerException.GetType().GetField("Code", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(error.InnerException)
            );
            StringAssert.Contains("analyze_layout", error.InnerException.Message);
        }

#pragma warning disable CS0649, CS0169 // Deliberately incomplete native schema fixtures are inspected through reflection.
        private class LegacyLayout
        {
            public class Group { }
        }

        private class ModernLayout
        {
            public class Group
            {
                public string ContentDirectoryName;
            }

            public class ContentDirectory { }

            public List<ContentDirectory> ContentDirectories;
        }

        private class PartialLayout
        {
            public class Group
            {
                public string ContentDirectoryName;
            }
        }

        private class MalformedLayout
        {
            public class Group
            {
                public int ContentDirectoryName;
            }

            public class ContentDirectory { }

            public List<ContentDirectory> ContentDirectories;
        }

        private class PrivateExtensionLayout
        {
            public class Group { }

            private List<object> ContentDirectories;
        }

#pragma warning restore CS0649, CS0169

        [TestCase(typeof(LegacyLayout), false)]
        [TestCase(typeof(ModernLayout), true)]
        public void ContentDirectoryCapabilityUsesNativeSchemaRatherThanVersion(Type layout, bool expected)
        {
            Type adapter = Type.GetType("MCPForUnity.Editor.Tools.Addressables.AddressablesLayout, MCPForUnity.Editor", true);
            Assert.AreEqual(
                expected,
                adapter.GetMethod("UsesContentDirectories", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { layout })
            );
        }

        [TestCase(typeof(PartialLayout))]
        [TestCase(typeof(MalformedLayout))]
        [TestCase(typeof(PrivateExtensionLayout))]
        public void IncompleteNativeContentDirectorySchemaRefusesBeforeReadingReports(Type layout)
        {
            Type adapter = Type.GetType("MCPForUnity.Editor.Tools.Addressables.AddressablesLayout, MCPForUnity.Editor", true);
            var error = Assert.Throws<TargetInvocationException>(() =>
                adapter.GetMethod("UsesContentDirectories", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { layout })
            );
            Assert.AreEqual(
                "addressables_api_unsupported",
                error.InnerException.GetType().GetField("Code", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(error.InnerException)
            );
            StringAssert.Contains("analyze_layout", error.InnerException.Message);
        }

        [Test]
        public void InstalledPackageHasTheCompleteConsumedLayoutSchema()
        {
            Type layout = Type.GetType("UnityEditor.AddressableAssets.Build.Layout.BuildLayout, Unity.Addressables.Editor");
            if (layout == null)
                Assert.Ignore("A supported real Addressables package is required.");
            Type adapter = Type.GetType("MCPForUnity.Editor.Tools.Addressables.AddressablesLayout, MCPForUnity.Editor", true);
            Assert.DoesNotThrow(() => adapter.GetMethod("RequireSchema", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { layout }));
            Assert.DoesNotThrow(() =>
                adapter.GetMethod("UsesContentDirectories", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { layout })
            );
        }
    }

    [Parallelizable(ParallelScope.None)]
    public partial class AddressablesAuthoringTests
    {
        private readonly PrefabTestSceneFixture scenes = new PrefabTestSceneFixture();
        private string root,
            rootGuid,
            settingsPath,
            assetGuid;
        private object settings,
            first,
            second,
            entry,
            other,
            profiles;
        private string activeProfile;
        private Type settingsType;

        [OneTimeSetUp]
        public void Prepare() => scenes.PrepareRunnerBootstrap();

        [OneTimeTearDown]
        public void Restore() => scenes.RestoreRunnerBootstrap();

        private JObject RegistrationIntent(string path) =>
            new JObject
            {
                ["asset_path"] = path,
                ["entry_guid"] = AssetDatabase.AssetPathToGUID(path),
                ["group_guid"] = (string)Get(second, "Guid"),
            };

        internal static object Get(object value, string name)
        {
            var property = value.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return property != null
                ? property.GetValue(value)
                : value.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(value);
        }

        internal static object Invoke(object value, string name, params object[] args)
        {
            var method = value
                .GetType()
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Single(m =>
                    m.Name == name
                    && m.GetParameters().Length == args.Length
                    && m.GetParameters().Select((p, i) => args[i] == null || p.ParameterType.IsInstanceOfType(args[i])).All(v => v)
                );
            return method.Invoke(value, args);
        }

        [SetUp]
        public void SetUp()
        {
            root = null;
            settingsType = Type.GetType("UnityEditor.AddressableAssets.Settings.AddressableAssetSettings, Unity.Addressables.Editor");
            if (settingsType == null)
                Assert.Ignore("A supported real Addressables package is required.");
            scenes.Create("McpAddressables_", Guid.NewGuid().ToString("N"));
            root = "Assets/__McpAddressables_" + Guid.NewGuid().ToString("N");
            rootGuid = AssetDatabase.CreateFolder("Assets", root.Substring(7));
            // Persist only the owned temporary factory result. The persisted factory invokes global SaveAssets.
            UnityEngine.Object[] preservedDirty = UnityEngine
                .Resources.FindObjectsOfTypeAll<UnityEngine.Object>()
                .Where(v => v != null && EditorUtility.IsDirty(v) && AssetDatabase.Contains(v))
                .Take(16)
                .ToArray();
            foreach (UnityEngine.Object value in preservedDirty)
                Debug.Log("Addressables fixture preserves dirty asset " + AssetDatabase.GetAssetPath(value) + " nativeId=" + value.GetInstanceIDCompat());
            AssetDatabase.CreateFolder(root, "Config");
            var temporary = (UnityEngine.Object)
                settingsType
                    .GetMethod("Create", new[] { typeof(string), typeof(string), typeof(bool), typeof(bool) })
                    .Invoke(null, new object[] { root + "/Config", "Settings", false, false });
            Assert.IsNotNull(temporary);
            settingsPath = root + "/Config/Settings.asset";
            AssetDatabase.CreateAsset(temporary, settingsPath);
            AssetDatabase.SaveAssetIfDirty(temporary);
            // m_IsTemporary is not serialized in either baseline package. Reload establishes persisted native settings.
            UnityEngine.Resources.UnloadAsset(temporary);
            settings = AssetDatabase.LoadAssetAtPath(settingsPath, settingsType);
            Assert.IsNotNull(settings);
            Assert.IsTrue((bool)Get(settings, "IsPersisted"), "Owned settings must reload as a real persistent settings asset.");
            foreach (UnityEngine.Object value in preservedDirty)
                Assert.IsTrue(value != null && EditorUtility.IsDirty(value), "Unrelated dirty assets must not be saved or cleared.");
            first = Invoke(settings, "CreateGroup", "OwnedA", false, false, false, null, Array.Empty<Type>());
            second = Invoke(settings, "CreateGroup", "OwnedB", false, false, false, null, Array.Empty<Type>());
            var texture = new Texture2D(2, 2);
            AssetDatabase.CreateAsset(texture, root + "/First.asset");
            assetGuid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(texture));
            entry = Invoke(settings, "CreateOrMoveEntry", assetGuid, first, false, false);
            Assert.IsNotNull(entry, "The real package must create the owned asset entry.");
            Invoke(entry, "SetAddress", "owned/first", false);
            Invoke(settings, "AddLabel", "owned-label", false);
            Invoke(entry, "SetLabel", "owned-label", true, false, false);
            var reference = ScriptableObject.CreateInstance<AddressablesReferenceFixture>();
            Type assetReferenceType = Type.GetType("UnityEngine.AddressableAssets.AssetReference, Unity.Addressables", true);
            reference.Reference = Activator.CreateInstance(assetReferenceType, new object[] { new string('e', 32) });
            AssetDatabase.CreateAsset(reference, root + "/Reference.asset");
            string referenceGuid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(reference));
            other = Invoke(settings, "CreateOrMoveEntry", referenceGuid, first, false, false);
            Invoke(other, "SetAddress", "owned/reference", false);
            profiles = Get(settings, "profileSettings");
            activeProfile = (string)Get(settings, "activeProfileId");
            Assert.IsFalse(string.IsNullOrEmpty(activeProfile), "Native settings factory must establish its real default profile.");
        }

        private void RemoveFixtureAssets()
        {
            if (root == null)
                return;
            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(root, @"\AAssets/__McpAddressables_[0-9a-f]{32}\z"));
            Assert.IsNotEmpty(rootGuid);
            Assert.AreEqual(rootGuid, AssetDatabase.AssetPathToGUID(root, AssetPathToGUIDOptions.OnlyExistingAssets));
            foreach (string guid in AssetDatabase.FindAssets("", new[] { root }))
            {
                UnityEngine.Object value = AssetDatabase.LoadMainAssetAtPath(AssetDatabase.GUIDToAssetPath(guid));
                if (value != null)
                    Undo.ClearUndo(value);
            }
            Assert.AreEqual(rootGuid, AssetDatabase.AssetPathToGUID(root, AssetPathToGUIDOptions.OnlyExistingAssets));
            Assert.IsTrue(AssetDatabase.DeleteAsset(root), "Only the fixture-owned asset tree is removed.");
            root = null;
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                RemoveFixtureAssets();
            }
            finally
            {
                scenes.Close();
            }
        }

        private JObject Call(string action, JObject options = null)
        {
            Type handler = Type.GetType("MCPForUnity.Editor.Tools.Addressables.ManageAddressables, MCPForUnity.Editor");
            Assert.IsNotNull(handler, "SPEC15 dedicated Addressables handler is missing.");
            var args = options == null ? new JObject() : (JObject)options.DeepClone();
            args["action"] = action;
            args["settings_path"] = settingsPath;
            return JObject.FromObject(handler.GetMethod("HandleCommand", new[] { typeof(JObject) }).Invoke(null, new object[] { args }));
        }

        private JObject Read(string section = "entries", int page = 1, int size = 50, string revision = null)
        {
            var args = new JObject
            {
                ["section"] = section,
                ["page_number"] = page,
                ["page_size"] = size,
            };
            if (revision != null)
                args["expected_revision"] = revision;
            JObject response = Call("inspect", args);
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            return (JObject)response["data"];
        }

        [Test]
        public void NativeBatchAddressablesKeepsRevisionEntryAndPreflight()
        {
            MCPForUnity.Editor.Tools.CommandRegistry.Initialize();
            using var consent = new MCPForUnityTests.Editor.Services.ScopedConsentTestState("batch_execute", "manage_addressables");
            JObject Batch(JObject options)
            {
                options["settings_path"] = settingsPath;
                var value = MCPForUnity
                    .Editor.Tools.BatchExecute.HandleCommand(
                        new JObject { ["commands"] = new JArray(new JObject { ["tool"] = "manage_addressables", ["params"] = options }) }
                    )
                    .GetAwaiter()
                    .GetResult();
                JObject result = JObject.FromObject(value);
                Assert.IsTrue(result.Value<bool>("success"), result.ToString());
                return (JObject)result.SelectToken("data.results[0].result");
            }
            JObject read = Batch(new JObject { ["action"] = "preflight", ["page_size"] = 1 });
            Assert.IsTrue(read.Value<bool>("success"), read.ToString());
            string revision = Read().Value<string>("revision");
            var updated = Batch(
                new JObject
                {
                    ["action"] = "set_address",
                    ["entry_guid"] = assetGuid,
                    ["address"] = "owned/from-batch",
                    ["expected_revision"] = revision,
                    ["include_preflight"] = true,
                }
            );
            Assert.IsTrue(updated.Value<bool>("success"), updated.ToString());
            Assert.AreEqual(assetGuid, (string)updated.SelectToken("data.verification.observed_values.entry.guid"));
            Assert.AreEqual("owned/from-batch", Get(Invoke(settings, "FindAssetEntry", assetGuid), "address"));
        }

        private static string[] Labels(object value) => ((IEnumerable)Get(value, "labels")).Cast<string>().OrderBy(x => x).ToArray();

        private static JObject Workflow(string key, string action, JObject args = null)
        {
            args = args ?? new JObject();
            args["action"] = action;
            args["checkpoint"] = key;
            return JObject.FromObject(ManageAddressables.HandleCommand(args));
        }

        [Test]
        public void RegistrationPreservesSiblingDirtIntroducedByPackageEvent()
        {
            var group = (UnityEngine.Object)first;
            string groupPath = AssetDatabase.GetAssetPath(group);
            var marker = ScriptableObject.CreateInstance<UnityEngine.UIElements.PanelSettings>();
            marker.name = "RegistrationMarker";
            AssetDatabase.AddObjectToAsset(marker, group);
            EditorUtility.SetDirty(marker);
            EditorUtility.SetDirty(group);
            AssetDatabase.SaveAssetIfDirty(group);
            string key = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            string destination = PreviewPrefab(key);
            JObject create = Workflow(key, "create_prefab");
            Assert.AreEqual("created", (string)create.SelectToken("data.state"), create.ToString());
            byte[] before = File.ReadAllBytes(groupPath);
            string destinationGuid = AssetDatabase.AssetPathToGUID(destination);
            PropertyInfo prop = settingsType.GetProperty("OnModification");
            var prior = (Delegate)prop.GetValue(settings);
            var listener = (Delegate)
                typeof(AddressablesAuthoringTests)
                    .GetMethod(nameof(ModificationListener), BindingFlags.NonPublic | BindingFlags.Static)
                    .MakeGenericMethod(prop.PropertyType.GetGenericArguments().Take(2).ToArray())
                    .Invoke(
                        null,
                        new object[]
                        {
                            (Action)(
                                () =>
                                {
                                    marker.scale = 7;
                                    EditorUtility.SetDirty(marker);
                                }
                            ),
                        }
                    );
            prop.SetValue(settings, Delegate.Combine(prior, listener));
            try
            {
                var result = Workflow(key, "register_prefab");
                Assert.AreEqual("unknown", (string)result.SelectToken("data.state"), result.ToString());
                StringAssert.Contains("Another object in the group file acquired unsaved edits", result.ToString());
                CollectionAssert.AreEqual(before, File.ReadAllBytes(groupPath));
                Assert.AreEqual(7, marker.scale);
                Assert.IsTrue(EditorUtility.IsDirty(marker));
                Assert.AreEqual(destinationGuid, AssetDatabase.AssetPathToGUID(destination));
            }
            finally
            {
                prop.SetValue(settings, Delegate.Remove((Delegate)prop.GetValue(settings), listener));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void AssetCopyRefusesIndependentDirtyAssetBeforeDestinationCreation(bool generic)
        {
            string key = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            string destination = PreviewPrefab(key);
            var marker = ScriptableObject.CreateInstance<UnityEngine.UIElements.PanelSettings>();
            string markerPath = root + "/Marker.asset";
            AssetDatabase.CreateAsset(marker, markerPath);
            AssetDatabase.SaveAssetIfDirty(marker);
            byte[] before = File.ReadAllBytes(markerPath);
            marker.scale = 7;
            EditorUtility.SetDirty(marker);
            JObject result = generic
                ? JObject.FromObject(
                    MCPForUnity.Editor.Tools.ManageAsset.HandleCommand(
                        new JObject
                        {
                            ["action"] = "duplicate",
                            ["path"] = root + "/Template.prefab",
                            ["destination"] = destination,
                        }
                    )
                )
                : Workflow(key, "create_prefab");
            Assert.IsFalse(File.Exists(destination), result.ToString());
            Assert.IsTrue(EditorUtility.IsDirty(marker));
            CollectionAssert.AreEqual(before, File.ReadAllBytes(markerPath));
            if (generic)
                Assert.IsFalse(result.Value<bool>("success"));
            else
                StringAssert.Contains("blocked", result.ToString());
            AssetDatabase.SaveAssetIfDirty(marker);
            result = generic
                ? JObject.FromObject(
                    MCPForUnity.Editor.Tools.ManageAsset.HandleCommand(
                        new JObject
                        {
                            ["action"] = "duplicate",
                            ["path"] = root + "/Template.prefab",
                            ["destination"] = destination,
                        }
                    )
                )
                : Workflow(key, "create_prefab");
            Assert.IsTrue(File.Exists(destination), result.ToString());
        }

        [TestCase(false)]
        [TestCase(true)]
        public void AutomaticDuplicatePreservesDirtyMarkerInRawAndBatchCalls(bool batch)
        {
            MCPForUnity.Editor.Tools.CommandRegistry.Initialize();
            using var consent = new MCPForUnityTests.Editor.Services.ScopedConsentTestState("batch_execute", "manage_asset");
            string source = root + "/First.asset";
            string destination = AssetDatabase.GenerateUniqueAssetPath(source);
            var marker = ScriptableObject.CreateInstance<UnityEngine.UIElements.PanelSettings>();
            string markerPath = root + "/AutoMarker.asset";
            AssetDatabase.CreateAsset(marker, markerPath);
            AssetDatabase.SaveAssetIfDirty((UnityEngine.Object)first);
            AssetDatabase.SaveAssetIfDirty((UnityEngine.Object)second);
            AssetDatabase.SaveAssetIfDirty((UnityEngine.Object)settings);
            AssetDatabase.SaveAssetIfDirty(marker);
            byte[] original = File.ReadAllBytes(markerPath);
            marker.scale = 7;
            EditorUtility.SetDirty(marker);
            JObject Copy()
            {
                var request = new JObject { ["action"] = "duplicate", ["path"] = source };
                if (!batch)
                    return JObject.FromObject(MCPForUnity.Editor.Tools.ManageAsset.HandleCommand(request));
                var value = MCPForUnity
                    .Editor.Tools.BatchExecute.HandleCommand(
                        new JObject { ["commands"] = new JArray(new JObject { ["tool"] = "manage_asset", ["params"] = request }) }
                    )
                    .GetAwaiter()
                    .GetResult();
                return (JObject)JObject.FromObject(value).SelectToken("data.results[0].result");
            }
            var refused = Copy();
            Assert.IsFalse(refused.Value<bool>("success"), refused.ToString());
            Assert.IsFalse(File.Exists(destination));
            CollectionAssert.AreEqual(original, File.ReadAllBytes(markerPath));
            Assert.IsTrue(EditorUtility.IsDirty(marker));
            AssetDatabase.SaveAssetIfDirty(marker);
            var completed = Copy();
            Assert.IsTrue(completed.Value<bool>("success"), completed.ToString());
            Assert.IsNotNull(AssetDatabase.LoadMainAssetAtPath(destination));
        }

        private string PreviewPrefab(string key)
        {
            var preview = RequestPreview(key, out string destination);
            Assert.IsTrue(preview.Value<bool>("success"), preview.ToString());
            Assert.IsTrue(((JArray)preview["data"]["affected_paths"]).Values<string>().Contains(destination));
            Assert.IsFalse(File.Exists(destination));
            return destination;
        }

        private JObject RequestPreview(string key, out string destination, string targetFolder = null)
        {
            var ownedScene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            StringAssert.StartsWith("McpAddressables_", ownedScene.name);
            ownedScene.name = "McpAddressables_PrefabRecoveryFixture";
            string source = root + "/Template.prefab";
            destination = (targetFolder ?? root) + "/Result.prefab";
            var template = new GameObject("Template");
            try
            {
                Assert.IsNotNull(PrefabUtility.SaveAsPrefabAsset(template, source));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(template);
            }
            AssetDatabase.SaveAssetIfDirty((UnityEngine.Object)first);
            AssetDatabase.SaveAssetIfDirty((UnityEngine.Object)second);
            AssetDatabase.SaveAssetIfDirty((UnityEngine.Object)settings);
            return Workflow(
                key,
                "preview_prefab",
                new JObject
                {
                    ["source_prefab"] = source,
                    ["prefab_path"] = destination,
                    ["settings_path"] = settingsPath,
                    ["group_guid"] = (string)Get(first, "m_GUID"),
                }
            );
        }

        [TestCase("preview_prefab")]
        [TestCase("create_prefab")]
        [TestCase("register_prefab")]
        public void PrefabWorkflowRefusesImplicitCollisionBeforeWriting(string stage)
        {
            string key = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            string catalog = root + "/Catalog";
            var folder = Invoke(settings, "CreateOrMoveEntry", AssetDatabase.CreateFolder(root, "Catalog"), first, false, false);
            Invoke(folder, "SetAddress", root, false);
            string collision = catalog + "/Result.prefab";
            if (stage == "preview_prefab")
            {
                var source = new GameObject("Collision");
                try
                {
                    Assert.IsNotNull(PrefabUtility.SaveAsPrefabAsset(source, collision));
                }
                finally
                {
                    UnityEngine.Object.DestroyImmediate(source);
                }
            }
            var result = RequestPreview(key, out string destination);
            if (stage != "preview_prefab")
            {
                Assert.IsTrue(result.Value<bool>("success"), result.ToString());
                if (stage == "register_prefab")
                    Assert.AreEqual("created", (string)Workflow(key, "create_prefab").SelectToken("data.state"));
                Assert.IsTrue(AssetDatabase.CopyAsset(root + "/Template.prefab", collision));
                result = Workflow(key, stage);
            }
            StringAssert.Contains("prefab_address_conflict", result.ToString());
            Assert.AreEqual(stage == "register_prefab", File.Exists(destination));
            Assert.IsFalse(EditorUtility.IsDirty((UnityEngine.Object)first));
            Assert.IsFalse(((IEnumerable)Get(first, "entries")).Cast<object>().Any(item => (string)Get(item, "address") == destination));
        }

        [Test]
        public void PrefabWorkflowDoesNotPromoteAnImplicitChild()
        {
            string key = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            var folder = Invoke(settings, "CreateOrMoveEntry", AssetDatabase.CreateFolder(root, "Output"), first, false, false);
            Invoke(folder, "SetAddress", "AnotherPrefix", false);
            var response = RequestPreview(key, out string destination, root + "/Output");
            StringAssert.Contains("addressables_implicit_entry", response.ToString());
            Assert.IsFalse(File.Exists(destination));
            Assert.IsFalse(EditorUtility.IsDirty((UnityEngine.Object)first));
        }

        [Test]
        public void LargeAddressableGroupCanBeInspectedAndEditedWithoutLosingMembers() => ExerciseCatalog(10000);

        [Test, Explicit("Builds a full native group in a disposable Editor. Synthetic GUIDs isolate metadata work from import costs.")]
        public void FullCatalogRejectsGrowthAndPreservesExistingEntryEdits() => ExerciseCatalog(AddressablesState.ExplicitEntryLimit);

        private void ExerciseCatalog(int total)
        {
            string groupId = (string)Get(first, "m_GUID");
            int existing = ((IEnumerable)Get(first, "entries")).Cast<object>().Count();
            string prefix = "Characters/Localization/AdditionalContent/" + new string('x', 64);
            for (int i = existing; i < total; i++)
            {
                var item = Invoke(settings, "CreateOrMoveEntry", i.ToString("x32"), first, false, false);
                Invoke(item, "SetAddress", prefix + i, false);
            }
            AssetDatabase.SaveAssetIfDirty((UnityEngine.Object)first);
            AssetDatabase.SaveAssetIfDirty((UnityEngine.Object)settings);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var groups = Read("groups");
            TestContext.WriteLine($"Large group {total} inspect {timer.ElapsedMilliseconds} ms");
            var summary = groups["items"].Single(item => (string)item["guid"] == groupId);
            Assert.AreEqual(total, (int)summary["entry_count"]);
            Assert.IsTrue((bool)summary["entry_guids_omitted"]);
            Assert.IsNull(summary["entry_guids"]);
            string revision = (string)groups["revision"];
            var last = new JObject
            {
                ["group_guid"] = groupId,
                ["page_number"] = (total + 99) / 100,
                ["page_size"] = 100,
                ["expected_revision"] = revision,
            };
            var page = Call("inspect", last);
            Assert.IsTrue(page.Value<bool>("success"), page.ToString());
            Assert.AreEqual(total, (int)page["data"]["total"]);
            Assert.IsFalse((bool)page["data"]["has_more"]);
            var ids = ((IEnumerable)Get(first, "entries")).Cast<object>().Select(item => (string)Get(item, "guid")).OrderBy(id => id, StringComparer.Ordinal);
            CollectionAssert.AreEqual(ids.Skip((total - 1) / 100 * 100), page["data"]["items"].Select(row => (string)row["guid"]));
            if (total == AddressablesState.ExplicitEntryLimit)
            {
                string key = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
                string groupPath = AssetDatabase.GetAssetPath((UnityEngine.Object)first);
                byte[] groupBytes = File.ReadAllBytes(groupPath);
                var denial = RequestPreview(key, out string destination);
                StringAssert.Contains("addressables_budget_exceeded", denial.ToString());
                Assert.IsFalse(File.Exists(destination));
                CollectionAssert.AreEqual(groupBytes, File.ReadAllBytes(groupPath));
                Assert.IsFalse(EditorUtility.IsDirty((UnityEngine.Object)first));
            }
            var edit = new JObject
            {
                ["entry_guid"] = assetGuid,
                ["address"] = "owned/large",
                ["expected_revision"] = revision,
            };
            timer.Restart();
            var result = Call("set_address", edit);
            TestContext.WriteLine($"Large group {total} edit {timer.ElapsedMilliseconds} ms");
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual("owned/large", Get(entry, "address"));
            StringAssert.Contains("stale_addressables_revision", Call("inspect", last).ToString());
            edit["expected_revision"] = result["data"]["revision"];
            timer.Restart();
            var replay = Call("set_address", edit);
            TestContext.WriteLine($"Large group {total} replay {timer.ElapsedMilliseconds} ms");
            Assert.IsTrue(replay.Value<bool>("success"), replay.ToString());
            Assert.IsFalse((bool)replay["data"]["changed"]);
        }

        [Test]
        public void SnapshotRevisionMatchesCanonicalUtf8()
        {
            var state = AddressablesState.Capture(new JObject { ["settings_path"] = settingsPath });
            state.Document["extra"] = "줄바꿈\n𐐷";
            string json = state.Document.ToString(Newtonsoft.Json.Formatting.None);
            Assert.AreEqual(AddressablesState.Hash(json, "addr1:"), AddressablesState.HashSnapshot(state.Document, "addr1:", out long bytes));
            Assert.AreEqual(Encoding.UTF8.GetByteCount(json), bytes);
        }

        [Test]
        public void RegistrationReservesSnapshotAndLabelGrowth()
        {
            var state = AddressablesState.Capture(new JObject { ["settings_path"] = settingsPath });
            const string path = "Assets/Proposed.prefab";
            var labels = (JArray)state.Document["entries"].Single(row => (string)row["guid"] == assetGuid)["labels"];
            while (labels.Count < 64)
                labels.Add("test" + labels.Count);
            Assert.Throws<AddressablesException>(() => state.RequireRegistrationCapacity(assetGuid, path, label: "new"));
            var defined = (JArray)state.Document["labels"];
            while (defined.Count < 256)
                defined.Add("test" + defined.Count);
            Assert.Throws<AddressablesException>(() => state.RequireRegistrationCapacity(null, path, label: "new"));
            var type = typeof(AddressablesState);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            type.GetField("characters", flags).SetValue(state, 16 * 1024 * 1024 - 72);
            Assert.Throws<AddressablesException>(() => state.RequireRegistrationCapacity(null, path, "a"));
            Assert.Throws<AddressablesException>(() => state.RequireReplacement("x", new string('b', 80)));
            type.GetField("characters", flags).SetValue(state, 0);
            type.GetField("snapshotBytes", flags).SetValue(state, 64L * 1024 * 1024 - 32);
            Assert.Throws<AddressablesException>(() => state.RequireRegistrationCapacity(null, path));
            type.GetField("snapshotBytes", flags).SetValue(state, 64L * 1024 * 1024);
            Assert.Throws<AddressablesException>(() => state.RequireMove("A", "B", 1, 1));
            Assert.DoesNotThrow(() => state.RequireMove("A", "B", 1, 0));
            Assert.DoesNotThrow(() => state.RequireMove("A", "B", 2, 1));
            type.GetField("snapshotBytes", flags).SetValue(state, 64L * 1024 * 1024 - 1);
            Assert.DoesNotThrow(() => state.RequireMove("A", "B", 1, 1));
            type.GetField("snapshotBytes", flags).SetValue(state, 0L);
            while (state.Entries.Count < AddressablesState.ExplicitEntryLimit - 1)
                state.Entries.Add(state.Entries.Count.ToString(), null);
            Assert.DoesNotThrow(() => state.RequireRegistrationCapacity(null, path));
            state.Entries.Add("final", null);
            Assert.Throws<AddressablesException>(() => state.RequireRegistrationCapacity(null, path));
            Assert.DoesNotThrow(() => state.RequireRegistrationCapacity(assetGuid, path));
        }

        [Test, Explicit("Fills a native settings snapshot to exactly 64 MiB with escaped addresses in a disposable Editor.")]
        public void LastByteOfSnapshotIsReservedForGroupMoveBeforeUndo()
        {
            const long limit = 64L * 1024 * 1024;
            var inspect = new JObject { ["settings_path"] = settingsPath, ["action"] = "inspect" };
            var bytes = typeof(AddressablesState).GetField("snapshotBytes", BindingFlags.Instance | BindingFlags.NonPublic);
            AddressablesState Capture() => AddressablesState.Capture(inspect);
            long Size(AddressablesState snapshot) => (long)bytes.GetValue(snapshot);
            string Owner() => (string)Get(Get(Invoke(settings, "FindAssetEntry", assetGuid), "parentGroup"), "Guid");
            string source = (string)Get(first, "Guid");
            string destination = (string)Get(second, "Guid");
            JObject Move(string revision) =>
                Call(
                    "move_entry",
                    new JObject
                    {
                        ["entry_guid"] = assetGuid,
                        ["group_guid"] = destination,
                        ["expected_revision"] = revision,
                    }
                );

            // Moving the only remaining entry to a nonempty group adds one comma.
            Invoke(settings, "CreateOrMoveEntry", (string)Get(other, "guid"), second, false, false);
            var padding = Invoke(settings, "CreateGroup", "Padding", false, false, false, null, Array.Empty<Type>());
            var entries = new object[22200];
            for (int i = 0; i < entries.Length; i++)
            {
                entries[i] = Invoke(settings, "CreateOrMoveEntry", Guid.NewGuid().ToString("N"), padding, false, false);
                Invoke(entries[i], "SetAddress", "S" + i.ToString("D5"), false);
            }
            // One escaped line separator costs six bytes. Reserve the final ASCII address for trimming one byte.
            long remaining = limit - Size(Capture());
            for (int i = 0; i < entries.Length - 1 && remaining > 0; i++)
            {
                int escaped = (int)Math.Min(remaining / 6, 500);
                int plain = (int)(remaining % 6);
                Invoke(entries[i], "SetAddress", "S" + i.ToString("D5") + new string('\u2028', escaped) + new string('x', plain), false);
                remaining -= escaped * 6 + plain;
            }
            Assert.AreEqual(0, remaining);
            var full = Capture();
            Assert.AreEqual(limit, Size(full));
            int[] DirtyCounts() => new[] { first, second, settings }.Select(item => EditorUtility.GetDirtyCount((UnityEngine.Object)item)).ToArray();
            int[] before = DirtyCounts();
            int undo = Undo.GetCurrentGroup();
            var refused = Move(full.Revision);
            Assert.IsFalse((bool)refused["success"]);
            StringAssert.Contains("addressables_budget_exceeded", refused.ToString());
            Assert.AreEqual(undo, Undo.GetCurrentGroup(), "Refusal must precede Undo registration.");
            Assert.AreEqual(source, Owner());
            CollectionAssert.AreEqual(before, DirtyCounts());
            Assert.AreEqual(full.Revision, Capture().Revision);

            Invoke(entries[entries.Length - 1], "SetAddress", "short", false);
            var prior = Capture();
            Assert.AreEqual(limit - 1, Size(prior));
            var moved = Move(prior.Revision);
            Assert.IsTrue((bool)moved["success"], moved.ToString());
            var after = Capture();
            Assert.AreEqual(limit, Size(after));
            Assert.AreEqual(after.Revision, (string)moved["data"]["revision"]);
            Assert.AreEqual(destination, Owner());
            Undo.PerformUndo();
            Assert.AreEqual(source, Owner());
            Assert.AreEqual(prior.Revision, Capture().Revision);
        }

        [Test]
        public void PreflightCountsEntriesAcrossGroupsWithoutLimitingInspection()
        {
            int existing = ((IEnumerable)Get(first, "entries")).Cast<object>().Count();
            for (int i = existing; i < 256; i++)
                Assert.IsNotNull(Invoke(settings, "CreateOrMoveEntry", Guid.NewGuid().ToString("N"), i % 2 == 0 ? first : second, false, false));
            var request = new JObject { ["action"] = "preflight", ["settings_path"] = settingsPath };
            Assert.DoesNotThrow(() => AddressablesState.Capture(request));
            Assert.IsNotNull(Invoke(settings, "CreateOrMoveEntry", Guid.NewGuid().ToString("N"), second, false, false));
            Assert.AreEqual("addressables_budget_exceeded", Assert.Throws<AddressablesException>(() => AddressablesState.Capture(request)).Code);
            var result = Call("preflight");
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("addressables_budget_exceeded", result.ToString());
            request["action"] = "inspect";
            Assert.GreaterOrEqual(AddressablesState.Capture(request).Entries.Count, 257);
        }

        [TestCase(4095)]
        [TestCase(4096)]
        public void PrefabWorkflowChecksExplicitCapacityBeforeCopy(int count)
        {
            string key = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            int existing = ((IEnumerable)Get(first, "entries")).Cast<object>().Count();
            for (int i = existing; i < count; i++)
                Assert.IsNotNull(Invoke(settings, "CreateOrMoveEntry", Guid.NewGuid().ToString("N"), first, false, false));
            var result = RequestPreview(key, out string destination);
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual("created", (string)Workflow(key, "create_prefab").SelectToken("data.state"));
            var registered = Workflow(key, "register_prefab");
            Assert.AreEqual("registered", (string)registered.SelectToken("data.state"), registered.ToString());
            Assert.AreEqual("registered", (string)Workflow(key, "register_prefab").SelectToken("data.state"));
            Assert.AreEqual(count + 1, ((IEnumerable)Get(first, "entries")).Cast<object>().Count());
        }

        private static void SendWorkflow(TcpClient peer, string key, string action)
        {
            SendAddressables(peer, new JObject { ["action"] = action, ["checkpoint"] = key });
        }

        private static void SendAddressables(TcpClient peer, JObject args)
        {
            var request = new JObject { ["type"] = "manage_addressables", ["params"] = args };
            StdioPeer.SendFrame(peer.GetStream(), Encoding.UTF8.GetBytes(request.ToString(Newtonsoft.Json.Formatting.None)));
        }

        private static Task<JObject> ReadWorkflow(TcpClient peer) =>
            Task.Run(() =>
            {
                var wire = JObject.Parse(Encoding.UTF8.GetString(StdioPeer.ReadFrame(peer.GetStream(), 10000)));
                Assert.AreEqual("success", wire.Value<string>("status"), wire.ToString());
                return (JObject)wire["result"];
            });

        private static IEnumerator WaitFor(Func<bool> predicate)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (!predicate() && timer.Elapsed < TimeSpan.FromSeconds(20))
                yield return null;
            Assert.IsTrue(predicate(), "The owned Editor transport did not settle.");
        }

        [UnityTest, Explicit("Requires a disposable batch Editor and its own authenticated loopback bridge.")]
        public IEnumerator PrefabRegistrationRecoversDroppedCreationResponseWithoutDuplicatingNativeWrites()
        {
            string key = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            string destination = PreviewPrefab(key);
            Assert.IsFalse(StdioBridgeHost.IsRunning, "An owned idle Editor is required.");
            string token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            StdioBridgeHost.StartOwned(0, token);
            JObject status;
            try
            {
                int port = StdioBridgeHost.GetCurrentPort();
                var firstClient = Task.Run(() => StdioPeer.ConnectProgressPeer(port, token, null, out _));
                yield return WaitFor(() => firstClient.IsCompleted);
                using (var peer = firstClient.GetAwaiter().GetResult())
                {
                    SendWorkflow(peer, key, "create_prefab");
                    yield return WaitFor(() => !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(destination)));
                    // Disconnect without reading the first delivery, after the actual import.
                }
                var secondClient = Task.Run(() => StdioPeer.ConnectProgressPeer(port, token, null, out _));
                yield return WaitFor(() => secondClient.IsCompleted);
                using (var peer = secondClient.GetAwaiter().GetResult())
                {
                    SendWorkflow(peer, key, "prefab_status");
                    var read = Task.Run(() => JObject.Parse(Encoding.UTF8.GetString(StdioPeer.ReadFrame(peer.GetStream(), 10000))));
                    yield return WaitFor(() => read.IsCompleted);
                    var wire = read.GetAwaiter().GetResult();
                    Assert.AreEqual("success", wire.Value<string>("status"), wire.ToString());
                    status = (JObject)wire["result"];
                    Assert.AreEqual("created", (string)status["data"]["state"], status.ToString());
                    SendWorkflow(peer, key, "register_prefab");
                    read = Task.Run(() => JObject.Parse(Encoding.UTF8.GetString(StdioPeer.ReadFrame(peer.GetStream(), 10000))));
                    yield return WaitFor(() => read.IsCompleted);
                    wire = read.GetAwaiter().GetResult();
                    Assert.AreEqual("registered", (string)wire.SelectToken("result.data.state"), wire.ToString());
                }
            }
            finally
            {
                StdioBridgeHost.Stop();
            }
            string guid = AssetDatabase.AssetPathToGUID(destination);
            Assert.IsNotEmpty(guid);
            Assert.AreNotEqual(AssetDatabase.AssetPathToGUID(root + "/Template.prefab"), guid);
            Assert.AreEqual(guid, status["data"].Value<string>("prefab_guid"), status.ToString());
            Assert.AreEqual("created", status["data"].Value<string>("state"));
            Assert.IsFalse(Workflow(new string('f', 64), "register_prefab").Value<bool>("success"));
            Assert.AreEqual("registered", Workflow(key, "create_prefab")["data"].Value<string>("state"));
            foreach (var action in new[] { "register_prefab", "register_prefab", "prefab_status" })
            {
                var result = Workflow(key, action);
                Assert.AreEqual("registered", result["data"].Value<string>("state"), result.ToString());
                Assert.IsEmpty((JArray)result["data"]["outstanding_steps"]);
            }
            var entries = ((IEnumerable)Get(first, "entries")).Cast<object>().Where(item => (string)Get(item, "guid") == guid).ToArray();
            Assert.AreEqual(1, entries.Length);
            Assert.AreEqual(destination, Get(entries[0], "address"));
            Assert.AreEqual(1, Directory.GetFiles(root, "Result*.prefab").Length);
            Debug.Log(
                "Prefab recovery confirmed new GUID "
                    + guid
                    + ", one asset, one saved explicit entry in "
                    + AssetDatabase.GetAssetPath((UnityEngine.Object)first)
            );
        }

        [Test]
        public void PrefabRegistrationPreservesInterveningAddressEditAndReportsOutstandingStep()
        {
            string key = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            string destination = PreviewPrefab(key);
            Workflow(key, "create_prefab");
            Invoke(entry, "SetAddress", "manual/intervening", true);
            var result = Workflow(key, "register_prefab");
            Assert.AreEqual("conflict", result["data"].Value<string>("state"), result.ToString());
            StringAssert.Contains("Addressables revision changed", result["data"].Value<string>("detail"));
            CollectionAssert.AreEqual(new[] { "create_prefab" }, ((JArray)result["data"]["completed_steps"]).Values<string>());
            CollectionAssert.AreEqual(new[] { "register_prefab" }, ((JArray)result["data"]["outstanding_steps"]).Values<string>());
            Assert.AreEqual("manual/intervening", Get(entry, "address"));
            Assert.IsNull(Invoke(settings, "FindAssetEntry", AssetDatabase.AssetPathToGUID(destination)));
        }

        [UnityTest, Explicit("Requires two simultaneously authenticated clients in a disposable Editor.")]
        public IEnumerator CompetingPrefabClientsPreserveOneCopyAndInterveningMetadataEdit()
        {
            string firstKey = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            string secondKey = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            string destination = PreviewPrefab(firstKey);
            var preview = Workflow(
                secondKey,
                "preview_prefab",
                new JObject
                {
                    ["source_prefab"] = root + "/Template.prefab",
                    ["prefab_path"] = destination,
                    ["settings_path"] = settingsPath,
                    ["group_guid"] = (string)Get(first, "m_GUID"),
                }
            );
            Assert.IsTrue(preview.Value<bool>("success"), preview.ToString());
            string token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            Assert.IsFalse(StdioBridgeHost.IsRunning);
            StdioBridgeHost.StartOwned(0, token);
            try
            {
                int port = StdioBridgeHost.GetCurrentPort();
                var connections = Task.WhenAll(
                    Task.Run(() => StdioPeer.ConnectProgressPeer(port, token, null, out _)),
                    Task.Run(() => StdioPeer.ConnectProgressPeer(port, token, null, out _))
                );
                yield return WaitFor(() => connections.IsCompleted);
                var clients = connections.GetAwaiter().GetResult();
                using var a = clients[0];
                using var b = clients[1];
                SendWorkflow(a, firstKey, "create_prefab");
                SendWorkflow(b, secondKey, "create_prefab");
                var settled = Task.WhenAll(ReadWorkflow(a), ReadWorkflow(b));
                yield return WaitFor(() => settled.IsCompleted);
                var responses = settled.GetAwaiter().GetResult();
                int winner = Array.FindIndex(responses, row => row.Value<bool>("success"));
                Assert.AreNotEqual(-1, winner);
                Assert.AreEqual("created", (string)responses[winner].SelectToken("data.state"));
                Assert.AreEqual("destination_vacant", (string)responses[1 - winner].SelectToken("data.conflict.field"));
                string guid = AssetDatabase.AssetPathToGUID(destination);
                Assert.AreEqual(guid, (string)responses[winner].SelectToken("data.prefab_guid"));
                SendAddressables(
                    clients[1 - winner],
                    new JObject
                    {
                        ["action"] = "set_address",
                        ["settings_path"] = settingsPath,
                        ["expected_revision"] = preview["data"]["settings_revision"],
                        ["entry_guid"] = assetGuid,
                        ["address"] = "manual/competing-client",
                    }
                );
                var edit = ReadWorkflow(clients[1 - winner]);
                yield return WaitFor(() => edit.IsCompleted);
                var edited = edit.GetAwaiter().GetResult();
                Assert.IsTrue(edited.Value<bool>("success"), edited.ToString());
                SendWorkflow(clients[winner], winner == 0 ? firstKey : secondKey, "register_prefab");
                var read = ReadWorkflow(clients[winner]);
                yield return WaitFor(() => read.IsCompleted);
                var refused = read.GetAwaiter().GetResult();
                Assert.AreEqual("settings_revision", (string)refused.SelectToken("data.conflict.field"), refused.ToString());
                Assert.AreEqual((string)preview.SelectToken("data.settings_revision"), (string)refused.SelectToken("data.conflict.expected"));
                Assert.AreEqual((string)edited.SelectToken("data.revision"), (string)refused.SelectToken("data.conflict.observed"));
                Assert.AreEqual("manual/competing-client", Get(Invoke(settings, "FindAssetEntry", assetGuid), "address"));
                Assert.IsNull(Invoke(settings, "FindAssetEntry", guid));
                Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(destination));
                Assert.AreEqual(1, Directory.GetFiles(root, "Result*.prefab").Length);
            }
            finally
            {
                StdioBridgeHost.Stop();
            }
        }

        [Test]
        public void PrefabCancellationAndDestinationCollisionPreserveExistingAssets()
        {
            string key = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            string destination = PreviewPrefab(key);
            Assert.IsTrue(AssetDatabase.CopyAsset(root + "/Template.prefab", destination));
            string foreignGuid = AssetDatabase.AssetPathToGUID(destination);
            Assert.AreEqual("conflict", Workflow(key, "create_prefab")["data"].Value<string>("state"));
            Assert.AreEqual("cancelled", Workflow(key, "cancel_prefab")["data"].Value<string>("state"));
            Assert.AreEqual("cancelled", Workflow(key, "register_prefab")["data"].Value<string>("state"));
            Assert.AreEqual(foreignGuid, AssetDatabase.AssetPathToGUID(destination));
            Assert.IsNull(Invoke(settings, "FindAssetEntry", foreignGuid));
        }

        private const string ReloadEvidence = "MCPForUnity.Tests.PrefabWorkflowReload";

        [Test]
        public void CancellationDuringNativeImportObservesRunningAndRetainsSettledCreation()
        {
            string key = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            string destination = PreviewPrefab(key);
            string running = null;
            PrefabWorkflowImportObserver.Imported = paths =>
            {
                if (paths.Contains(destination))
                    running = (string)Workflow(key, "cancel_prefab")["data"]["state"];
            };
            try
            {
                var settlement = Workflow(key, "create_prefab");
                Assert.AreEqual("running", running, settlement.ToString());
                Assert.AreEqual("cancelled", (string)settlement["data"]["state"]);
                Assert.AreEqual(AssetDatabase.AssetPathToGUID(destination), (string)settlement["data"]["prefab_guid"]);
                Assert.IsNull(Invoke(settings, "FindAssetEntry", (string)settlement["data"]["prefab_guid"]));
                Assert.AreEqual("cancelled", (string)Workflow(key, "register_prefab")["data"]["state"]);
            }
            finally
            {
                PrefabWorkflowImportObserver.Imported = null;
            }
        }

        private static void SimulatePriorPrefabSession(string key, bool cancelled)
        {
            var workflowType = typeof(ManageAddressables).Assembly.GetType("MCPForUnity.Editor.Tools.Addressables.AddressablePrefabWorkflow", true);
            const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
            object record = workflowType.GetMethod("ReadEvidence", PrivateStatic).Invoke(null, new object[] { key });
            record.GetType().GetField("session").SetValue(record, Guid.NewGuid().ToString("N"));
            record.GetType().GetField("cancellationRequested").SetValue(record, cancelled);
            workflowType.GetMethod("PersistEvidence", PrivateStatic).Invoke(null, new[] { key, record, null, null });
        }

        [Test]
        public void ReconciliationVerifiesSavedRegistrationWhenCancellationArrivedTooLate()
        {
            string key = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            string destination = PreviewPrefab(key);
            Assert.AreEqual("created", (string)Workflow(key, "create_prefab").SelectToken("data.state"));
            var saved = Workflow(key, "register_prefab");
            Assert.AreEqual("registered", (string)saved.SelectToken("data.state"), saved.ToString());
            // Model the terminal record with a late cancellation from a previous process. Keep the
            // actual saved entry, GUID and digests so the public reconciliation must verify them.
            SimulatePriorPrefabSession(key, true);
            var observed = Workflow(key, "reconcile_prefab");
            Assert.AreEqual("registered", (string)observed.SelectToken("data.state"), observed.ToString());
            Assert.IsTrue((bool)observed.SelectToken("data.cancellation_requested"));
            Assert.AreEqual(destination, (string)observed.SelectToken("data.reconciliation.observed_entry_address"));
            CollectionAssert.AreEqual(new[] { "create_prefab", "register_prefab" }, observed.SelectToken("data.completed_steps").Values<string>());
            Assert.IsFalse((bool)observed.SelectToken("data.reconciliation.replan_available"));

            var savedEntry = Invoke(settings, "FindAssetEntry", (string)saved.SelectToken("data.prefab_guid"));
            Invoke(savedEntry, "SetAddress", "manual/after-registration", true);
            var changed = Workflow(key, "reconcile_prefab");
            Assert.AreEqual("conflict", (string)changed.SelectToken("data.state"), changed.ToString());
            Assert.AreEqual("registered_entry_matches", (string)changed.SelectToken("data.conflict.field"));
            Assert.AreEqual("manual/after-registration", (string)Get(savedEntry, "address"));
        }

        private static readonly string DomainIdentity = Guid.NewGuid().ToString("N");
        private static string RestartEvidence => Path.Combine(Application.dataPath, "..", "Library", "McpPrefabWorkflowRestart.json");

        [UnityTest, Explicit("Stages a process-bound checkpoint in a disposable Editor and actually reloads its domain.")]
        public IEnumerator PrefabCheckpointSurvivesDomainReload()
        {
            Assert.IsTrue(Application.isBatchMode);
            Assert.IsFalse(File.Exists(RestartEvidence), "Preserve any existing restart evidence.");
            foreach (var owned in new[] { first, second, settings }.Cast<UnityEngine.Object>())
            {
                EditorUtility.SetDirty(owned);
                AssetDatabase.SaveAssetIfDirty(owned);
            }
            string key = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            string destination = PreviewPrefab(key);
            var created = Workflow(key, "create_prefab");
            Assert.AreEqual("created", (string)created["data"]["state"], created.ToString());
            string uncertainKey = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            string uncertainPath = root + "/Uncertain.prefab";
            Assert.IsTrue(
                Workflow(
                        uncertainKey,
                        "preview_prefab",
                        new JObject
                        {
                            ["source_prefab"] = root + "/Template.prefab",
                            ["prefab_path"] = uncertainPath,
                            ["settings_path"] = settingsPath,
                            ["group_guid"] = (string)Get(first, "m_GUID"),
                        }
                    )
                    .Value<bool>("success")
            );
            var workflowType = typeof(ManageAddressables).Assembly.GetType("MCPForUnity.Editor.Tools.Addressables.AddressablePrefabWorkflow", true);
            const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
            object fence = null;
            PrefabWorkflowImportObserver.Imported = paths =>
            {
                if (paths.Contains(uncertainPath))
                    fence = workflowType.GetMethod("ReadEvidence", PrivateStatic).Invoke(null, new object[] { uncertainKey });
            };
            try
            {
                Assert.AreEqual("created", (string)Workflow(uncertainKey, "create_prefab").SelectToken("data.state"));
            }
            finally
            {
                PrefabWorkflowImportObserver.Imported = null;
            }
            Assert.IsNotNull(fence, "Observe the durable pre-settlement fence during actual native import.");
            Assert.AreEqual("creating", (string)fence.GetType().GetField("phase").GetValue(fence));
            var records = (JObject)workflowType.GetMethod("ReadJournal", PrivateStatic).Invoke(null, null);
            var record = records
                .Properties()
                .Select(p => (JObject)p.Value)
                .Single(r => (string)JObject.Parse((string)r["payload"]).SelectToken("intent.prefab_path") == uncertainPath);
            var verifier = workflowType.GetMethod("VerifyEvidence", PrivateStatic);
            Assert.IsNotNull(verifier.Invoke(null, new object[] { uncertainKey, record }));
            Assert.Throws<TargetInvocationException>(() => verifier.Invoke(null, new object[] { key, record }));
            record["payload"] = (string)record["payload"] + " ";
            var tampered = Assert.Throws<TargetInvocationException>(() => verifier.Invoke(null, new object[] { uncertainKey, record }));
            StringAssert.Contains("integrity check", tampered.InnerException.Message);
            // Reproduce a lost final journal write using the actual pre-settlement evidence, while
            // leaving Unity's imported asset in place. No runtime crash or replay is required.
            workflowType.GetMethod("PersistEvidence", PrivateStatic).Invoke(null, new[] { uncertainKey, fence, null, null });
            var marker = new JObject
            {
                ["key"] = key,
                ["domain"] = DomainIdentity,
                ["session"] = created["data"]["editor_session_id"],
                ["guid"] = AssetDatabase.AssetPathToGUID(destination),
                ["destination"] = destination,
                ["hash"] = created["data"]["prefab_hash"],
                ["root"] = root,
                ["root_guid"] = rootGuid,
                ["settings_path"] = settingsPath,
                ["uncertain_key"] = uncertainKey,
                ["uncertain_guid"] = AssetDatabase.AssetPathToGUID(uncertainPath),
            };
            SessionState.SetString(ReloadEvidence, marker.ToString());
            EditorUtility.RequestScriptReload();
            yield return new WaitForDomainReload();
            marker = JObject.Parse(SessionState.GetString(ReloadEvidence, ""));
            Assert.AreNotEqual((string)marker["domain"], DomainIdentity, "The Editor must actually reload its managed domain.");
            var observed = Workflow((string)marker["key"], "prefab_status");
            Assert.AreEqual((string)marker["session"], (string)observed["data"]["editor_session_id"], observed.ToString());
            Assert.AreEqual((string)marker["guid"], (string)observed["data"]["prefab_guid"]);
            Assert.AreEqual("created", (string)observed["data"]["state"], observed.ToString());
            using (var file = new FileStream(RestartEvidence, FileMode.CreateNew, FileAccess.Write))
            using (var writer = new StreamWriter(file))
                writer.Write(marker.ToString());
            SessionState.EraseString(ReloadEvidence);
            // Preserve the handoff root only. SetUp can create another fixture after reload.
            if (root == (string)marker["root"])
            {
                Assert.AreEqual((string)marker["root_guid"], rootGuid);
                root = null;
            }
        }

        [Test, Explicit("Second Editor process in the disposable prefab recovery profile.")]
        public void ReplacementEditorRefusesPriorPrefabCheckpoint()
        {
            Assert.IsTrue(Application.isBatchMode);
            var marker = JObject.Parse(File.ReadAllText(RestartEvidence));
            Assert.AreNotEqual((string)marker["session"], MCPForUnity.Editor.Services.Transport.CommandResumeState.SessionId);
            string currentKey = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            string oldKey = (string)marker["key"];
            string priorRoot = (string)marker["root"];
            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(priorRoot, @"\AAssets/__McpAddressables_[0-9a-f]{32}\z"));
            Assert.AreEqual((string)marker["root_guid"], AssetDatabase.AssetPathToGUID(priorRoot));
            string destination = priorRoot + "/Result.prefab";
            string guid = (string)marker["guid"];
            Assert.AreEqual(destination, (string)marker["destination"]);
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(destination));
            var originalSettings = AssetDatabase.LoadAssetAtPath((string)marker["settings_path"], settingsType);
            string uncertainKey = (string)marker["uncertain_key"];
            string uncertainGuid = (string)marker["uncertain_guid"];
            var uncertain = Workflow(uncertainKey, "reconcile_prefab");
            Assert.AreEqual("unknown", (string)uncertain.SelectToken("data.state"), uncertain.ToString());
            Assert.AreEqual(uncertainGuid, (string)uncertain.SelectToken("data.reconciliation.observed_prefab_guid"));
            Assert.IsFalse((bool)uncertain.SelectToken("data.reconciliation.replan_available"));
            Assert.IsFalse(
                Workflow(currentKey, "replan_prefab", new JObject { ["previous_checkpoint"] = uncertainKey, ["expected_observation"] = new string('0', 64) })
                    .Value<bool>("success")
            );
            Assert.AreEqual("unknown", (string)Workflow(uncertainKey, "create_prefab").SelectToken("data.state"));
            Assert.AreEqual(uncertainGuid, AssetDatabase.AssetPathToGUID(priorRoot + "/Uncertain.prefab"));
            Assert.IsNull(Invoke(originalSettings, "FindAssetEntry", uncertainGuid));
            foreach (string action in new[] { "create_prefab", "register_prefab", "prefab_status" })
                Assert.AreEqual("unknown", (string)Workflow(oldKey, action).SelectToken("data.state"));
            var observed = Workflow(oldKey, "reconcile_prefab");
            Assert.AreEqual("created", (string)observed.SelectToken("data.state"), observed.ToString());
            Assert.AreEqual(guid, (string)observed.SelectToken("data.reconciliation.observed_prefab_guid"));
            Assert.AreEqual((string)marker["hash"], (string)observed.SelectToken("data.reconciliation.observed_prefab_hash"));
            Assert.AreEqual((string)marker["session"], (string)observed.SelectToken("data.reconciliation.recorded_editor_session_id"));
            Assert.IsTrue((bool)observed.SelectToken("data.reconciliation.replan_available"));
            Assert.IsNull(Invoke(originalSettings, "FindAssetEntry", guid));
            string digest = (string)observed.SelectToken("data.reconciliation.observation");
            var approval = new JObject { ["previous_checkpoint"] = oldKey, ["expected_observation"] = new string('0', 64) };
            Assert.IsFalse(Workflow(currentKey, "replan_prefab", approval).Value<bool>("success"));
            approval["expected_observation"] = digest;
            Assert.IsFalse(Workflow(oldKey, "replan_prefab", approval).Value<bool>("success"));
            Assert.AreEqual("unknown", (string)Workflow(currentKey, "register_prefab").SelectToken("data.state"));
            var replanned = Workflow(currentKey, "replan_prefab", approval);
            Assert.AreEqual("created", (string)replanned.SelectToken("data.state"), replanned.ToString());
            string originalWorkflow = (string)observed.SelectToken("data.handoff.workflow_id");
            string successorWorkflow = (string)replanned.SelectToken("data.handoff.workflow_id");
            Assert.That(originalWorkflow, Does.Match("^[0-9a-f]{64}$"));
            Assert.That(successorWorkflow, Does.Match("^[0-9a-f]{64}$"));
            Assert.AreNotEqual(oldKey, originalWorkflow);
            Assert.AreNotEqual(currentKey, successorWorkflow);
            Assert.AreNotEqual(originalWorkflow, successorWorkflow);
            Assert.AreEqual(originalWorkflow, (string)replanned.SelectToken("data.handoff.previous_workflow_id"));
            Assert.AreEqual((string)observed.SelectToken("data.handoff.observation_id"), (string)replanned.SelectToken("data.handoff.approved_observation_id"));
            Assert.IsNull(Invoke(originalSettings, "FindAssetEntry", guid), "Approval itself must not register an entry.");
            string anotherKey = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            var duplicate = Workflow(anotherKey, "replan_prefab", approval);
            Assert.AreEqual("blocked", (string)duplicate.SelectToken("data.state"), duplicate.ToString());
            Assert.IsTrue((bool)duplicate.SelectToken("data.reconciliation.continuation_claimed"));
            Assert.IsFalse((bool)Workflow(oldKey, "reconcile_prefab").SelectToken("data.reconciliation.replan_available"));
            Assert.AreEqual("unknown", (string)Workflow(anotherKey, "register_prefab").SelectToken("data.state"));
            Assert.AreEqual("created", (string)Workflow(currentKey, "replan_prefab", approval).SelectToken("data.state"));
            Assert.AreEqual("unknown", (string)Workflow(oldKey, "register_prefab").SelectToken("data.state"));
            Assert.AreEqual("created", (string)Workflow(currentKey, "create_prefab").SelectToken("data.state"));
            var resumed = Workflow(currentKey, "register_prefab");
            Assert.AreEqual("registered", (string)resumed.SelectToken("data.state"));
            Assert.AreEqual("register_prefab", (string)resumed.SelectToken("data.handoff.action"));
            Assert.AreEqual("registered", (string)resumed.SelectToken("data.handoff.phase"));
            Assert.AreEqual(successorWorkflow, (string)resumed.SelectToken("data.handoff.workflow_id"));
            Assert.AreEqual(originalWorkflow, (string)resumed.SelectToken("data.handoff.previous_workflow_id"));
            Assert.AreEqual(destination, (string)Get(Invoke(originalSettings, "FindAssetEntry", guid), "address"));
            var stale = Workflow(anotherKey, "replan_prefab", approval);
            Assert.AreEqual("conflict", (string)stale.SelectToken("data.state"), stale.ToString());
            Assert.AreEqual("unknown", (string)Workflow(anotherKey, "create_prefab").SelectToken("data.state"));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(destination));
            Assert.AreEqual(1, Directory.GetFiles(priorRoot, "Result*.prefab").Length);
            Assert.AreEqual((string)marker["root_guid"], AssetDatabase.AssetPathToGUID(priorRoot));
            Assert.IsTrue(AssetDatabase.DeleteAsset(priorRoot), "Only the previous phase's verified fixture-owned root is removed.");
        }

        private static void SameAsset(UnityEngine.Object before, UnityEngine.Object after)
        {
            Assert.IsTrue(before == after, "Unity native object identity must be preserved.");
            Assert.AreEqual(before.GetInstanceIDCompat(), after.GetInstanceIDCompat());
            Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(before, out string guid, out long id));
            Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(after, out string nextGuid, out long nextId));
            Assert.AreEqual(guid, nextGuid);
            Assert.AreEqual(id, nextId);
        }

        [Test]
        public void LegacyProviderReadsSettingsAndRefusesUnavailableLayout()
        {
            if (settingsType.Assembly.GetType("UnityEditor.AddressableAssets.Build.Layout.BuildLayout") != null)
                Assert.Ignore("This profile exercises the installed provider without a native JSON BuildLayout.");
            CheckRefusalPreservesNativeSettings(before =>
            {
                JObject response = JObject.FromObject(
                    ManageAddressables.HandleCommand(
                        new JObject { ["action"] = "analyze_layout", ["layout_path"] = "Library/MCPForUnity/Addressables/layout.json" }
                    )
                );
                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                Assert.AreEqual("addressables_api_unsupported", response.Value<string>("code"), response.ToString());
                StringAssert.Contains("analyze_layout", response["data"].Value<string>("message"));
            });
        }

        [Test]
        public void MoveToReadOnlyGroupFailsBeforeUndo()
        {
            var readOnlyGroup = Invoke(settings, "CreateGroup", "OwnedReadOnly", false, true, false, null, Array.Empty<Type>());
            string groupGuid = (string)Get(readOnlyGroup, "m_GUID");
            Assert.IsTrue(Read("groups")["items"].Single(g => g.Value<string>("guid") == groupGuid).Value<bool>("read_only"));
            CheckRefusalPreservesNativeSettings(before =>
            {
                var move = Call(
                    "move_entry",
                    new JObject
                    {
                        ["entry_guid"] = assetGuid,
                        ["group_guid"] = groupGuid,
                        ["expected_revision"] = before["revision"],
                    }
                );
                Assert.IsFalse(move.Value<bool>("success"), move.ToString());
                Assert.AreEqual("addressables_read_only", move.Value<string>("code"), move.ToString());
            });
        }

        // Only the mutation receiver is reduced. The snapshot, backing assets and providers remain native.
        private sealed class EntryWithoutWriter
        {
            private readonly object native;

            internal EntryWithoutWriter(object native) => this.native = native;

            public bool ReadOnly => (bool)Get(native, "ReadOnly");
            public object parentGroup => Get(native, "parentGroup");
        }

        [Test]
        public void MissingEntryWriterPreservesNativeSettingsAndUndo()
        {
            CheckRefusalPreservesNativeSettings(before =>
            {
                var request = new JObject
                {
                    ["action"] = "set_address",
                    ["settings_path"] = settingsPath,
                    ["expected_revision"] = before["revision"],
                    ["entry_guid"] = assetGuid,
                    ["address"] = "owned/changed",
                };
                var state = AddressablesState.Capture(request);
                Assert.AreSame(entry, state.Entries[assetGuid]);
                state.Entries[assetGuid] = new EntryWithoutWriter(entry);
                var error = Assert.Throws<AddressablesException>(() => AddressablesEdit.Apply(state, request));
                Assert.AreEqual("addressables_api_unsupported", error.Code);
                StringAssert.Contains("set_address", error.Message);
                StringAssert.Contains("SetAddress", error.Message);
            });
        }

        private void CheckRefusalPreservesNativeSettings(Action<JObject> attempt)
        {
            var before = Read();
            var bytes = Directory.GetFiles(root, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);
            var dirty = new[] { (UnityEngine.Object)settings, (UnityEngine.Object)first }.ToDictionary(obj => obj, EditorUtility.IsDirty);
            int undo = Undo.GetCurrentGroup();
            attempt(before);
            Assert.AreEqual(undo, Undo.GetCurrentGroup(), "Refusal must precede Undo registration.");
            Assert.IsTrue(JToken.DeepEquals(before, Read()));
            Assert.AreSame(entry, Invoke(settings, "FindAssetEntry", assetGuid));
            SameAsset((UnityEngine.Object)settings, AssetDatabase.LoadMainAssetAtPath(settingsPath));
            SameAsset((UnityEngine.Object)first, (UnityEngine.Object)Get(entry, "parentGroup"));
            foreach (var pair in dirty)
                Assert.AreEqual(pair.Value, EditorUtility.IsDirty(pair.Key));
            CollectionAssert.AreEquivalent(bytes.Keys, Directory.GetFiles(root, "*", SearchOption.AllDirectories));
            foreach (var pair in bytes)
                CollectionAssert.AreEqual(pair.Value, File.ReadAllBytes(pair.Key), pair.Key);
        }

        [Test]
        public void PagedEntriesGroupsProfilesPreserveNativeIdentityAndLabels()
        {
            var bytes = Directory.GetFiles(root, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);
            bool dirty = EditorUtility.IsDirty((UnityEngine.Object)settings);
            JObject firstPage = Read("entries", 1, 1);
            Assert.AreEqual(2, firstPage.Value<int>("total"));
            JObject lastPage = Read("entries", 2, 1, firstPage.Value<string>("revision"));
            string[] guids = ((JArray)firstPage["items"]).Concat((JArray)lastPage["items"]).Select(t => t.Value<string>("guid")).ToArray();
            CollectionAssert.AreEquivalent(new[] { assetGuid, (string)Get(other, "guid") }, guids);
            Assert.AreEqual(2, guids.Distinct().Count());
            Assert.GreaterOrEqual(Read("groups").Value<int>("total"), 2);
            Assert.Greater(Read("profiles").Value<int>("total"), 0);
            CollectionAssert.AreEqual(new[] { "owned-label" }, Labels(entry));
            SameAsset((UnityEngine.Object)settings, AssetDatabase.LoadMainAssetAtPath(settingsPath));
            Assert.AreEqual(UnityEditor.PackageManager.PackageInfo.FindForAssembly(settingsType.Assembly).version, firstPage.Value<string>("package_version"));
            Assert.AreEqual(dirty, EditorUtility.IsDirty((UnityEngine.Object)settings), "Inspection must not dirty or migrate settings.");
            foreach (var pair in bytes)
                CollectionAssert.AreEqual(pair.Value, File.ReadAllBytes(pair.Key), "Inspection must preserve existing owned asset bytes.");
        }

        [TestCase("inspect")]
        [TestCase("preflight")]
        [TestCase("set_address")]
        [TestCase("move_entry")]
        [TestCase("set_profile_value")]
        public void UnknownStoredProfileSchemaRefusesWithoutMigration(string action)
        {
            FieldInfo field = profiles.GetType().GetField("m_ProfileVersion", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field);
            object original = field.GetValue(profiles);
            bool dirty = EditorUtility.IsDirty((UnityEngine.Object)settings);
            string address = (string)Get(entry, "address");
            int undo = Undo.GetCurrentGroup();
            try
            {
                field.SetValue(profiles, 2);
                JObject response = Call(action);
                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                Assert.AreEqual("addressables_profile_schema_unsupported", response.Value<string>("code"));
                StringAssert.Contains(action, response["data"].Value<string>("message"));
                Assert.AreEqual(2, field.GetValue(profiles), "The action must not invoke a native profile migration.");
                Assert.AreEqual(address, Get(entry, "address"));
                Assert.AreEqual(undo, Undo.GetCurrentGroup(), "Unsupported stored schemas must refuse before Undo registration.");
                Assert.AreEqual(dirty, EditorUtility.IsDirty((UnityEngine.Object)settings));
            }
            finally
            {
                field.SetValue(profiles, original);
            }
        }

        [Test]
        public void InspectionPreservesMissingGroupIdentityAndRejectsForeignOwnership()
        {
            var flags = BindingFlags.NonPublic | BindingFlags.Instance;
            FieldInfo id = first.GetType().GetField("m_GUID", flags);
            FieldInfo owner = first.GetType().GetField("m_Settings", flags);
            object originalId = id.GetValue(first);
            int undo = Undo.GetCurrentGroup();
            try
            {
                id.SetValue(first, "");
                JObject error = Call("inspect");
                Assert.AreEqual("addressables_settings_invalid", error.Value<string>("code"), error.ToString());
                Assert.AreEqual("", id.GetValue(first), "Inspection must never synthesize a group GUID.");
                id.SetValue(first, originalId);
                owner.SetValue(first, null);
                error = Call("inspect");
                Assert.AreEqual("addressables_settings_invalid", error.Value<string>("code"), error.ToString());
                Assert.IsNull(owner.GetValue(first), "Inspection must not attach a foreign group to the default settings.");
                Assert.AreEqual(undo, Undo.GetCurrentGroup());
            }
            finally
            {
                id.SetValue(first, originalId);
                owner.SetValue(first, settings);
            }
        }

        [Test]
        public void ExistingNativeLayoutChecksProducerAndCompleteSerializedSchemaBeforeDecode()
        {
            string version = UnityEditor.PackageManager.PackageInfo.FindForAssembly(settingsType.Assembly).version;
            Type layoutType = settingsType.Assembly.GetType("UnityEditor.AddressableAssets.Build.Layout.BuildLayout", true);
            object layout = Activator.CreateInstance(layoutType);
            layoutType.GetField("PackageVersion").SetValue(layout, "com.unity.addressables: " + version);
            layoutType.GetField("BuildTarget").SetValue(layout, EditorUserBuildSettings.activeBuildTarget);
            layoutType.GetField("UnityVersion").SetValue(layout, Application.unityVersion);
            string directory = "Library/MCPForUnity/Addressables/compat-" + Guid.NewGuid().ToString("N");
            string path = directory + "/layout.json";
            Assert.IsFalse(Directory.Exists(directory));
            Directory.CreateDirectory(directory);
            try
            {
                string json = EditorJsonUtility.ToJson(layout);
                File.WriteAllText(path, json);
                Type handler = Type.GetType("MCPForUnity.Editor.Tools.Addressables.ManageAddressables, MCPForUnity.Editor", true);
                var request = new JObject { ["action"] = "analyze_layout", ["layout_path"] = path };
                JObject response = JObject.FromObject(handler.GetMethod("HandleCommand", new[] { typeof(JObject) }).Invoke(null, new object[] { request }));
                Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                Assert.AreEqual(version, response["data"].Value<string>("package_version"));
                Assert.AreEqual(0, response["data"].Value<int>("total"));
                Assert.IsTrue(response["data"].Value<bool>("analysis_complete"), "An empty compatible native report has complete legacy duplication evidence.");
                Assert.IsFalse(response["data"].Value<bool>("content_build_started"));
                Assert.AreEqual(json, File.ReadAllText(path), "Existing reports are read-only.");

                // Use native serialization for a nonempty managed-reference graph.
                object group = Activator.CreateInstance(layoutType.GetNestedType("Group"));
                ((IList)layoutType.GetField("Groups").GetValue(layout)).Add(group);
                object schema = Activator.CreateInstance(layoutType.GetNestedType("SchemaData"));
                ((IList)group.GetType().GetField("Schemas").GetValue(group)).Add(schema);
                ((IList)schema.GetType().GetField("KvpDetails").GetValue(schema)).Add(Tuple.Create("example", "value"));
                object bundle = Activator.CreateInstance(layoutType.GetNestedType("Bundle"));
                ((IList)group.GetType().GetField("Bundles").GetValue(group)).Add(bundle);
                bundle.GetType().GetField("Group").SetValue(bundle, group);
                object file = Activator.CreateInstance(layoutType.GetNestedType("File"));
                ((IList)bundle.GetType().GetField("Files").GetValue(bundle)).Add(file);
                file.GetType().GetField("Bundle").SetValue(file, bundle);
                object duplicateAsset = Activator.CreateInstance(layoutType.GetNestedType("AssetDuplicationData"));
                ((IList)layoutType.GetField("DuplicatedAssets").GetValue(layout)).Add(duplicateAsset);
                object duplicateObject = Activator.CreateInstance(layoutType.GetNestedType("ObjectDuplicationData"));
                ((IList)duplicateAsset.GetType().GetField("DuplicatedObjects").GetValue(duplicateAsset)).Add(duplicateObject);
                ((IList)duplicateObject.GetType().GetField("IncludedInBundleFiles").GetValue(duplicateObject)).Add(file);
                layoutType.GetField("PackageVersion").SetValue(layout, "com.unity.addressables: 12.0.0-preview.2+fixture");
                JObject report = JObject.Parse(EditorJsonUtility.ToJson(layout));
                JObject Analyze(JObject input)
                {
                    File.WriteAllText(path, input.ToString());
                    return JObject.FromObject(handler.GetMethod("HandleCommand", new[] { typeof(JObject) }).Invoke(null, new object[] { request }));
                }
                response = Analyze(report);
                Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                Assert.AreEqual(1, response["data"].Value<int>("total"));
                Assert.AreEqual(1, response["data"]["items"][0].Value<int>("file_count"));
                Assert.AreEqual(version, response["data"].Value<string>("package_version"));
                Assert.AreEqual("12.0.0-preview.2+fixture", response["data"].Value<string>("report_package_version"));
                layoutType.GetMethod("WriteToFile").Invoke(layout, new object[] { path, true });
                response = JObject.FromObject(handler.GetMethod("HandleCommand", new[] { typeof(JObject) }).Invoke(null, new object[] { request }));
                Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                JToken GroupRecord(JObject input) => input["references"]["RefIds"].Single(r => (string)r["type"]["class"] == "BuildLayout/Group");
                if (GroupRecord(report)["data"]["ContentDirectoryName"] != null)
                {
                    var noDirectory = (JObject)report.DeepClone();
                    GroupRecord(noDirectory)["data"]["ContentDirectoryName"] = JValue.CreateNull();
                    response = Analyze(noDirectory);
                    Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                }
                foreach (
                    Action<JObject> damage in new Action<JObject>[]
                    {
                        r => r.Remove("BuildError"),
                        r => r["Duration"] = "12",
                        r => r["Groups"][0]["rid"] = 98765432,
                        r => r["DuplicatedAssets"][0]["DuplicatedObjects"][0]["IncludedInBundleFiles"][0]["rid"] = -2,
                        r =>
                        {
                            var orphan = (JObject)GroupRecord(r).DeepClone();
                            orphan["rid"] = 98765432;
                            ((JArray)r["references"]["RefIds"]).Add(orphan);
                        },
                        r => ((JObject)GroupRecord(r)["data"]).Remove("Name"),
                        r => GroupRecord(r)["data"]["UnknownField"] = "uncovered",
                        r => GroupRecord(r)["type"]["asm"] = "Assembly-CSharp",
                        r => GroupRecord(r)["type"]["class"] = "BuildLayout/File",
                    }
                )
                {
                    var invalid = (JObject)report.DeepClone();
                    damage(invalid);
                    response = Analyze(invalid);
                    Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                    Assert.AreEqual("addressables_layout_schema_unsupported", response.Value<string>("code"), response.ToString());
                    Assert.AreEqual(invalid.ToString(), File.ReadAllText(path));
                }
                report["PackageVersion"] = "other.package: 2.7.6";
                json = report.ToString();
                response = Analyze(report);
                Assert.AreEqual("addressables_layout_version_unsupported", response.Value<string>("code"));
                Assert.AreEqual(json, File.ReadAllText(path));
            }
            finally
            {
                File.Delete(path);
                Directory.Delete(directory);
            }
        }

        [Test]
        public void ContentDirectoryReportsRefuseWithoutCompleteCoverageAndPreserveStoredBytes()
        {
            string version = UnityEditor.PackageManager.PackageInfo.FindForAssembly(settingsType.Assembly).version;
            Type layoutType = settingsType.Assembly.GetType("UnityEditor.AddressableAssets.Build.Layout.BuildLayout", true);
            object layout = Activator.CreateInstance(layoutType);
            layoutType.GetField("PackageVersion").SetValue(layout, "com.unity.addressables: " + version);
            layoutType.GetField("BuildTarget").SetValue(layout, EditorUserBuildSettings.activeBuildTarget);
            layoutType.GetField("UnityVersion").SetValue(layout, Application.unityVersion);
            JObject baseline = JObject.Parse(EditorJsonUtility.ToJson(layout));
            var reports = new List<JObject>();
            foreach (JToken value in new JToken[] { new JArray(new JObject()), new JObject(), new JValue("unsupported"), JValue.CreateNull() })
            {
                var report = (JObject)baseline.DeepClone();
                report["ContentDirectories"] = value;
                reports.Add(report);
            }
            foreach (bool referenced in new[] { false, true })
            foreach (JToken value in new JToken[] { new JValue("owned-directory"), new JValue(1), new JObject() })
            {
                var report = (JObject)baseline.DeepClone();
                report["ContentDirectories"] = new JArray();
                var group = new JObject { ["ContentDirectoryName"] = value };
                if (referenced)
                    report["references"] = new JObject { ["RefIds"] = new JArray(new JObject { ["data"] = group }) };
                else
                    report["Groups"] = new JArray(group);
                reports.Add(report);
            }
            if (layoutType.GetField("ContentDirectories") != null)
            {
                var missing = (JObject)baseline.DeepClone();
                missing.Remove("ContentDirectories");
                reports.Add(missing);
            }
            string directory = "Library/MCPForUnity/Addressables/compat-content-" + Guid.NewGuid().ToString("N");
            string path = directory + "/layout.json";
            Assert.IsFalse(Directory.Exists(directory));
            Directory.CreateDirectory(directory);
            try
            {
                Type handler = Type.GetType("MCPForUnity.Editor.Tools.Addressables.ManageAddressables, MCPForUnity.Editor", true);
                foreach (JObject report in reports)
                {
                    File.WriteAllText(path, report.ToString());
                    byte[] before = File.ReadAllBytes(path);
                    JObject response = JObject.FromObject(
                        handler
                            .GetMethod("HandleCommand", new[] { typeof(JObject) })
                            .Invoke(
                                null,
                                new object[]
                                {
                                    new JObject { ["action"] = "analyze_layout", ["layout_path"] = path },
                                }
                            )
                    );
                    Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                    Assert.AreEqual("addressables_layout_schema_unsupported", response.Value<string>("code"), response.ToString());
                    CollectionAssert.AreEqual(before, File.ReadAllBytes(path), "Unsupported reports must remain byte-for-byte unchanged.");
                }
            }
            finally
            {
                File.Delete(path);
                Directory.Delete(directory);
            }
        }

        [Test]
        public void ReadPreflightFindsDuplicateTypedMissingReferenceAndProfileErrorsWithoutAuthoring()
        {
            Invoke(other, "SetAddress", "owned/first", false);
            Invoke(profiles, "SetValue", activeProfile, "Local.BuildPath", "[MissingOwnedVariable]");
            Invoke(profiles, "CreateValue", "OwnedCycleA", "[OwnedCycleB]");
            Invoke(profiles, "CreateValue", "OwnedCycleB", "[OwnedCycleA]");
            string[] labels = Labels(entry);
            JObject before = Read();
            JObject response = Call("preflight");
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            var codes = ((JArray)response["data"]["items"]).Select(i => i.Value<string>("code")).ToArray();
            CollectionAssert.Contains(codes, "duplicate_address");
            CollectionAssert.Contains(codes, "missing_asset_reference");
            CollectionAssert.Contains(codes, "unknown_profile_token");
            CollectionAssert.Contains(codes, "profile_cycle");
            Assert.IsFalse(response["data"].Value<bool>("content_build_started"), response.ToString());
            Assert.AreEqual(before.Value<string>("revision"), Read().Value<string>("revision"), "Read preflight must not author settings.");
            CollectionAssert.AreEqual(labels, Labels(entry));
            Assert.AreEqual("owned/first", Get(other, "address"));
        }

        [TestCase(256, 0)]
        [TestCase(256, 255)]
        [TestCase(257, 0)]
        [TestCase(257, 256)]
        public void PreflightFindsArrayBoundaryReferenceOrSpecifiesTheSkippedField(int length, int brokenIndex)
        {
            Invoke(profiles, "SetValue", activeProfile, "Remote.LoadPath", "fixture/remote");
            var fixture = AssetDatabase.LoadAssetAtPath<AddressablesReferenceFixture>(root + "/Reference.asset");
            fixture.Reference = null;
            fixture.References = new object[length];
            Type referenceType = Type.GetType("UnityEngine.AddressableAssets.AssetReference, Unity.Addressables", true);
            fixture.References[brokenIndex] = Activator.CreateInstance(referenceType, new object[] { new string('e', 32) });
            EditorUtility.SetDirty(fixture);
            AssetDatabase.SaveAssetIfDirty(fixture);
            byte[] bytes = File.ReadAllBytes(root + "/Reference.asset");

            JObject response = Call("preflight", new JObject { ["page_size"] = 1 });
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            var data = (JObject)response["data"];
            var coverage = (JObject)data["reference_scan_coverage"];
            Assert.IsNotNull(coverage, response.ToString());
            Assert.AreEqual("serialized_arrays_in_explicit_entry_main_assets_and_prefab_components", coverage.Value<string>("scope"));
            Assert.AreEqual(256, coverage.Value<int>("array_element_limit"));
            Assert.AreEqual(length == 256, coverage.Value<bool>("complete"));
            Assert.AreEqual(length == 256 ? 0 : 1, coverage.Value<int>("skipped_array_count"));
            Assert.AreEqual(1, data.Value<int>("total"), response.ToString());
            Assert.AreEqual(1, ((JArray)data["items"]).Count);
            Assert.IsFalse(data.Value<bool>("has_more"));
            var diagnostic = (JObject)data["items"][0];
            Assert.AreEqual(Get(other, "guid"), diagnostic.Value<string>("entry_guid"));
            Assert.AreEqual(root + "/Reference.asset", diagnostic.Value<string>("path"));
            if (length == 256)
            {
                Assert.AreEqual("missing_asset_reference", diagnostic.Value<string>("code"));
                Assert.AreEqual("References.Array.data[" + brokenIndex + "].m_AssetGUID", diagnostic.Value<string>("property_path"));
            }
            else
            {
                Assert.AreEqual(coverage.Value<string>("skipped_array_diagnostic_code"), diagnostic.Value<string>("code"));
                Assert.AreEqual("References", diagnostic.Value<string>("property_path"));
                Assert.AreEqual(length, diagnostic.Value<int>("array_size"));
                Assert.AreEqual(256, diagnostic.Value<int>("array_element_limit"));
                Assert.AreEqual(Get(other, "guid"), diagnostic["object_identity"].Value<string>("guid"));
            }
            Assert.IsNull(Read()["reference_scan_coverage"], "Array coverage applies only to full preflight, not settings inspection.");
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(root + "/Reference.asset"));
        }

        [Test]
        public void PreflightPagesSkippedArraysAndRejectsContinuationAfterCoverageChanges()
        {
            Invoke(profiles, "SetValue", activeProfile, "Remote.LoadPath", "fixture/remote");
            var fixture = AssetDatabase.LoadAssetAtPath<AddressablesReferenceFixture>(root + "/Reference.asset");
            fixture.Reference = null;
            fixture.References = new object[257];
            EditorUtility.SetDirty(fixture);
            AssetDatabase.SaveAssetIfDirty(fixture);
            Invoke(profiles, "SetValue", activeProfile, "Local.BuildPath", "[MissingOwnedVariable]");

            JObject firstPage = Call("preflight", new JObject { ["page_size"] = 1 });
            Assert.IsTrue(firstPage.Value<bool>("success"), firstPage.ToString());
            var firstData = (JObject)firstPage["data"];
            string revision = firstData.Value<string>("revision");
            Assert.AreEqual(2, firstData.Value<int>("total"));
            Assert.IsTrue(firstData.Value<bool>("has_more"));
            JObject secondPage = Call(
                "preflight",
                new JObject
                {
                    ["page_number"] = 2,
                    ["page_size"] = 1,
                    ["expected_revision"] = revision,
                }
            );
            Assert.IsTrue(secondPage.Value<bool>("success"), secondPage.ToString());
            var secondData = (JObject)secondPage["data"];
            Assert.AreEqual(1, ((JArray)secondData["items"]).Count);
            Assert.IsFalse(secondData.Value<bool>("has_more"));
            Assert.IsTrue(JToken.DeepEquals(firstData["reference_scan_coverage"], secondData["reference_scan_coverage"]));
            CollectionAssert.AreEquivalent(
                new[] { "reference_scan_array_skipped", "unknown_profile_token" },
                ((JArray)firstData["items"]).Concat((JArray)secondData["items"]).Select(row => row.Value<string>("code")).ToArray()
            );

            foreach (int length in new[] { 258, 256 })
            {
                fixture.References = new object[length];
                EditorUtility.SetDirty(fixture);
                AssetDatabase.SaveAssetIfDirty(fixture);
                JObject stale = Call(
                    "preflight",
                    new JObject
                    {
                        ["page_number"] = 2,
                        ["page_size"] = 1,
                        ["expected_revision"] = revision,
                    }
                );
                Assert.IsFalse(stale.Value<bool>("success"), stale.ToString());
                Assert.AreEqual("stale_addressables_revision", stale.Value<string>("code"));
                JObject current = Call("preflight", new JObject { ["page_size"] = 1 });
                Assert.IsTrue(current.Value<bool>("success"), current.ToString());
                Assert.AreNotEqual(revision, current["data"].Value<string>("revision"));
                Assert.AreEqual(length == 256, current["data"]["reference_scan_coverage"].Value<bool>("complete"));
                revision = current["data"].Value<string>("revision");
            }
        }

        [Test]
        public void FolderKeysMatchNativeGatherAndRespectExplicitOverrides()
        {
            string folderGuid = AssetDatabase.CreateFolder(root, "Scenes");
            string childPath = root + "/Scenes/Intro.asset";
            AssetDatabase.CreateAsset(new Texture2D(1, 1), childPath);
            string childGuid = AssetDatabase.AssetPathToGUID(childPath);
            object folder = Invoke(settings, "CreateOrMoveEntry", folderGuid, first, false, false);
            Invoke(folder, "SetAddress", "cinematic", false);
            var nativeEntries = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(folder.GetType()));
            if (folder.GetType().GetMethods().Any(m => m.Name == "GatherAllAssets" && m.GetParameters().Length == 5))
                Invoke(folder, "GatherAllAssets", nativeEntries, false, true, false, null);
            else
                Invoke(folder, "GatherAllAssets", nativeEntries, false, true, null);
            string key = (string)Get(nativeEntries.Cast<object>().Single(e => (string)Get(e, "guid") == childGuid), "address");
            Assert.AreEqual("cinematic/Intro.asset", key);

            JObject Rename(string guid, string address) =>
                Call(
                    "set_address",
                    new JObject
                    {
                        ["entry_guid"] = guid,
                        ["address"] = address,
                        ["expected_revision"] = Read()["revision"],
                    }
                );

            Assert.AreEqual("duplicate_address", Rename(assetGuid, key).Value<string>("code"));
            Invoke(entry, "SetAddress", "new/Intro.asset", false);
            Assert.AreEqual("duplicate_address", Rename(folderGuid, "new").Value<string>("code"));
            Invoke(entry, "SetAddress", key, false);
            var preflight = Call("preflight");
            Assert.IsTrue((bool)preflight["data"]["address_key_coverage"]["complete"], preflight.ToString());
            CollectionAssert.AreEquivalent(
                new[] { assetGuid, childGuid },
                preflight["data"]["items"].Single(i => (string)i["code"] == "duplicate_address")["entry_guids"].Values<string>()
            );
            object explicitChild = Invoke(settings, "CreateOrMoveEntry", childGuid, second, false, false);
            Invoke(explicitChild, "SetAddress", "overridden", false);
            Assert.IsTrue(Rename(assetGuid, key).Value<bool>("success"));
            Assert.IsTrue(Rename(folderGuid, "new").Value<bool>("success"));
            Assert.IsFalse(Call("preflight")["data"]["items"].Any(i => (string)i["code"] == "duplicate_address"));
        }

        [Test]
        public void RefusedFolderRenamePreservesCachedImplicitEntryAndPackageEvents()
        {
            MethodInfo lookup = settingsType.GetMethod("FindAssetEntry", new[] { typeof(string), typeof(bool) });
            if (lookup == null)
                Assert.Ignore("This provider has no implicit entry lookup.");
            string folderGuid = AssetDatabase.CreateFolder(root, "Clips");
            string childPath = root + "/Clips/Intro.asset";
            AssetDatabase.CreateAsset(new Texture2D(1, 1), childPath);
            string childGuid = AssetDatabase.AssetPathToGUID(childPath);
            var folder = Invoke(settings, "CreateOrMoveEntry", folderGuid, first, false, false);
            Invoke(folder, "SetAddress", "original", false);
            Invoke(entry, "SetAddress", "occupied/Intro.asset", false);
            var owned = new[] { (UnityEngine.Object)settings, (UnityEngine.Object)first, (UnityEngine.Object)second };
            foreach (var asset in owned)
                AssetDatabase.SaveAssetIfDirty(asset);
            object Child() => lookup.Invoke(settings, new object[] { childGuid, true });
            object cached = Child();
            Assert.AreEqual("original/Intro.asset", Get(cached, "address"));
            bool[] dirty = owned.Select(EditorUtility.IsDirty).ToArray();
            string revision = (string)Read()["revision"];
            PropertyInfo onModification = settingsType.GetProperty("OnModification");
            var prior = (Delegate)onModification.GetValue(settings);
            int events = 0;
            var listener = (Delegate)
                typeof(AddressablesAuthoringTests)
                    .GetMethod(nameof(ModificationListener), BindingFlags.NonPublic | BindingFlags.Static)
                    .MakeGenericMethod(onModification.PropertyType.GetGenericArguments().Take(2).ToArray())
                    .Invoke(null, new object[] { (Action)(() => events++) });
            onModification.SetValue(settings, Delegate.Combine(prior, listener));
            try
            {
                var refused = Call(
                    "set_address",
                    new JObject
                    {
                        ["entry_guid"] = folderGuid,
                        ["address"] = "occupied",
                        ["expected_revision"] = revision,
                    }
                );
                Assert.AreEqual("duplicate_address", (string)refused["code"], refused.ToString());
                Assert.AreEqual("original/Intro.asset", Get(cached, "address"));
                Assert.AreEqual("original/Intro.asset", Get(Child(), "address"));
                Assert.AreEqual("original", Get(folder, "address"));
                Assert.AreEqual(revision, (string)Read()["revision"]);
                CollectionAssert.AreEqual(dirty, owned.Select(EditorUtility.IsDirty).ToArray());
                Assert.Zero(events, "Addressables observation must not publish any modification events.");
            }
            finally
            {
                onModification.SetValue(settings, Delegate.Remove((Delegate)onModification.GetValue(settings), listener));
            }
        }

        private static Delegate ModificationListener<TSettings, TEvent>(Action observed) =>
            new Action<TSettings, TEvent, object>((settings, change, entry) => observed());

        [Test]
        public void FolderCoverageUsesCurrentLimitAndRefusesRenameAfterOverflow()
        {
            for (int i = 0; i <= 64; i++)
            {
                string guid = AssetDatabase.CreateFolder(root, "Folder" + i);
                Invoke(settings, "CreateOrMoveEntry", guid, first, false, false);
            }
            var result = Call("preflight");
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var coverage = (JObject)result["data"]["address_key_coverage"];
            Assert.IsTrue(coverage.Value<bool>("complete"));
            // Preflight has a smaller explicit-entry limit than folder expansion.
            // Exercise the independent edit guard using the captured folder rows.
            var state = AddressablesState.Capture(new JObject { ["settings_path"] = settingsPath });
            var entries = (JArray)state.Document["entries"];
            var folder = entries.First(row => row.Value<bool>("folder"));
            int count = entries.Count(row => row.Value<bool>("folder"));
            for (; count <= coverage.Value<int>("folder_limit"); count++)
                entries.Add(folder.DeepClone());
            var keys = AddressablesKeys.Read(state, assetGuid, "unverified");
            Assert.IsFalse(keys.Coverage.Value<bool>("complete"));
            var refused = Assert.Throws<AddressablesException>(() => keys.RequireAvailable(assetGuid, "unverified"));
            Assert.AreEqual("addressables_key_coverage_incomplete", refused.Code);
            Assert.AreEqual("owned/first", Get(entry, "address"));
        }

        private void AddPlayerDataSchema(object group)
        {
            var schemaType = settingsType.Assembly.GetType("UnityEditor.AddressableAssets.Settings.GroupSchemas.PlayerDataGroupSchema", true);
            Assert.IsNotNull(Invoke(group, "AddSchema", schemaType, false));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void RejectMovesAcrossPlayerDataSchemaBeforeUndo(bool toPlayerData)
        {
            AddPlayerDataSchema(toPlayerData ? second : first);
            bool destinationDirty = EditorUtility.IsDirty((UnityEngine.Object)second);
            CheckRefusalPreservesNativeSettings(before =>
            {
                var move = Call(
                    "move_entry",
                    new JObject
                    {
                        ["entry_guid"] = assetGuid,
                        ["group_guid"] = (string)Get(second, "m_GUID"),
                        ["expected_revision"] = before["revision"],
                    }
                );
                Assert.IsFalse(move.Value<bool>("success"), move.ToString());
                Assert.AreSame(first, Get(entry, "parentGroup"), move.ToString());
                Assert.AreEqual("addressables_move_unsupported", move.Value<string>("code"), move.ToString());
            });
            Assert.AreEqual(destinationDirty, EditorUtility.IsDirty((UnityEngine.Object)second));
        }

        [TestCase("preview_registration")]
        [TestCase("register_existing")]
        public void ExistingRegistrationRefusesPlayerDataGroup(string action)
        {
            AddPlayerDataSchema(second);
            string path = root + "/Logo.asset";
            AssetDatabase.CreateAsset(new Texture2D(2, 2), path);
            CheckRefusalPreservesNativeSettings(before =>
            {
                var args = RegistrationIntent(path);
                args["expected_revision"] = before["revision"];
                var response = Call(action, args);
                Assert.AreEqual("addressables_registration_unsupported", response.Value<string>("code"), response.ToString());
                Assert.IsNull(Invoke(settings, "FindAssetEntry", (string)args["entry_guid"]));
            });
        }

        [TestCase("preview_prefab")]
        [TestCase("create_prefab")]
        [TestCase("register_prefab")]
        [TestCase("prefab_status")]
        public void PrefabWorkflowRequiresRegularGroup(string stage)
        {
            string key = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            if (stage == "preview_prefab")
                AddPlayerDataSchema(first);
            var result = RequestPreview(key, out string destination);
            if (stage != "preview_prefab")
            {
                Assert.IsTrue(result.Value<bool>("success"), result.ToString());
                if (stage == "register_prefab" || stage == "prefab_status")
                    Assert.AreEqual("created", (string)Workflow(key, "create_prefab").SelectToken("data.state"));
                if (stage == "prefab_status")
                    Assert.AreEqual("registered", (string)Workflow(key, "register_prefab").SelectToken("data.state"));
                AddPlayerDataSchema(first);
                result = Workflow(key, stage);
                Assert.AreEqual("conflict", (string)result.SelectToken("data.state"), result.ToString());
            }
            StringAssert.Contains("prefab_group_unavailable", result.ToString());
            Assert.AreEqual(stage == "register_prefab" || stage == "prefab_status", File.Exists(destination));
            var registered = ((IEnumerable)Get(first, "entries")).Cast<object>().Any(item => (string)Get(item, "address") == destination);
            Assert.AreEqual(stage == "prefab_status", registered);
        }

        [Test]
        public void PlayerDataMoveWithinCategoryPreservesBuiltinEvidenceAndReplay()
        {
            AddPlayerDataSchema(first);
            AddPlayerDataSchema(second);
            var args = new JObject
            {
                ["entry_guid"] = assetGuid,
                ["group_guid"] = (string)Get(second, "m_GUID"),
                ["expected_revision"] = Read()["revision"],
            };
            var moved = Call("move_entry", args);
            Assert.IsTrue(moved.Value<bool>("success"), moved.ToString());
            Assert.IsTrue((bool)moved["data"]["changed"]);
            Assert.AreSame(second, Get(entry, "parentGroup"));
            var current = Read("entries")["items"].Single(e => (string)e["guid"] == assetGuid);
            Assert.IsTrue((bool)current["builtin"]);
            Assert.AreEqual("", (string)current["dependency_hash"]);
            args["expected_revision"] = moved["data"]["revision"];
            int undo = Undo.GetCurrentGroup();
            var replay = Call("move_entry", args);
            Assert.IsTrue(replay.Value<bool>("success"), replay.ToString());
            Assert.IsFalse((bool)replay["data"]["changed"]);
            Assert.AreEqual(undo, Undo.GetCurrentGroup());
        }

        [Test]
        public void PriorPrefabPlanRefusesPlayerDataGroupOnReconcileAndReplan()
        {
            string key = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            string next = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            string destination = PreviewPrefab(key);
            Assert.AreEqual("created", (string)Workflow(key, "create_prefab").SelectToken("data.state"));
            SimulatePriorPrefabSession(key, false);
            var observed = Workflow(key, "reconcile_prefab");
            Assert.IsTrue((bool)observed.SelectToken("data.reconciliation.replan_available"), observed.ToString());
            var approval = new JObject { ["previous_checkpoint"] = key, ["expected_observation"] = observed.SelectToken("data.reconciliation.observation") };
            AddPlayerDataSchema(first);
            foreach (var response in new[] { Workflow(key, "reconcile_prefab"), Workflow(next, "replan_prefab", approval) })
            {
                Assert.AreEqual("conflict", (string)response.SelectToken("data.state"), response.ToString());
                StringAssert.Contains("prefab_group_unavailable", response.ToString());
                Assert.IsFalse((bool)response.SelectToken("data.reconciliation.replan_available"));
            }
            Assert.AreEqual("unknown", (string)Workflow(next, "prefab_status").SelectToken("data.state"));
            Assert.IsTrue(File.Exists(destination));
            Assert.IsNull(Invoke(settings, "FindAssetEntry", AssetDatabase.AssetPathToGUID(destination)));
        }

        [Test]
        public void GuardedAddressAndGroupMovePreserveGuidLabelsAssetsAndUndo()
        {
            var nativeSettings = (UnityEngine.Object)settings;
            var nativeFirst = (UnityEngine.Object)first;
            string[] labels = Labels(entry);
            JObject response = Call(
                "set_address",
                new JObject
                {
                    ["entry_guid"] = assetGuid,
                    ["address"] = "owned/renamed",
                    ["expected_revision"] = Read().Value<string>("revision"),
                }
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual("owned/renamed", Get(entry, "address"));
            JObject moved = Call(
                "move_entry",
                new JObject
                {
                    ["entry_guid"] = assetGuid,
                    ["include_preflight"] = true,
                    ["group_guid"] = (string)Get(second, "Guid"),
                    ["expected_revision"] = Read().Value<string>("revision"),
                }
            );
            Assert.IsTrue(moved.Value<bool>("success"), moved.ToString());
            Assert.AreEqual(assetGuid, (string)moved.SelectToken("data.verification.observed_values.entry.guid"));
            object fresh = Invoke(settings, "FindAssetEntry", assetGuid);
            Assert.AreEqual((string)Get(second, "Guid"), Get(Get(fresh, "parentGroup"), "Guid"));
            Assert.AreEqual(assetGuid, Get(fresh, "guid"));
            CollectionAssert.AreEqual(labels, Labels(fresh));
            SameAsset(nativeSettings, AssetDatabase.LoadMainAssetAtPath(settingsPath));
            SameAsset(nativeFirst, AssetDatabase.LoadMainAssetAtPath(AssetDatabase.GetAssetPath(nativeFirst)));
            Undo.FlushUndoRecordObjects();
            Undo.PerformUndo();
            object sourceRestored = Invoke(first, "GetAssetEntry", assetGuid);
            object destinationRestored = Invoke(second, "GetAssetEntry", assetGuid);
            Assert.IsNotNull(sourceRestored, "Native Undo must restore the source group's entry collection.");
            Assert.IsNull(destinationRestored, "Native Undo must remove the entry from the destination group's collection.");
            object restored = Invoke(settings, "FindAssetEntry", assetGuid);
            Assert.AreEqual(
                (string)Get(first, "Guid"),
                Get(Get(restored, "parentGroup"), "Guid"),
                "Native settings lookup must agree with restored group collections after Undo."
            );
            CollectionAssert.AreEqual(labels, Labels(restored));
            Assert.AreEqual("owned/renamed", Get(restored, "address"), "Undoing the move must preserve the preceding address edit.");
            Undo.PerformRedo();
            restored = Invoke(settings, "FindAssetEntry", assetGuid);
            Assert.AreEqual((string)Get(second, "Guid"), Get(Get(restored, "parentGroup"), "Guid"), "Redo must refresh the native settings lookup too.");
            CollectionAssert.AreEqual(labels, Labels(restored));
            Undo.PerformUndo();
            Undo.PerformUndo();
            restored = Invoke(settings, "FindAssetEntry", assetGuid);
            Assert.AreEqual((string)Get(first, "Guid"), Get(Get(restored, "parentGroup"), "Guid"));
            Assert.AreEqual("owned/first", Get(restored, "address"), "Undo must also restore the address through the settings lookup cache.");
            Undo.PerformRedo();
            Undo.PerformRedo();
            restored = Invoke(settings, "FindAssetEntry", assetGuid);
            Assert.AreEqual((string)Get(second, "Guid"), Get(Get(restored, "parentGroup"), "Guid"));
            Assert.AreEqual("owned/renamed", Get(restored, "address"));

            var bytes = Directory.GetFiles(root, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);
            JObject metadata = Read();
            Texture2D unrelated = AssetDatabase.LoadAssetAtPath<Texture2D>(root + "/First.asset");
            string name = unrelated.name;
            Undo.IncrementCurrentGroup();
            Undo.RegisterCompleteObjectUndo(unrelated, "Unrelated texture name");
            unrelated.name = name + "Changed";
            Undo.FlushUndoRecordObjects();
            Undo.PerformUndo();
            Assert.AreEqual(name, unrelated.name);
            Assert.AreEqual(metadata.Value<string>("revision"), Read().Value<string>("revision"), "Unrelated Undo must not change Addressables metadata.");
            restored = Invoke(settings, "FindAssetEntry", assetGuid);
            Assert.AreEqual((string)Get(second, "Guid"), Get(Get(restored, "parentGroup"), "Guid"));
            foreach (var pair in bytes)
                CollectionAssert.AreEqual(pair.Value, File.ReadAllBytes(pair.Key), "Undo/Redo cache refresh must not write owned asset files.");
        }

        [Test]
        public void ScopedPostEditPreflightRetainsEntryAndIgnoresUnrelatedBrokenReference()
        {
            JObject response = Call(
                "set_address",
                new JObject
                {
                    ["entry_guid"] = assetGuid,
                    ["address"] = "owned/observed",
                    ["expected_revision"] = Read().Value<string>("revision"),
                    ["include_preflight"] = true,
                }
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            JToken verification = response["data"]["verification"];
            Assert.AreEqual("passed", (string)verification["status"], response.ToString());
            Assert.IsTrue((bool)verification["complete"]);
            Assert.AreEqual(assetGuid, (string)verification["observed_values"]["entry"]["guid"]);
            Assert.AreEqual("owned/observed", (string)verification["observed_values"]["entry"]["address"]);
            Assert.AreEqual(response["data"]["revision"], verification["observed_values"]["revision"]);
            Assert.AreEqual("owned/observed", Get(entry, "address"));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void CustomInlineReferenceCannotPassAndUnrelatedGuidFieldsAreNotMissingReferences(bool includeCustomReference)
        {
            Type fixtureType = Type.GetType(
                "MCPForUnityTests.AddressablesFixtures.CustomAddressablesReferenceFixture, MCPForUnity.Addressables.Fixtures",
                true
            );
            Type referenceType = fixtureType.Assembly.GetType("MCPForUnityTests.AddressablesFixtures.UserAssetReference", true);
            var source = new GameObject("Custom reference fixture");
            string path = root + "/CustomReference.prefab";
            try
            {
                Component fixture = source.AddComponent(fixtureType);
                Assert.IsNotNull(fixture, "The optional runtime fixture assembly must support attaching its MonoBehaviour.");
                Type colliding = fixtureType.GetField("Colliding").FieldType;
                Assert.AreEqual("AssetReference", colliding.Name);
                Assert.IsFalse(Type.GetType("UnityEngine.AddressableAssets.AssetReference, Unity.Addressables", true).IsAssignableFrom(colliding));
                if (includeCustomReference)
                    fixtureType.GetField("CustomReference").SetValue(fixture, Activator.CreateInstance(referenceType, new object[] { new string('e', 32) }));
                using (var serialized = new SerializedObject(fixture))
                {
                    Assert.AreEqual(SerializedPropertyType.Generic, serialized.FindProperty("Unrelated").propertyType);
                    Assert.IsNotNull(serialized.FindProperty("Unrelated.m_AssetGUID"));
                    Assert.AreEqual("AssetReference", serialized.FindProperty("Colliding").type);
                    Assert.AreEqual(new string('f', 32), serialized.FindProperty("Colliding.m_AssetGUID").stringValue);
                    if (includeCustomReference)
                    {
                        Assert.AreEqual(SerializedPropertyType.Generic, serialized.FindProperty("CustomReference").propertyType);
                        Assert.AreEqual(new string('e', 32), serialized.FindProperty("CustomReference.m_AssetGUID").stringValue);
                    }
                }
                PrefabUtility.SaveAsPrefabAsset(source, path);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(source);
            }
            string guid = AssetDatabase.AssetPathToGUID(path);
            object customEntry = Invoke(settings, "CreateOrMoveEntry", guid, first, false, false);
            Invoke(customEntry, "SetAddress", "owned/custom", false);
            JObject response = Call(
                "set_address",
                new JObject
                {
                    ["entry_guid"] = guid,
                    ["address"] = "owned/custom-observed",
                    ["expected_revision"] = Read().Value<string>("revision"),
                    ["include_preflight"] = true,
                }
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            JToken verification = response["data"]["verification"];
            Assert.IsTrue((bool)verification["complete"], response.ToString());
            Assert.AreEqual(includeCustomReference ? "issues_found" : "passed", (string)verification["status"]);
            Assert.AreEqual(
                includeCustomReference,
                verification["findings"].Any(f => (string)f["code"] == "missing_asset_reference" && (string)f["property_path"] == "CustomReference.m_AssetGUID")
            );
            Assert.IsFalse(
                verification["findings"]
                    .Any(f =>
                        (string)f["code"] == "missing_asset_reference"
                        && (
                            (string)f["property_path"] == "Unrelated.m_AssetGUID"
                            || (string)f["property_path"] == "m_AssetGUID"
                            || (string)f["property_path"] == "Colliding.m_AssetGUID"
                        )
                    ),
                response.ToString()
            );
            Assert.AreEqual("owned/custom-observed", Get(customEntry, "address"));
            JObject full = Call("preflight");
            Assert.IsTrue(full.Value<bool>("success"), full.ToString());
            var missing = full["data"]
                ["items"]
                .Where(row => (string)row["entry_guid"] == guid && (string)row["code"] == "missing_asset_reference")
                .Select(row => (string)row["property_path"])
                .ToArray();
            CollectionAssert.AreEquivalent(includeCustomReference ? new[] { "CustomReference.m_AssetGUID" } : Array.Empty<string>(), missing);
        }

        [TestCase(64)]
        [TestCase(65)]
        [TestCase(257)]
        public void ReferencePreflightTreatsScalarTextAsOneProperty(int length)
        {
            var fixture = AssetDatabase.LoadAssetAtPath<AddressablesReferenceFixture>(root + "/Reference.asset");
            fixture.Note = new string('a', length);
            EditorUtility.SetDirty(fixture);
            AssetDatabase.SaveAssetIfDirty(fixture);
            var scoped = Call(
                "set_address",
                new JObject
                {
                    ["entry_guid"] = (string)Get(other, "guid"),
                    ["address"] = "owned/long-scalar",
                    ["expected_revision"] = Read().Value<string>("revision"),
                    ["include_preflight"] = true,
                }
            );
            Assert.IsTrue(scoped.Value<bool>("success"), scoped.ToString());
            Assert.IsTrue((bool)scoped["data"]["verification"]["complete"], scoped.ToString());
            var full = Call("preflight");
            Assert.IsTrue(full.Value<bool>("success"), full.ToString());
            Assert.IsFalse(full["data"]["items"].Any(row => (string)row["code"] == "reference_scan_array_skipped" && (string)row["property_path"] == "Note"));
        }

        [TestCase("NestedReference", "Reference.m_AssetGUID")]
        [TestCase("NestedHolder", "Reference.Value.m_AssetGUID")]
        public void NestedManagedReferenceIdentityIsRecoveredInBothReaders(string nested, string expectedPath)
        {
            var type = Type.GetType(
                "MCPForUnityTests.AddressablesFixtures.CustomAddressablesReferenceFixture+" + nested + ", MCPForUnity.Addressables.Fixtures",
                true
            );
            string path = root + "/Reference.asset";
            var fixture = AssetDatabase.LoadAssetAtPath<AddressablesReferenceFixture>(path);
            fixture.Reference = Activator.CreateInstance(type, new object[] { new string('e', 32) });
            EditorUtility.SetDirty(fixture);
            AssetDatabase.SaveAssetIfDirty(fixture);
            UnityEngine.Resources.UnloadAsset(fixture);
            fixture = AssetDatabase.LoadAssetAtPath<AddressablesReferenceFixture>(path);
            using (var serialized = new SerializedObject(fixture))
                TestContext.WriteLine(serialized.FindProperty("Reference").managedReferenceFullTypename);
            string guid = (string)Get(other, "guid");
            var reply = Call(
                "set_address",
                new JObject
                {
                    ["entry_guid"] = guid,
                    ["address"] = "owned/nested",
                    ["expected_revision"] = Read().Value<string>("revision"),
                    ["include_preflight"] = true,
                }
            );
            Assert.IsTrue(reply.Value<bool>("success"), reply.ToString());
            Assert.IsTrue((bool)reply["data"]["verification"]["complete"]);
            Assert.IsTrue(
                reply["data"]
                    ["verification"]["findings"]
                    .Any(row => (string)row["code"] == "missing_asset_reference" && (string)row["property_path"] == expectedPath)
            );
            var full = Call("preflight");
            Assert.IsTrue(
                full["data"]
                    ["items"]
                    .Any(row =>
                        (string)row["entry_guid"] == guid && (string)row["code"] == "missing_asset_reference" && (string)row["property_path"] == expectedPath
                    )
            );
        }

        [TestCase(65)]
        [TestCase(257)]
        public void ScopedCoverageIdentifiesBothPrefabComponentsOnEditAndReplay(int length)
        {
            string path = root + "/Pair.prefab";
            var pair = new GameObject("Pair");
            try
            {
                for (int i = 0; i < 2; i++)
                {
                    var child = new GameObject("Child" + i);
                    child.transform.SetParent(pair.transform);
                    child.AddComponent<MeshRenderer>().sharedMaterials = new Material[length];
                }
                Assert.IsNotNull(PrefabUtility.SaveAsPrefabAsset(pair, path));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(pair);
            }
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            string guid = AssetDatabase.AssetPathToGUID(path);
            var ids = AssetDatabase
                .LoadAssetAtPath<GameObject>(path)
                .GetComponentsInChildren<MeshRenderer>()
                .Select(component => (string)AddressablesState.Identity(component)["local_id"])
                .ToArray();
            Assert.AreEqual(2, ids.Distinct().Count());
            Invoke(settings, "CreateOrMoveEntry", guid, first, false, false);
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var result = Call(
                    "set_address",
                    new JObject
                    {
                        ["entry_guid"] = guid,
                        ["address"] = "owned/pair",
                        ["include_preflight"] = true,
                        ["expected_revision"] = Read().Value<string>("revision"),
                    }
                );
                Assert.IsTrue(result.Value<bool>("success"), result.ToString());
                var verification = result["data"]["verification"];
                Assert.AreEqual("incomplete", (string)verification["status"], verification.ToString());
                var gaps = verification["observed_values"]["reference_gaps"].Where(row => (string)row["property_path"] == "m_Materials");
                CollectionAssert.AreEquivalent(ids, gaps.Select(row => (string)row["object_identity"]["local_id"]));
            }
            var full = Call("preflight");
            Assert.IsTrue(full.Value<bool>("success"), full.ToString());
            var skipped = full["data"]["items"].Where(row => (string)row["property_path"] == "m_Materials");
            CollectionAssert.AreEquivalent(length == 257 ? ids : Array.Empty<string>(), skipped.Select(row => (string)row["object_identity"]["local_id"]));
        }

        [TestCase(64)]
        [TestCase(65)]
        public void ScopedReferenceArrayBoundaryAndInlineCollisionSurviveReloadAndReplay(int length)
        {
            string path = root + "/Reference.asset";
            var fixture = AssetDatabase.LoadAssetAtPath<AddressablesReferenceFixture>(path);
            fixture.Reference = null;
            fixture.Colliding = new AddressablesReferenceFixture.AssetReference { m_AssetGUID = new string('f', 32) };
            fixture.References = new object[length];
            Type referenceType = Type.GetType("UnityEngine.AddressableAssets.AssetReference, Unity.Addressables", true);
            fixture.References[length - 1] = Activator.CreateInstance(referenceType, new object[] { new string('e', 32) });
            EditorUtility.SetDirty(fixture);
            AssetDatabase.SaveAssetIfDirty(fixture);
            UnityEngine.Resources.UnloadAsset(fixture);
            Assert.AreEqual(new string('f', 32), AssetDatabase.LoadAssetAtPath<AddressablesReferenceFixture>(path).Colliding.m_AssetGUID);
            string guid = (string)Get(other, "guid");
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var reply = Call(
                    "set_address",
                    new JObject
                    {
                        ["entry_guid"] = guid,
                        ["address"] = "owned/array",
                        ["expected_revision"] = Read().Value<string>("revision"),
                        ["include_preflight"] = true,
                    }
                );
                Assert.IsTrue(reply.Value<bool>("success"), reply.ToString());
                var verification = reply["data"]["verification"];
                Assert.AreEqual(length == 64, (bool)verification["complete"]);
                var gaps = verification["observed_values"]["reference_gaps"];
                if (length == 64)
                    Assert.IsNull(gaps);
                else
                {
                    Assert.AreEqual("References", (string)gaps.Single()["property_path"]);
                    Assert.AreEqual("reference_scan_array_skipped", (string)gaps.Single()["code"]);
                    Assert.AreEqual(guid, (string)gaps.Single()["object_identity"]["guid"]);
                    Assert.AreEqual(65, (int)gaps.Single()["array_size"]);
                    Assert.AreEqual(64, (int)gaps.Single()["array_element_limit"]);
                    Assert.AreEqual("incomplete", (string)verification["status"]);
                }
                Assert.AreEqual(length == 64, verification["findings"].Any(row => (string)row["code"] == "missing_asset_reference"));
                Assert.IsFalse(verification["findings"].Any(row => (string)row["property_path"] == "Colliding.m_AssetGUID"));
            }
            var full = Call("preflight");
            Assert.IsTrue(full.Value<bool>("success"), full.ToString());
            var missing = full["data"]["items"].Where(row => (string)row["entry_guid"] == guid && (string)row["code"] == "missing_asset_reference").ToArray();
            Assert.AreEqual(1, missing.Length);
            Assert.AreEqual($"References.Array.data[{length - 1}].m_AssetGUID", (string)missing[0]["property_path"]);
        }

        [Test]
        public void ScopedPostEditPreflightRecognizesManagedReferenceAssemblyIdentity()
        {
            JObject response = Call(
                "set_address",
                new JObject
                {
                    ["entry_guid"] = (string)Get(other, "guid"),
                    ["address"] = "owned/managed-observed",
                    ["expected_revision"] = Read().Value<string>("revision"),
                    ["include_preflight"] = true,
                }
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            JToken verification = response["data"]["verification"];
            Assert.IsTrue((bool)verification["complete"], response.ToString());
            Assert.AreEqual("issues_found", (string)verification["status"]);
            Assert.IsTrue(
                verification["findings"].Any(f => (string)f["code"] == "missing_asset_reference" && (string)f["property_path"] == "Reference.m_AssetGUID"),
                response.ToString()
            );
        }

        [Test]
        public void ProfileEditsValidateSparseDescendantsAndPreserveOverrides()
        {
            string variable = (string)Invoke(profiles, "CreateValue", "OwnedA", "plain");
            Invoke(profiles, "CreateValue", "OwnedB", "other");
            string child = Child("Inheriting", true);
            string grandchild = Child("Grandchild", true, child);
            string sibling = Child("Override", false);
            Invoke(profiles, "SetValue", child, "OwnedB", "[OwnedA]");

            string Child(string name, bool inherit, string parent = null)
            {
                string id = (string)Invoke(profiles, "AddProfile", name, activeProfile);
                object native = ((IEnumerable)Get(profiles, "m_Profiles")).Cast<object>().Single(p => (string)Get(p, "m_Id") == id);
                native.GetType().GetField("m_InheritedParent", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(native, parent ?? activeProfile);
                if (inherit)
                {
                    var values = (IList)Get(native, "m_Values");
                    values.Remove(values.Cast<object>().Single(v => (string)Get(v, "m_Id") == variable));
                }
                return id;
            }
            JObject Edit(string profile, string value) =>
                Call(
                    "set_profile_value",
                    new JObject
                    {
                        ["profile_id"] = profile,
                        ["variable_name"] = "OwnedA",
                        ["value"] = value,
                        ["expected_revision"] = Read()["revision"],
                        ["include_preflight"] = true,
                    }
                );
            var refused = Edit(activeProfile, "[OwnedB]");
            Assert.AreEqual("invalid_profile_value", refused.Value<string>("code"), refused.ToString());
            CollectionAssert.AreEquivalent(new[] { activeProfile, child, grandchild }, refused["data"]["affected_profile_ids"].Values<string>());
            CollectionAssert.AreEquivalent(new[] { child }, refused["data"]["invalid_profile_ids"].Values<string>());
            Assert.AreEqual("plain", Invoke(profiles, "GetValueByName", child, "OwnedA"));
            Assert.AreEqual("addressables_profile_inherited_only", Edit(child, "override").Value<string>("code"));
            var changed = Edit(activeProfile, "corrected");
            Assert.IsTrue(changed.Value<bool>("success"), changed.ToString());
            CollectionAssert.AreEquivalent(
                new[] { activeProfile, child, grandchild },
                changed["data"]["verification"]["observed_values"]["affected_profile_ids"].Values<string>()
            );
            Assert.AreEqual("corrected", Invoke(profiles, "GetValueByName", grandchild, "OwnedA"));
            Assert.AreEqual("plain", Invoke(profiles, "GetValueByName", sibling, "OwnedA"));
            var replay = Edit(child, "corrected");
            Assert.IsTrue(replay.Value<bool>("success"), replay.ToString());
            Assert.IsFalse((bool)replay["data"]["changed"]);
        }

        [Test]
        public void GuardedProfileCorrectionPreservesExistingProfileIdentityAndOtherValues()
        {
            string name = "Local.BuildPath";
            string oldValue = (string)Invoke(profiles, "GetValueByName", activeProfile, "Local.LoadPath");
            string[] labels = Labels(entry);
            JObject response = Call(
                "set_profile_value",
                new JObject
                {
                    ["profile_id"] = activeProfile,
                    ["variable_name"] = name,
                    ["value"] = "Library/OwnedAddressables",
                    ["expected_revision"] = Read("profiles").Value<string>("revision"),
                }
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual("Library/OwnedAddressables", Invoke(profiles, "GetValueByName", activeProfile, name));
            Assert.AreEqual(oldValue, Invoke(profiles, "GetValueByName", activeProfile, "Local.LoadPath"));
            Assert.AreEqual(activeProfile, Get(settings, "activeProfileId"));
            CollectionAssert.AreEqual(labels, Labels(entry));
            Assert.AreEqual(assetGuid, Get(entry, "guid"));
        }

        [Test]
        public void BracketedAddressRefusesBeforeNativeMutationAndPreservesIdentityLabelsAndBytes()
        {
            foreach (string guid in AssetDatabase.FindAssets("", new[] { root }))
            {
                UnityEngine.Object asset = AssetDatabase.LoadMainAssetAtPath(AssetDatabase.GUIDToAssetPath(guid));
                if (asset != null)
                    AssetDatabase.SaveAssetIfDirty(asset);
            }
            string[] labels = Labels(entry);
            string address = (string)Get(entry, "address");
            string guidBefore = (string)Get(entry, "guid");
            JObject before = Read();
            UnityEngine.Object nativeSettings = (UnityEngine.Object)settings;
            var bytes = Directory.GetFiles(root, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);
            JObject response = Call(
                "set_address",
                new JObject
                {
                    ["entry_guid"] = assetGuid,
                    ["address"] = "[bad]",
                    ["expected_revision"] = before["revision"],
                }
            );
            Assert.IsFalse(response.Value<bool>("success"), "Package-invalid addresses must be rejected before native SetAddress: " + response);
            Assert.AreEqual("invalid_addressables_request", response.Value<string>("code"));
            Assert.AreEqual(address, Get(entry, "address"), "Refusal must preserve the existing in-memory address.");
            Assert.AreEqual(guidBefore, Get(entry, "guid"));
            CollectionAssert.AreEqual(labels, Labels(entry));
            SameAsset(nativeSettings, AssetDatabase.LoadMainAssetAtPath(settingsPath));
            Assert.AreEqual(before.Value<string>("revision"), Read().Value<string>("revision"));
            CollectionAssert.AreEquivalent(bytes.Keys, Directory.GetFiles(root, "*", SearchOption.AllDirectories));
            foreach (var pair in bytes)
                CollectionAssert.AreEqual(pair.Value, File.ReadAllBytes(pair.Key), "Refusal must preserve owned file bytes: " + pair.Key);
        }

        [Test]
        public void StaleContinuationDuplicateAddressAndUnknownProfileRefuseBeforeWrites()
        {
            JObject before = Read("entries", 1, 1);
            Invoke(entry, "SetAddress", "owned/external", false);
            JObject stale = Call(
                "inspect",
                new JObject
                {
                    ["section"] = "entries",
                    ["page_number"] = 2,
                    ["page_size"] = 1,
                    ["expected_revision"] = before["revision"],
                }
            );
            Assert.IsFalse(stale.Value<bool>("success"), stale.ToString());
            Assert.AreEqual("stale_addressables_revision", stale.Value<string>("code"));
            JObject current = Read();
            JObject duplicate = Call(
                "set_address",
                new JObject
                {
                    ["entry_guid"] = assetGuid,
                    ["address"] = (string)Get(other, "address"),
                    ["expected_revision"] = current["revision"],
                }
            );
            Assert.IsFalse(duplicate.Value<bool>("success"), duplicate.ToString());
            JObject profile = Call(
                "set_profile_value",
                new JObject
                {
                    ["profile_id"] = new string('d', 32),
                    ["variable_name"] = "Local.BuildPath",
                    ["value"] = "Library/Owned",
                    ["expected_revision"] = current["revision"],
                }
            );
            Assert.IsFalse(profile.Value<bool>("success"), profile.ToString());
            Assert.AreEqual("owned/external", Get(entry, "address"));
            CollectionAssert.AreEqual(new[] { "owned-label" }, Labels(entry));
        }
    }
}

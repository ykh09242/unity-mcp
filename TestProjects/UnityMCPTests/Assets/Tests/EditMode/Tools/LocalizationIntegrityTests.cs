using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace MCPForUnityTests.Editor.Tools
{
    public class LocalizationPackageCapabilitiesTests
    {
        [TestCase(false, 32)]
        [TestCase(true, 32)]
        [TestCase(false, 33)]
        [TestCase(true, 33)]
        public void ProposedFallbacksCountEveryRootEdgeAndSharedSuffix(bool reversed, int depth)
        {
            IEnumerable<int> Edges(int node)
            {
                if (node == 0)
                    return reversed ? new[] { 1, 3 } : new[] { 3, 1 };
                return node < depth ? new[] { node + 1 } : Array.Empty<int>();
            }
            bool Cycle() => MCPForUnity.Editor.Tools.Localization.ManageLocalization.HasFallbackCycle(0, Edges);
            if (depth == 32)
                Assert.IsFalse(Cycle());
            else
                StringAssert.Contains("fallback_limit", Assert.Throws<ArgumentException>(() => Cycle()).Message);
        }

        [Test]
        public void ProposedFallbacksCheckTheCombinedGraphBudgetAndCycles()
        {
            Assert.IsTrue(MCPForUnity.Editor.Tools.Localization.ManageLocalization.HasFallbackCycle(0, x => new[] { 1 - x }));
            IEnumerable<int> Edges(int node) =>
                node == 0 ? Enumerable.Range(1, 32)
                : node <= 32 ? Enumerable.Range(100 + 8 * node, 8)
                : Array.Empty<int>();
            Assert.Throws<ArgumentException>(() => MCPForUnity.Editor.Tools.Localization.ManageLocalization.HasFallbackCycle(0, Edges));
        }

        [Test]
        public void ReportsIdentityAndFallbacksFromTheInstalledFormat()
        {
            Type Find(string name) =>
                UnityAssembliesCompat.GetLoadedAssemblies().Select(a => a.GetType("UnityEngine.Localization." + name)).FirstOrDefault(t => t != null);
            JObject Send(string action) =>
                JObject.FromObject(MCPForUnity.Editor.Tools.Localization.ManageLocalization.HandleCommand(new JObject { ["action"] = action }));
            var result = Send("capabilities");
            Assert.IsTrue((bool)result["success"], result.ToString());
            var caps = result["data"];
            var locale = Find("Locale");
            Assert.AreEqual(locale != null, (bool)caps["package_available"]);
            if (locale == null)
            {
                Assert.IsNull((string)caps["string_entry_identity"]);
                Assert.AreEqual(0, (int)caps["max_fallback_locale_paths"]);
                StringAssert.Contains("localization_package_unavailable", Send("list_tables").ToString());
                return;
            }
            var table = Find("Tables.StringTable") ?? Find("StringTable");
            Assert.IsNotNull(table);
            bool nameOnly = table.GetMethod("AddKey", new[] { typeof(string) }) != null && table.GetMethod("GetEntry", new[] { typeof(uint) }) == null;
            Assert.AreEqual(nameOnly ? "key_name" : "key_id", (string)caps["string_entry_identity"]);
            Assert.AreEqual(Find("Tables.StringTableEntry")?.GetProperty("IsSmart") != null, (bool)caps["smart_strings_supported"]);
            Assert.AreEqual(Find("Metadata.FallbackLocale") == null ? 1 : 32, (int)caps["max_fallback_locale_paths"]);
        }
    }

    [Parallelizable(ParallelScope.None)]
    public class LocalizationIntegrityTests
    {
        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        public void LocalizationRollback(bool dirtyInReadback, bool dirtyInApply)
        {
            var owner = ScriptableObject.CreateInstance<UnityEngine.UIElements.PanelSettings>();
            owner.name = "Owner";
            var sibling = ScriptableObject.CreateInstance<UnityEngine.UIElements.PanelSettings>();
            sibling.name = "Sibling";
            sibling.scale = 1;
            var path = folder + "/Shared.asset";
            AssetDatabase.CreateAsset(owner, path);
            AssetDatabase.AddObjectToAsset(sibling, owner);
            EditorUtility.SetDirty(owner);
            EditorUtility.SetDirty(sibling);
            AssetDatabase.SaveAssetIfDirty(owner);
            Assert.IsFalse(EditorUtility.IsDirty(sibling));
            var before = System.IO.File.ReadAllBytes(path);
            Action apply = () =>
            {
                owner.scale = 2;
                if (dirtyInApply)
                {
                    sibling.scale = 7;
                    EditorUtility.SetDirty(sibling);
                }
            };
            Func<JObject> readback = () =>
            {
                if (dirtyInReadback)
                {
                    sibling.scale = 7;
                    EditorUtility.SetDirty(sibling);
                    throw new InvalidOperationException("fixture readback");
                }
                return new JObject();
            };
            var persist = typeof(MCPForUnity.Editor.Tools.Localization.ManageLocalization).GetMethod("Persist", BindingFlags.Static | BindingFlags.NonPublic);
            var response = JObject.FromObject(persist.Invoke(null, new object[] { owner, apply, readback }));
            bool wasDirty = EditorUtility.IsDirty(sibling);
            bool sameBytes = before.SequenceEqual(System.IO.File.ReadAllBytes(path));
            Assert.AreEqual(!dirtyInReadback && !dirtyInApply, response.Value<bool>("success"), response.ToString());
            if (dirtyInApply)
            {
                Assert.IsTrue(wasDirty && sameBytes);
                Assert.IsFalse(EditorUtility.IsDirty(owner));
                Assert.AreEqual(1, owner.scale);
                Assert.AreEqual(7, sibling.scale);
            }
            if (dirtyInReadback)
            {
                Assert.AreEqual(true, (bool)response["data"]["restored_loaded_state"]);
                Assert.AreEqual(false, (bool)response["data"]["rollback_saved"]);
                string diskPath = folder + "/SavedBytes.asset";
                System.IO.File.WriteAllBytes(diskPath, System.IO.File.ReadAllBytes(path));
                AssetDatabase.ImportAsset(diskPath, ImportAssetOptions.ForceSynchronousImport);
                var actual = AssetDatabase.LoadAllAssetsAtPath(diskPath).OfType<UnityEngine.UIElements.PanelSettings>().Single(x => x.name == "Sibling");
                Assert.IsTrue(
                    wasDirty && !sameBytes && actual.scale == 1,
                    "dirtyBeforeReimport=" + wasDirty + ",equalBytes=" + sameBytes + ",reloadedSiblingScale=" + actual.scale
                );
            }
        }

        private string folder;
        private string folderGuid;
        private Object en;
        private Object fr;
        private Object shared;
        private Object enTable;
        private Object frTable;
        private Object assetTable;
        private Texture2D icon;
        private Object addressableSettings;
        private Object previousCurrentConfig;
        private Object previousLegacyConfig;
        private object previousSettingsCache;
        private FieldInfo settingsCacheField;
        private string currentConfigKey;
        private string legacyConfigKey;
        private string originalDefaultFolderGuid;
        private AddressablesImportScope importScope;

        private sealed class AddressablesImportScope : IDisposable
        {
            private readonly IDictionary callbacks;
            private readonly Dictionary<int, Delegate[]> saved = new Dictionary<int, Delegate[]>();
            private readonly IList registrations;
            private readonly List<(int Index, object Value)> savedRegistrations = new List<(int, object)>();
            private readonly Type settingsType;
            public Object OwnedSettings;

            public AddressablesImportScope(Type settingsType)
            {
                this.settingsType = settingsType;
                object handler = ImportHandler();
                Type handlerType = handler.GetType();
                Assert.IsFalse((bool)handlerType.GetField("m_IsInvoking", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(handler));
                callbacks = (IDictionary)handlerType.GetField("m_SortedInvocationList", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(handler);
                registrations = (IList)handlerType.GetField("m_RegisterQueue", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(handler);
                for (int index = 0; index < registrations.Count; index++)
                    if (IsSettingsImport(RegistrationCallback(registrations[index])))
                        savedRegistrations.Add((index, registrations[index]));
                foreach (var registration in savedRegistrations.AsEnumerable().Reverse())
                    registrations.RemoveAt(registration.Index);
                foreach (int order in callbacks.Keys.Cast<int>().ToArray())
                {
                    Delegate[] original = ((Delegate)callbacks[order]).GetInvocationList();
                    if (!original.Any(IsSettingsImport))
                        continue;
                    saved.Add(order, original);
                    SetCallbacks(order, original.Where(callback => !IsSettingsImport(callback)));
                }
            }

            private bool IsSettingsImport(Delegate callback) =>
                settingsType.IsInstanceOfType(callback.Target) && callback.Method.Name == "OnPostprocessAllAssets";

            private static Delegate RegistrationCallback(object registration) => (Delegate)registration.GetType().GetField("Item2").GetValue(registration);

            private void SetCallbacks(int order, IEnumerable<Delegate> values)
            {
                Delegate combined = Delegate.Combine(values.ToArray());
                if (combined == null)
                    callbacks.Remove(order);
                else
                    callbacks[order] = combined;
            }

            public void Dispose()
            {
                // A delayed package initialization can register the temporary default.
                // Remove only that exact target, never unrelated import observers.
                foreach (int order in callbacks.Keys.Cast<int>().ToArray())
                    SetCallbacks(
                        order,
                        ((Delegate)callbacks[order])
                            .GetInvocationList()
                            .Where(callback => ReferenceEquals(OwnedSettings, null) || !ReferenceEquals(callback.Target, OwnedSettings))
                    );
                foreach (var bucket in saved)
                {
                    var current = callbacks.Contains(bucket.Key) ? ((Delegate)callbacks[bucket.Key]).GetInvocationList().ToList() : new List<Delegate>();
                    for (int index = 0; index < bucket.Value.Length; index++)
                    {
                        Delegate callback = bucket.Value[index];
                        if (!IsSettingsImport(callback))
                            continue;
                        Delegate next = bucket.Value.Skip(index + 1).FirstOrDefault(current.Contains);
                        int insertion = next == null ? current.Count : current.IndexOf(next);
                        current.Insert(insertion, callback);
                    }
                    SetCallbacks(bucket.Key, current);
                }
                for (int index = registrations.Count - 1; index >= 0; index--)
                    if (!ReferenceEquals(OwnedSettings, null) && ReferenceEquals(RegistrationCallback(registrations[index]).Target, OwnedSettings))
                        registrations.RemoveAt(index);
                foreach (var registration in savedRegistrations)
                    registrations.Insert(Math.Min(registration.Index, registrations.Count), registration.Value);
                saved.Clear();
                savedRegistrations.Clear();
            }
        }

        private static object ImportHandler() =>
            Type.GetType("UnityEditor.AddressableAssets.Settings.AddressablesAssetPostProcessor, Unity.Addressables.Editor", true)
                .GetProperty("OnPostProcess", BindingFlags.Static | BindingFlags.Public)
                .GetValue(null);

        private void ConfigureOwnedAddressables()
        {
            Type defaults = Type.GetType("UnityEditor.AddressableAssets.AddressableAssetSettingsDefaultObject, Unity.Addressables.Editor", true);
            Type settingsType = Type.GetType("UnityEditor.AddressableAssets.Settings.AddressableAssetSettings, Unity.Addressables.Editor", true);
            currentConfigKey = (string)defaults.GetField("kDefaultConfigObjectName").GetValue(null);
            legacyConfigKey = (string)defaults.GetField("kDefaultConfigAssetName").GetValue(null);
            FieldInfo cache = defaults.GetField("s_DefaultSettingsObject", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(cache, "The fixture must preserve the package's cached default settings.");
            EditorBuildSettings.TryGetConfigObject(currentConfigKey, out previousCurrentConfig);
            EditorBuildSettings.TryGetConfigObject(legacyConfigKey, out previousLegacyConfig);
            previousSettingsCache = cache.GetValue(null);
            settingsCacheField = cache;
            originalDefaultFolderGuid = AssetDatabase.AssetPathToGUID("Assets/AddressableAssetsData");
            importScope = new AddressablesImportScope(settingsType);

            string settingsFolder = folder + "/Addressables";
            Assert.IsNotEmpty(AssetDatabase.CreateFolder(folder, "Addressables"));
            addressableSettings = (Object)
                settingsType
                    .GetMethod("Create", new[] { typeof(string), typeof(string), typeof(bool), typeof(bool) })
                    .Invoke(null, new object[] { settingsFolder, "Settings", false, false });
            string settingsPath = settingsFolder + "/Settings.asset";
            AssetDatabase.CreateAsset(addressableSettings, settingsPath);
            AssetDatabase.SaveAssetIfDirty(addressableSettings);
            UnityEngine.Resources.UnloadAsset(addressableSettings);
            addressableSettings = AssetDatabase.LoadAssetAtPath(settingsPath, settingsType);
            Assert.IsNotNull(addressableSettings);
            importScope.OwnedSettings = addressableSettings;

            // Installing a persisted current-format config avoids the public setter's
            // global-folder creation and the legacy getter's automatic migration.
            var config = ScriptableObject.CreateInstance(defaults);
            using (var serialized = new SerializedObject(config))
            {
                SerializedProperty guid = serialized.FindProperty("m_AddressableAssetSettingsGuid");
                Assert.IsNotNull(guid);
                guid.stringValue = AssetDatabase.AssetPathToGUID(settingsPath);
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }
            AssetDatabase.CreateAsset(config, settingsFolder + "/DefaultObject.asset");
            AssetDatabase.SaveAssetIfDirty(config);
            EditorBuildSettings.RemoveConfigObject(currentConfigKey);
            EditorBuildSettings.RemoveConfigObject(legacyConfigKey);
            EditorBuildSettings.AddConfigObject(currentConfigKey, config, true);
            cache.SetValue(null, addressableSettings);
            Assert.AreSame(addressableSettings, defaults.GetMethod("GetSettings").Invoke(null, new object[] { false }));
        }

        private void RestoreAddressables()
        {
            if (settingsCacheField == null)
                return;
            try
            {
                EditorBuildSettings.RemoveConfigObject(currentConfigKey);
                EditorBuildSettings.RemoveConfigObject(legacyConfigKey);
                if (previousCurrentConfig != null)
                    EditorBuildSettings.AddConfigObject(currentConfigKey, previousCurrentConfig, true);
                if (previousLegacyConfig != null)
                    EditorBuildSettings.AddConfigObject(legacyConfigKey, previousLegacyConfig, true);
            }
            finally
            {
                settingsCacheField.SetValue(null, previousSettingsCache);
                settingsCacheField = null;
            }
        }

        private static Type Kind(string name) =>
            UnityAssembliesCompat.GetLoadedAssemblies().Select(a => a.GetType("UnityEngine.Localization." + name)).FirstOrDefault(t => t != null);

        private static object Get(object target, string name) => target.GetType().GetProperty(name).GetValue(target);

        private static void Set(object target, string name, object value) => target.GetType().GetProperty(name).SetValue(target, value);

        private static object Call(object target, string name, Type[] signature, params object[] args) =>
            target.GetType().GetMethod(name, signature).Invoke(target, args);

        private string PathOf(Object obj) => AssetDatabase.GetAssetPath(obj);

        private Object Create(string name, string path)
        {
            var asset = ScriptableObject.CreateInstance(Kind(name));
            AssetDatabase.CreateAsset(asset, folder + "/" + path + ".asset");
            return asset;
        }

        private object Add(Object table, long id, string value) => Call(table, "AddEntry", new[] { typeof(long), typeof(string) }, id, value);

        private object Entry(Object table, long id) => Call(table, "GetEntry", new[] { typeof(long) }, id);

        private JObject Send(string action, JObject request = null)
        {
            request = request ?? new JObject();
            request["action"] = action;
            Type tool = UnityAssembliesCompat
                .GetLoadedAssemblies()
                .Select(a => a.GetType("MCPForUnity.Editor.Tools.Localization.ManageLocalization"))
                .FirstOrDefault(t => t != null);
            if (tool == null)
                return new JObject { ["success"] = false, ["message"] = "Localization tool absent from public baseline." };
            return JObject.FromObject(tool.GetMethod("HandleCommand").Invoke(null, new object[] { request }));
        }

        private JObject Inspect(params Object[] tables)
        {
            JObject result = Send("inspect", new JObject { ["table_paths"] = new JArray(tables.Select(PathOf)), ["argument_names"] = new JArray("player") });
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            return (JObject)result["data"];
        }

        private string Revision(Object table) => Inspect(table)["tables"][0].Value<string>("revision");

        private JObject SendBatch(string action, JObject request)
        {
            CommandRegistry.Initialize();
            using var consent = new MCPForUnityTests.Editor.Services.ScopedConsentTestState("batch_execute", "manage_localization");
            using var availability = new MCPForUnityTests.Editor.Services.ScopedRegistryAvailabilityTestState(new[] { "manage_localization" });
            request = (JObject)request.DeepClone();
            request["action"] = action;
            var original = request.DeepClone();
            var envelope = JObject.FromObject(
                BatchExecute
                    .HandleCommand(new JObject { ["commands"] = new JArray(new JObject { ["tool"] = "manage_localization", ["params"] = request }) })
                    .GetAwaiter()
                    .GetResult()
            );
            Assert.IsTrue(JToken.DeepEquals(original, request));
            var result = envelope.SelectToken("data.results[0].result") as JObject;
            Assert.IsNotNull(result, envelope.ToString());
            return result;
        }

        [Test]
        public void BatchReadAndRevisionMutation_PreserveExactSnakeCaseFields()
        {
            JObject read = SendBatch("inspect", new JObject { ["table_paths"] = new JArray(PathOf(frTable)), ["argument_names"] = new JArray("player") });
            Assert.IsTrue(read.Value<bool>("success"), read.ToString());
            string revision = (string)read["data"]["tables"][0]["revision"];
            string guid = AssetDatabase.AssetPathToGUID(PathOf(frTable));
            JObject result = SendBatch(
                "set_string_entry",
                new JObject
                {
                    ["table_path"] = PathOf(frTable),
                    ["key_id"] = "102",
                    ["value"] = "Conserve",
                    ["is_smart"] = false,
                    ["expected_revision"] = revision,
                }
            );
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            string path = PathOf(frTable);
            Assert.IsTrue((bool)result["data"]["verification"]["complete"], result.ToString());
            Assert.AreEqual("102", (string)result["data"]["verification"]["observed_values"]["key_id"]);
            Assert.IsTrue((bool)result["data"]["verification"]["observed_values"]["matches_requested"]);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
            frTable = AssetDatabase.LoadMainAssetAtPath(path);
            Assert.AreEqual("Conserve", Get(Entry(frTable, 102), "Value"));
            Assert.AreEqual("Bonjour", Get(Entry(frTable, 101), "Value"));
            Assert.IsFalse((bool)Get(Entry(frTable, 102), "IsSmart"));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));
            Assert.AreNotEqual(revision, Revision(frTable));
        }

        [TestCase("expected_revision", "null")]
        [TestCase("expected_revision", "42")]
        [TestCase("key_id", "102")]
        [TestCase("is_smart", "\"false\"")]
        [TestCase("table_path", "[]")]
        [TestCase("expectedRevision", "\"alias\"")]
        public void BatchMalformedMutation_RefusesBeforeNativeOrSourceChanges(string field, string value)
        {
            string revision = Revision(frTable);
            string path = PathOf(frTable);
            byte[] before = System.IO.File.ReadAllBytes(path);
            var request = new JObject
            {
                ["table_path"] = path,
                ["key_id"] = "101",
                ["value"] = "Overwrite",
                ["is_smart"] = false,
                ["expected_revision"] = revision,
            };
            request[field] = JToken.Parse(value);
            JObject result = SendBatch("set_string_entry", request);
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual("Bonjour", Get(Entry(frTable, 101), "Value"));
            Assert.IsFalse(EditorUtility.IsDirty(frTable));
            CollectionAssert.AreEqual(before, System.IO.File.ReadAllBytes(path));
            Assert.AreEqual(revision, Revision(frTable));
        }

        [Test]
        public void LongLocalizedTextRoundTripsWithoutTruncation()
        {
            string value = new string('x', 16000);
            string revision = Revision(frTable);
            JObject result = Send(
                "set_string_entry",
                new JObject
                {
                    ["table_path"] = PathOf(frTable),
                    ["key_id"] = "101",
                    ["value"] = value,
                    ["expected_revision"] = revision,
                }
            );
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(value, Get(Entry(frTable, 101), "Value"));
            Assert.AreNotEqual(revision, Revision(frTable));
        }

        [Test]
        public void LargeLocalizationTableIncludesKeysBeyondTheOldLimit()
        {
            for (int index = 0; index < 5000; index++)
            {
                long id = 1000 + index;
                Call(shared, "AddKey", new[] { typeof(string), typeof(long) }, "Generated" + index, id);
                Add(enTable, id, "Translation " + index);
            }
            EditorUtility.SetDirty(shared);
            EditorUtility.SetDirty(enTable);
            AssetDatabase.SaveAssets();
            using (var stream = new System.IO.FileStream(PathOf(enTable), System.IO.FileMode.Append, System.IO.FileAccess.Write))
            {
                byte[] padding = System.Text.Encoding.ASCII.GetBytes("#" + new string('x', 8190) + "\n");
                for (int index = 0; index < 256; index++)
                    stream.Write(padding, 0, padding.Length);
            }
            JObject data = Inspect(enTable);
            Assert.IsTrue(data.ToString().Contains("Generated4999"));
            string first = (string)data["tables"][0]["revision"];
            Assert.AreEqual(first, Revision(enTable), "Unchanged large table revisions must remain stable.");
            Set(Entry(enTable, 5999L), "Value", "Changed final translation");
            Assert.AreNotEqual(first, Revision(enTable), "Late-entry edits must invalidate the complete revision.");
        }

        private JObject Page(Object table, int limit, int offset = 0, string revision = null, JArray arguments = null)
        {
            var request = new JObject
            {
                ["table_paths"] = new JArray(PathOf(table)),
                ["offset"] = offset,
                ["limit"] = limit,
            };
            if (revision != null)
                request["expected_revision"] = revision;
            if (arguments != null)
                request["argument_names"] = arguments;
            return Send("inspect", request);
        }

        [Test]
        public void PagedInspectionReturnsAll50001MissingKeysAndFindingsExactlyOnce()
        {
            Call(frTable, "RemoveEntry", new[] { typeof(long) }, 101L);
            var expected = new List<string> { "101", "102", "103" };
            var addKey = shared.GetType().GetMethod("AddKey", new[] { typeof(string), typeof(long) });
            for (long id = 1000; expected.Count < 50001; id++)
            {
                string text = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                addKey.Invoke(shared, new object[] { "key" + text, id });
                expected.Add(text);
            }
            EditorUtility.SetDirty(shared);
            AssetDatabase.SaveAssetIfDirty(shared);
            var keys = new List<string>();
            var findings = new List<string>();
            int? offset = 0;
            string revision = null;
            do
            {
                JObject page = Page(frTable, 4096, offset.Value, revision);
                Assert.IsTrue(page.Value<bool>("success"), page.Value<string>("error"));
                var data = (JObject)page["data"];
                revision ??= data.Value<string>("revision");
                Assert.AreEqual(revision, data.Value<string>("revision"));
                Assert.AreEqual(expected.Count, data.Value<int>("total"));
                var rows = (JArray)data["tables"][0]["keys"];
                Assert.That(rows.Count, Is.InRange(1, 4096));
                keys.AddRange(rows.Select(r => r.Value<string>("key_id")));
                foreach (JToken finding in data["findings"])
                {
                    Assert.AreEqual("missing_translation", finding.Value<string>("code"));
                    findings.Add(finding.Value<string>("key_id"));
                }
                offset = data.Value<int?>("next_offset");
                if (offset.HasValue)
                    Assert.AreEqual(keys.Count, offset.Value);
            } while (offset.HasValue);
            CollectionAssert.AreEqual(expected, keys);
            CollectionAssert.AreEqual(expected, findings);
        }

        [Test]
        public void DuplicateAndOrphanFindingsArePagedOnceAcrossKeyBoundaries()
        {
            Call(shared, "AddKey", new[] { typeof(string), typeof(long) }, "Greeting", 104L);
            IList entries = (IList)Get(shared, "Entries");
            entries.Add(entries[0]); // Deliberately malformed duplicate ID spanning pages.
            Add(frTable, 900, "orphan");
            Add(frTable, 700, "orphan");
            JObject full = Inspect(frTable);
            var keys = new JArray();
            var findings = new List<string>();
            int? offset = 0;
            string revision = null;
            do
            {
                JObject page = Page(frTable, 1, offset.Value, revision, new JArray("player"));
                Assert.IsTrue(page.Value<bool>("success"), page.ToString());
                var data = (JObject)page["data"];
                revision ??= data.Value<string>("revision");
                foreach (var key in data["tables"][0]["keys"])
                    keys.Add(key);
                findings.AddRange(data["findings"].Select(f => f.Value<string>("code") + "/" + f.Value<string>("key_id")));
                int? next = data.Value<int?>("next_offset");
                if (next.HasValue)
                    Assert.AreEqual(offset.Value + 1, next.Value);
                offset = next;
            } while (offset.HasValue);
            Assert.IsTrue(JToken.DeepEquals(full["tables"][0]["keys"], keys));
            CollectionAssert.AreEquivalent(full["findings"].Select(f => f.Value<string>("code") + "/" + f.Value<string>("key_id")), findings);
            CollectionAssert.AreEqual(new[] { "orphan_entry/700", "orphan_entry/900" }, findings.Where(f => f.StartsWith("orphan_entry/")));
        }

        [TestCase("table")]
        [TestCase("shared")]
        [TestCase("source")]
        [TestCase("arguments")]
        [TestCase("asset_target")]
        public void ContinuationRejectsChangedInspectionInputs(string change)
        {
            Object table = change == "asset_target" ? assetTable : enTable;
            var arguments = new JArray("player");
            JObject first = Page(table, 1, arguments: arguments);
            Assert.IsTrue(first.Value<bool>("success"), first.ToString());
            Assert.AreEqual(Revision(table), first["data"]["tables"][0].Value<string>("revision"));
            string revision = first["data"].Value<string>("revision");
            switch (change)
            {
                case "table":
                    Set(Entry(enTable, 103), "Value", "Unmarked edit outside page");
                    break;
                case "shared":
                    Call(shared, "AddKey", new[] { typeof(string), typeof(long) }, "Later", 999L);
                    break;
                case "source":
                    System.IO.File.AppendAllText(PathOf(table), "\n# external edit\n");
                    break;
                case "arguments":
                    arguments.Add("missing");
                    break;
                case "asset_target":
                    Assert.IsEmpty(AssetDatabase.MoveAsset(PathOf(icon), folder + "/MovedIcon.asset"));
                    break;
            }
            JObject later = Page(table, 1, 1, revision, arguments);
            Assert.IsFalse(later.Value<bool>("success"), later.ToString());
            StringAssert.Contains("stale_revision", later.Value<string>("error"));
        }

        [Test]
        public void EscapedAndMultibyteValuesFitInspectionPageBudgetWithoutTruncation()
        {
            string value = string.Concat(Enumerable.Repeat("界\u0001", 32768));
            for (long id = 201; id <= 208; id++)
            {
                Call(shared, "AddKey", new[] { typeof(string), typeof(long) }, "large" + id, id);
                Add(frTable, id, value);
            }
            var ids = new List<long>();
            string revision = null;
            int? offset = 0;
            do
            {
                JObject page = Page(frTable, 4096, offset.Value, revision);
                Assert.IsTrue(page.Value<bool>("success"), page.Value<string>("error"));
                Assert.LessOrEqual(System.Text.Encoding.UTF8.GetByteCount(page.ToString(Newtonsoft.Json.Formatting.None)), 1024 * 1024);
                foreach (var key in page["data"]["tables"][0]["keys"])
                {
                    long id = key.Value<long>("key_id");
                    if (id >= 201)
                    {
                        Assert.AreEqual(value, key.Value<string>("value"));
                        ids.Add(id);
                    }
                }
                int? next = page["data"].Value<int?>("next_offset");
                if (revision == null)
                    Assert.IsTrue(next.HasValue, "Encoded byte budget must cut the first page before its item limit.");
                if (next.HasValue)
                    Assert.Greater(next.Value, offset.Value);
                offset = next;
                revision = page["data"].Value<string>("revision");
            } while (offset.HasValue);
            CollectionAssert.AreEqual(Enumerable.Range(201, 8).Select(i => (long)i), ids);
        }

        [Test]
        public void PagedInspectionRejectsUnboundAndInvalidRanges()
        {
            foreach (
                JObject invalid in new[]
                {
                    Page(frTable, 0),
                    Page(frTable, 4097),
                    Page(frTable, 1, -1),
                    Page(frTable, 1, 200001),
                    Page(frTable, 1, 1),
                    Page(frTable, 1, 1, "invalid"),
                    Send("inspect", new JObject { ["table_paths"] = new JArray(PathOf(enTable), PathOf(frTable)), ["limit"] = 1 }),
                }
            )
                Assert.IsFalse(invalid.Value<bool>("success"), invalid.ToString());
        }

        [SetUp]
        public void Setup()
        {
            if (Kind("Tables.SharedTableData")?.GetMethod("AddKey", new[] { typeof(string), typeof(long) }) == null)
                Assert.Ignore("This fixture uses explicit Int64 shared key IDs.");
            try
            {
                InitializeFixture();
            }
            catch
            {
                Cleanup();
                throw;
            }
        }

        private void InitializeFixture()
        {
            folder = "Assets/LocalizationIntegrity_" + Guid.NewGuid().ToString("N");
            folderGuid = AssetDatabase.CreateFolder("Assets", folder.Substring(7));
            Assert.IsNotEmpty(folderGuid);
            ConfigureOwnedAddressables();
            en = (Object)Kind("Locale").GetMethod("CreateLocale", new[] { typeof(string) }).Invoke(null, new object[] { "en" });
            fr = (Object)Kind("Locale").GetMethod("CreateLocale", new[] { typeof(string) }).Invoke(null, new object[] { "fr" });
            AssetDatabase.CreateAsset(en, folder + "/en.asset");
            AssetDatabase.CreateAsset(fr, folder + "/fr.asset");
            shared = Create("Tables.SharedTableData", "Shared");
            Set(shared, "TableCollectionName", "OwnedStrings");
            foreach (var pair in new[] { (101L, "Greeting"), (102L, "Missing"), (103L, "Smart") })
                Call(shared, "AddKey", new[] { typeof(string), typeof(long) }, pair.Item2, pair.Item1);
            enTable = Create("Tables.StringTable", "English");
            frTable = Create("Tables.StringTable", "French");
            Set(enTable, "SharedData", shared);
            Set(frTable, "SharedData", shared);
            Set(enTable, "LocaleIdentifier", Get(en, "Identifier"));
            Set(frTable, "LocaleIdentifier", Get(fr, "Identifier"));
            Add(enTable, 101, "Hello");
            Add(enTable, 102, "Retained");
            Set(Add(enTable, 103, "Hello {missing}"), "IsSmart", true);
            Add(frTable, 101, "Bonjour");
            Object assets = Create("Tables.SharedTableData", "AssetShared");
            Set(assets, "TableCollectionName", "OwnedAssets");
            Call(assets, "AddKey", new[] { typeof(string), typeof(long) }, "Broken", 201L);
            Call(assets, "AddKey", new[] { typeof(string), typeof(long) }, "Retained", 202L);
            assetTable = Create("Tables.AssetTable", "AssetEnglish");
            Set(assetTable, "SharedData", assets);
            Set(assetTable, "LocaleIdentifier", Get(en, "Identifier"));
            icon = new Texture2D(2, 2);
            AssetDatabase.CreateAsset(icon, folder + "/Icon.asset");
            Add(assetTable, 201, "11111111111111111111111111111111");
            Add(assetTable, 202, AssetDatabase.AssetPathToGUID(PathOf(icon)));
            foreach (Object obj in new[] { en, fr, shared, enTable, frTable, assets, assetTable, icon })
            {
                EditorUtility.SetDirty(obj);
                AssetDatabase.SaveAssetIfDirty(obj);
            }
            Assert.AreEqual("Bonjour", Get(Entry(frTable, 101), "Value"));
            Assert.AreEqual(AssetDatabase.AssetPathToGUID(PathOf(icon)), Get(Entry(assetTable, 202), "Guid"));
        }

        [TearDown]
        public void Cleanup()
        {
            bool ownsFolder = folder != null && AssetDatabase.AssetPathToGUID(folder) == folderGuid;
            try
            {
                // Locale/table deletion callbacks must still see the owned settings,
                // especially when the saved user configuration is legacy or absent.
                if (ownsFolder)
                    foreach (string name in new[] { "en", "fr", "English", "French", "AssetEnglish", "AssetFrench", "Shared", "AssetShared", "Icon" })
                    {
                        string path = folder + "/" + name + ".asset";
                        if (!string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(path)))
                            AssetDatabase.DeleteAsset(path);
                    }
            }
            finally
            {
                try
                {
                    RestoreAddressables();
                }
                finally
                {
                    try
                    {
                        if (ownsFolder)
                            AssetDatabase.DeleteAsset(folder);
                    }
                    finally
                    {
                        importScope?.Dispose();
                        importScope = null;
                    }
                }
            }
        }

        [Test]
        public void FixtureLocalesUseOwnedAddressablesWithoutCreatingDefaultFolder()
        {
            Assert.AreEqual(originalDefaultFolderGuid, AssetDatabase.AssetPathToGUID("Assets/AddressableAssetsData"));
            Assert.IsTrue(PathOf(addressableSettings).StartsWith(folder + "/", StringComparison.Ordinal));
            foreach (Object locale in new[] { en, fr })
            {
                object entry = Call(
                    addressableSettings,
                    "FindAssetEntry",
                    new[] { typeof(string), typeof(bool) },
                    AssetDatabase.AssetPathToGUID(PathOf(locale)),
                    false
                );
                Assert.IsNotNull(entry, "The imported locale must belong to the fixture's Addressables settings.");
                var group = (Object)Get(entry, "parentGroup");
                Assert.IsTrue(PathOf(group).StartsWith(folder + "/", StringComparison.Ordinal), PathOf(group));
            }
        }

        private static void BeforeSettingsImport(string[] imported, string[] deleted, string[] moved, string[] movedFrom) { }

        private static void AfterSettingsImport(string[] imported, string[] deleted, string[] moved, string[] movedFrom) { }

        [TestCase(false)]
        [TestCase(true)]
        public void ExistingSettingsAndImportRegistrationSurviveNestedFixture(bool registerSettings)
        {
            object handler = ImportHandler();
            MethodInfo register = handler.GetType().GetMethod("Register");
            MethodInfo unregister = handler.GetType().GetMethod("Unregister");
            Type callbackType = register.GetParameters()[0].ParameterType;
            var before = Delegate.CreateDelegate(
                callbackType,
                typeof(LocalizationIntegrityTests).GetMethod(nameof(BeforeSettingsImport), BindingFlags.Static | BindingFlags.NonPublic)
            );
            var after = Delegate.CreateDelegate(
                callbackType,
                typeof(LocalizationIntegrityTests).GetMethod(nameof(AfterSettingsImport), BindingFlags.Static | BindingFlags.NonPublic)
            );
            var settingsCallback = Delegate.CreateDelegate(
                callbackType,
                addressableSettings,
                addressableSettings.GetType().GetMethod("OnPostprocessAllAssets", BindingFlags.Instance | BindingFlags.NonPublic)
            );
            const int order = -137;
            var registrations = (IList)handler.GetType().GetField("m_RegisterQueue", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(handler);
            object queuedRegistration = null;
            var nested = new LocalizationIntegrityTests();
            try
            {
                register.Invoke(handler, new object[] { before, order });
                if (registerSettings)
                    register.Invoke(handler, new object[] { settingsCallback, order });
                register.Invoke(handler, new object[] { after, order });
                if (registerSettings)
                {
                    queuedRegistration = Activator.CreateInstance(registrations.GetType().GetGenericArguments()[0], order, settingsCallback);
                    registrations.Add(queuedRegistration);
                }
                AssetDatabase.SaveAssetIfDirty(addressableSettings);
                Object[] groups = ((IEnumerable)Get(addressableSettings, "groups")).Cast<Object>().ToArray();
                string[] entries = groups
                    .SelectMany(group => ((IEnumerable)Get(group, "entries")).Cast<object>())
                    .Select(entry => (string)Get(entry, "guid"))
                    .OrderBy(value => value)
                    .ToArray();
                int dirtyCount = EditorUtility.GetDirtyCount(addressableSettings);
                string serialized = EditorJsonUtility.ToJson(addressableSettings);
                byte[] bytes = System.IO.File.ReadAllBytes(PathOf(addressableSettings));
                var callbacks = (IDictionary)
                    handler.GetType().GetField("m_SortedInvocationList", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(handler);
                Delegate[] originalOrder = ((Delegate)callbacks[order]).GetInvocationList();
                object[] originalQueue = registrations.Cast<object>().ToArray();

                nested.Setup();
                nested.Cleanup();

                CollectionAssert.AreEqual(groups, ((IEnumerable)Get(addressableSettings, "groups")).Cast<Object>().ToArray());
                CollectionAssert.AreEqual(
                    entries,
                    groups
                        .SelectMany(group => ((IEnumerable)Get(group, "entries")).Cast<object>())
                        .Select(entry => (string)Get(entry, "guid"))
                        .OrderBy(value => value)
                        .ToArray()
                );
                Assert.AreEqual(dirtyCount, EditorUtility.GetDirtyCount(addressableSettings));
                Assert.AreEqual(serialized, EditorJsonUtility.ToJson(addressableSettings));
                CollectionAssert.AreEqual(bytes, System.IO.File.ReadAllBytes(PathOf(addressableSettings)));
                CollectionAssert.AreEqual(originalOrder, ((Delegate)callbacks[order]).GetInvocationList());
                CollectionAssert.AreEqual(originalQueue, registrations.Cast<object>().ToArray());
            }
            finally
            {
                try
                {
                    nested.Cleanup();
                }
                finally
                {
                    if (queuedRegistration != null)
                        registrations.Remove(queuedRegistration);
                    unregister.Invoke(handler, new object[] { before });
                    unregister.Invoke(handler, new object[] { settingsCallback });
                    unregister.Invoke(handler, new object[] { after });
                }
            }
        }

        [Test]
        public void CapabilitiesExposeInstalledVersion()
        {
            JObject result = Send("capabilities");
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(
                UnityEditor.PackageManager.PackageInfo.FindForAssembly(Kind("Locale").Assembly).version,
                result["data"].Value<string>("package_version")
            );
        }

        [Test]
        public void TwoLocalesReportMissingAndSmartArgumentsWithoutChangingTranslations()
        {
            JObject data = Inspect(enTable, frTable);
            Assert.IsTrue(data["findings"].Any(f => f.Value<string>("code") == "missing_translation"));
            Assert.IsTrue(data["findings"].Any(f => f.Value<string>("code") == "unresolved_argument"));
            Assert.AreEqual("Bonjour", Get(Entry(frTable, 101), "Value"));
            Assert.IsTrue((bool)Get(Entry(enTable, 103), "IsSmart"));
        }

        [Test]
        public void NullStringEntryReportsMissingTranslationWithoutLosingOtherLocale()
        {
            object entry = Add(enTable, 101, null);
            Assert.IsNull(Get(entry, "Value"), "The package accepts an actual null localized value.");
            JObject data = Inspect(enTable, frTable);
            Assert.IsTrue(
                data["findings"]
                    .Any(f =>
                        f.Value<string>("code") == "missing_translation" && f.Value<string>("key_id") == "101" && f.Value<string>("path") == PathOf(enTable)
                    )
            );
            Assert.AreEqual(JTokenType.Null, data["tables"][0]["keys"].Single(k => k.Value<string>("key_id") == "101")["value"].Type);
            Assert.IsNull(Get(Entry(enTable, 101), "Value"));
            Assert.AreEqual("Bonjour", Get(Entry(frTable, 101), "Value"));
        }

        [Test]
        public void EmptyTranslationsRoundTripSmartFlagsAndDifferFromAbsentEntries()
        {
            var request = new JObject
            {
                ["table_path"] = PathOf(frTable),
                ["key_id"] = "101",
                ["value"] = "",
                ["is_smart"] = true,
            };
            foreach (bool? flag in new bool?[] { true, null, false })
            {
                request["expected_revision"] = Revision(frTable);
                if (flag.HasValue)
                    request["is_smart"] = flag.Value;
                else
                    request.Remove("is_smart");
                JObject result = Send("set_string_entry", request);
                Assert.IsTrue(result.Value<bool>("success"), result.ToString());
                foreach (var data in new[] { Inspect(frTable), Page(frTable, 3)["data"] })
                {
                    var keys = data["tables"][0]["keys"];
                    var empty = keys.Single(k => (string)k["key_id"] == "101");
                    var absent = keys.Single(k => (string)k["key_id"] == "102");
                    Assert.IsTrue((bool)empty["exists"]);
                    Assert.AreEqual("", (string)empty["value"]);
                    Assert.AreEqual(flag ?? true, (bool)empty["is_smart"]);
                    Assert.IsFalse((bool)absent["exists"]);
                    Assert.IsNull(absent["is_smart"]);
                    Assert.IsTrue(data["findings"].Any(f => (string)f["key_id"] == "101" && (string)f["code"] == "empty_translation"));
                    Assert.IsTrue(data["findings"].Any(f => (string)f["key_id"] == "102" && (string)f["code"] == "missing_translation"));
                }
            }
        }

        [Test]
        public void StringEntryRefusesWhileAnotherObjectInTheFileIsDirty()
        {
            var sibling = AddSavedSibling(frTable);
            sibling.name = "Pending sibling";
            EditorUtility.SetDirty(sibling);
            byte[] before = System.IO.File.ReadAllBytes(PathOf(frTable));
            var request = new JObject
            {
                ["table_path"] = PathOf(frTable),
                ["key_id"] = "101",
                ["value"] = "Bonjour",
                ["expected_revision"] = Revision(frTable),
            };

            JObject refused = Send("set_string_entry", request);

            Assert.IsFalse(refused.Value<bool>("success"), refused.ToString());
            StringAssert.Contains("dirty_asset", refused.ToString());
            CollectionAssert.AreEqual(before, System.IO.File.ReadAllBytes(PathOf(frTable)));
            Assert.IsTrue(EditorUtility.IsDirty(sibling));

            AssetDatabase.SaveAssetIfDirty(sibling);
            request["expected_revision"] = Revision(frTable);
            JObject applied = Send("set_string_entry", request);
            Assert.IsTrue(applied.Value<bool>("success"), applied.ToString());
            Assert.AreEqual("Pending sibling", sibling.name);
        }

        [Test]
        public void FallbackCorrectionRefusesWhileAnotherObjectInTheFileIsDirty()
        {
            var sibling = AddSavedSibling(fr);
            sibling.name = "Pending sibling";
            EditorUtility.SetDirty(sibling);
            byte[] before = System.IO.File.ReadAllBytes(PathOf(fr));
            string Revision()
            {
                JObject locales = Send("list_locales", new JObject { ["paths"] = new JArray(PathOf(fr)) });
                return locales["data"]["locales"][0].Value<string>("revision");
            }
            var request = new JObject
            {
                ["locale_path"] = PathOf(fr),
                ["fallback_locale_paths"] = new JArray(PathOf(en)),
                ["expected_revision"] = Revision(),
            };

            JObject refused = Send("set_fallbacks", request);

            Assert.IsFalse(refused.Value<bool>("success"), refused.ToString());
            StringAssert.Contains("dirty_asset", refused.ToString());
            CollectionAssert.AreEqual(before, System.IO.File.ReadAllBytes(PathOf(fr)));
            Assert.IsTrue(EditorUtility.IsDirty(sibling));

            AssetDatabase.SaveAssetIfDirty(sibling);
            request["expected_revision"] = Revision();
            JObject applied = Send("set_fallbacks", request);
            Assert.IsTrue(applied.Value<bool>("success"), applied.ToString());
            Assert.AreEqual("Pending sibling", sibling.name);
        }

        [Test]
        public void DuplicateSharedKeyNamesAreDiagnosed()
        {
            Call(shared, "AddKey", new[] { typeof(string), typeof(long) }, "Greeting", 104L);
            Assert.IsTrue(Inspect(enTable)["findings"].Any(f => f.Value<string>("code") == "duplicate_key_name"));
        }

        [Test]
        public void MissingAssetReferenceIsDiagnosedAndValidReferencePreserved()
        {
            Assert.IsTrue(Inspect(assetTable)["findings"].Any(f => f.Value<string>("code") == "missing_asset_reference"));
            Assert.AreEqual(AssetDatabase.AssetPathToGUID(PathOf(icon)), Get(Entry(assetTable, 202), "Guid"));
        }

        [Test]
        public void MissingTranslationCorrectionPersistsWithoutChangingGuidsSharedIdsOrOtherLocale()
        {
            string tableGuid = AssetDatabase.AssetPathToGUID(PathOf(frTable));
            string sharedGuid = AssetDatabase.AssetPathToGUID(PathOf(shared));
            JObject result = Send(
                "set_string_entry",
                new JObject
                {
                    ["table_path"] = PathOf(frTable),
                    ["key_id"] = "102",
                    ["value"] = "Conserve",
                    ["expected_revision"] = Revision(frTable),
                }
            );
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            string path = PathOf(frTable);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            frTable = AssetDatabase.LoadMainAssetAtPath(path);
            Assert.AreEqual("Conserve", Get(Entry(frTable, 102), "Value"));
            Assert.AreEqual("Bonjour", Get(Entry(frTable, 101), "Value"));
            Assert.AreEqual("Retained", Get(Entry(enTable, 102), "Value"));
            Assert.AreEqual(tableGuid, AssetDatabase.AssetPathToGUID(path));
            Assert.AreEqual(sharedGuid, AssetDatabase.AssetPathToGUID(PathOf((Object)Get(frTable, "SharedData"))));
            Assert.AreEqual(102L, Get(Call(shared, "GetEntry", new[] { typeof(long) }, 102L), "Id"));
        }

        [Test]
        public void StaleRevisionRefusesBeforeMutation()
        {
            string revision = Revision(frTable);
            Set(Entry(frTable, 101), "Value", "External writer");
            JObject result = Send(
                "set_string_entry",
                new JObject
                {
                    ["table_path"] = PathOf(frTable),
                    ["key_id"] = "101",
                    ["value"] = "Overwrite",
                    ["expected_revision"] = revision,
                }
            );
            Assert.IsFalse(result.Value<bool>("success"));
            StringAssert.Contains("stale_revision", result.ToString());
            Assert.AreEqual("External writer", Get(Entry(frTable, 101), "Value"));
        }

        [Test]
        public void SmartFlagIsPreservedWhenOmitted()
        {
            JObject result = Send(
                "set_string_entry",
                new JObject
                {
                    ["table_path"] = PathOf(enTable),
                    ["key_id"] = "103",
                    ["value"] = "Hello {player}",
                    ["expected_revision"] = Revision(enTable),
                }
            );
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.IsTrue((bool)Get(Entry(enTable, 103), "IsSmart"));
        }

        [Test]
        public void FallbackCorrectionPersistsAndCycleIsRefused()
        {
            JObject locales = Send("list_locales", new JObject { ["paths"] = new JArray(PathOf(en), PathOf(fr)) });
            Assert.IsTrue(locales.Value<bool>("success"), locales.ToString());
            string revision = locales["data"]["locales"].Single(l => l.Value<string>("path") == PathOf(fr)).Value<string>("revision");
            JObject result = Send(
                "set_fallbacks",
                new JObject
                {
                    ["locale_path"] = PathOf(fr),
                    ["fallback_locale_paths"] = new JArray(PathOf(en)),
                    ["expected_revision"] = revision,
                }
            );
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            AssetDatabase.ImportAsset(PathOf(fr), ImportAssetOptions.ForceUpdate);
            Assert.IsTrue((bool)result["data"]["verification"]["complete"], result.ToString());
            Assert.AreEqual(PathOf(en), (string)result["data"]["verification"]["observed_values"]["fallback_locale_paths"][0]);
            var entries = (IEnumerable)Get(Get(fr, "Metadata"), "MetadataEntries");
            Assert.AreSame(en, Get(entries.Cast<object>().Single(), "Locale"));
            locales = Send("list_locales", new JObject { ["paths"] = new JArray(PathOf(en)) });
            revision = locales["data"]["locales"][0].Value<string>("revision");
            result = Send(
                "set_fallbacks",
                new JObject
                {
                    ["locale_path"] = PathOf(en),
                    ["fallback_locale_paths"] = new JArray(PathOf(fr)),
                    ["expected_revision"] = revision,
                }
            );
            Assert.IsFalse(result.Value<bool>("success"));
            StringAssert.Contains("fallback_cycle", result.ToString());
        }

        private JObject AssetRequest(out Object group)
        {
            if (!(bool)Send("capabilities")["data"]["asset_entry_authoring_supported"])
                Assert.Ignore("This package version has no supported localized asset authoring API.");
            Type bundled = addressableSettings.GetType().Assembly.GetType("UnityEditor.AddressableAssets.Settings.GroupSchemas.BundledAssetGroupSchema", true);
            group = (Object)
                addressableSettings
                    .GetType()
                    .GetMethod("CreateGroup")
                    .Invoke(addressableSettings, new object[] { "Localized icons", false, false, false, null, new[] { bundled } });
            foreach (Object schema in (IEnumerable)Get(group, "Schemas"))
                AssetDatabase.SaveAssetIfDirty(schema);
            AssetDatabase.SaveAssetIfDirty(group);
            AssetDatabase.SaveAssetIfDirty(addressableSettings);
            return new JObject
            {
                ["table_path"] = PathOf(assetTable),
                ["key_id"] = "201",
                ["asset_path"] = PathOf(icon),
                ["settings_path"] = PathOf(addressableSettings),
                ["group_guid"] = (string)Get(group, "Guid"),
            };
        }

        private JObject AssetPreview(JObject request)
        {
            var preview = Send("preview_asset_entry", (JObject)request.DeepClone());
            Assert.IsTrue((bool)preview["success"], preview.ToString());
            return (JObject)preview["data"];
        }

        [Test]
        public void AssetPreviewAndApplyPreserveOtherLocalesLabelsAndSubassetIdentity()
        {
            var request = AssetRequest(out var group);
            var sub = new Texture2D(1, 1) { name = "Small icon" };
            AssetDatabase.AddObjectToAsset(sub, icon);
            AssetDatabase.SaveAssetIfDirty(icon);
            AssetDatabase.ImportAsset(PathOf(icon), ImportAssetOptions.ForceSynchronousImport);
            var small = AssetDatabase.LoadAllAssetRepresentationsAtPath(PathOf(icon)).Single(o => o.name == "Small icon");
            Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(small, out string guid, out long localId));

            Object sibling = Create("Tables.AssetTable", "AssetFrench");
            Set(sibling, "SharedData", Get(assetTable, "SharedData"));
            Set(sibling, "LocaleIdentifier", Get(fr, "Identifier"));
            Add(sibling, 201, guid);
            EditorUtility.SetDirty(sibling);
            AssetDatabase.SaveAssetIfDirty(sibling);
            byte[] siblingBefore = System.IO.File.ReadAllBytes(PathOf(sibling));
            var entry = Call(
                addressableSettings,
                "CreateOrMoveEntry",
                new[] { typeof(string), group.GetType(), typeof(bool), typeof(bool) },
                guid,
                group,
                false,
                false
            );
            Call(entry, "SetLabel", new[] { typeof(string), typeof(bool), typeof(bool), typeof(bool) }, "Keep", true, true, false);
            AssetDatabase.SaveAssetIfDirty(addressableSettings);
            AssetDatabase.SaveAssetIfDirty(group);
            var preview = AssetPreview(request);
            Assert.AreEqual("en", (string)preview["plan"]["locale"]);
            Assert.AreEqual("Broken", (string)preview["plan"]["key"]);
            Assert.AreEqual(guid, (string)preview["plan"]["value"]);
            Assert.IsTrue((bool)preview["plan"]["add_locale_label"]);
            Assert.IsFalse((bool)preview["plan"]["create_registration"]);
            var original = (string)Get(Entry(assetTable, 201), "Address");
            Assert.AreNotEqual(guid, original);
            request["subasset_local_id"] = localId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            request["expected_revision"] = preview["revision"];
            var stale = Send("set_asset_entry", request);
            Assert.IsFalse((bool)stale["success"]);
            StringAssert.Contains("stale_revision", stale.ToString());
            Assert.AreEqual(original, (string)Get(Entry(assetTable, 201), "Address"));

            request.Remove("expected_revision");
            preview = AssetPreview(request);
            string address = guid + "[Small icon]";
            Assert.AreEqual(address, (string)preview["plan"]["value"]);
            Assert.AreEqual(request["subasset_local_id"], preview["plan"]["local_id"]);
            request["expected_revision"] = preview["revision"];
            var applied = Send("set_asset_entry", request);
            Assert.IsTrue((bool)applied["success"], applied.ToString());
            string path = PathOf(assetTable);
            foreach (string modified in new[] { PathOf(group), PathOf((Object)Get(assetTable, "SharedData")), path })
                AssetDatabase.ImportAsset(modified, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
            assetTable = AssetDatabase.LoadMainAssetAtPath(path);
            Assert.AreEqual(address, (string)Get(Entry(assetTable, 201), "Address"));
            Assert.AreEqual(guid, (string)Get(Entry(assetTable, 202), "Guid"));
            CollectionAssert.AreEqual(siblingBefore, System.IO.File.ReadAllBytes(PathOf(sibling)));
            request.Remove("expected_revision");
            var observed = AssetPreview(request);
            Assert.IsFalse((bool)observed["plan"]["add_locale_label"]);
            Assert.IsFalse((bool)observed["plan"]["add_locale_type_metadata"]);
            CollectionAssert.AreEquivalent(new[] { "Keep", "Locale-en" }, observed["plan"]["existing_labels"].Values<string>());
        }

        [Test]
        public void DerivedFolderAddressCollisionRefusesLocalizedRegistrationBeforeWriting()
        {
            var request = AssetRequest(out var group);
            string revision = (string)AssetPreview(request)["revision"];
            string sourceGuid = AssetDatabase.CreateFolder(folder, "Source");
            AssetDatabase.CreateAsset(new Texture2D(1, 1), folder + "/Source/Icon.asset");
            object sourceEntry = Call(
                addressableSettings,
                "CreateOrMoveEntry",
                new[] { typeof(string), group.GetType(), typeof(bool), typeof(bool) },
                sourceGuid,
                group,
                false,
                false
            );
            Call(sourceEntry, "SetAddress", new[] { typeof(string), typeof(bool) }, folder, false);
            AssetDatabase.SaveAssetIfDirty(group);
            AssetDatabase.SaveAssetIfDirty(addressableSettings);
            var affected = new[] { assetTable, (Object)Get(assetTable, "SharedData"), group, addressableSettings, icon };
            var before = affected.Select(o => System.IO.File.ReadAllBytes(PathOf(o))).ToArray();

            foreach (string action in new[] { "preview_asset_entry", "set_asset_entry" })
            {
                if (action == "set_asset_entry")
                    request["expected_revision"] = revision;
                var result = Send(action, request);
                Assert.IsFalse((bool)result["success"], result.ToString());
                Assert.AreEqual("duplicate_address", (string)result["code"], result.ToString());
                for (int i = 0; i < affected.Length; i++)
                {
                    Assert.IsFalse(EditorUtility.IsDirty(affected[i]), PathOf(affected[i]));
                    CollectionAssert.AreEqual(before[i], System.IO.File.ReadAllBytes(PathOf(affected[i])));
                }
                Assert.AreEqual("11111111111111111111111111111111", Get(Entry(assetTable, 201), "Guid"));
                Assert.IsNull(
                    Call(addressableSettings, "FindAssetEntry", new[] { typeof(string), typeof(bool) }, AssetDatabase.AssetPathToGUID(PathOf(icon)), false)
                );
                Assert.AreEqual(folder, (string)Get(sourceEntry, "address"));
            }
        }

        [Test]
        public void UnsavedMatchingAssetEntryIsNotReportedAsPersisted()
        {
            var request = AssetRequest(out _);
            var second = new Texture2D(2, 2);
            AssetDatabase.CreateAsset(second, folder + "/Second.asset");
            foreach (Object target in new Object[] { second, icon })
            {
                request["asset_path"] = PathOf(target);
                request["expected_revision"] = AssetPreview(request)["revision"];
                var applied = Send("set_asset_entry", request);
                Assert.IsTrue((bool)applied["success"], applied.ToString());
                request.Remove("expected_revision");
            }

            string tablePath = PathOf(assetTable);
            Assert.AreEqual(AssetDatabase.AssetPathToGUID(PathOf(icon)), (string)Get(Entry(assetTable, 201), "Address"));
            byte[] saved = System.IO.File.ReadAllBytes(tablePath);
            request["asset_path"] = PathOf(second);
            var preview = AssetPreview(request);
            Assert.IsFalse((bool)preview["plan"]["create_registration"]);
            Assert.IsFalse((bool)preview["plan"]["add_locale_label"]);
            Assert.IsFalse((bool)preview["plan"]["add_locale_type_metadata"]);
            string pending = AssetDatabase.AssetPathToGUID(PathOf(second));
            Set(Entry(assetTable, 201), "Address", pending);
            EditorUtility.SetDirty(assetTable);
            foreach (string action in new[] { "preview_asset_entry", "set_asset_entry" })
            {
                if (action == "set_asset_entry")
                    request["expected_revision"] = preview["revision"];
                var result = Send(action, request);
                Assert.IsFalse((bool)result["success"], result.ToString());
                StringAssert.Contains("dirty_asset", result.ToString());
                Assert.IsTrue(EditorUtility.IsDirty(assetTable));
                Assert.AreEqual(pending, (string)Get(Entry(assetTable, 201), "Address"));
                CollectionAssert.AreEqual(saved, System.IO.File.ReadAllBytes(tablePath));
            }
        }

        [Test]
        public void AssetEditsProtectPendingSiblingsOnlyInFilesSelectedForSaving()
        {
            var request = AssetRequest(out var group);
            Call(addressableSettings, "AddLabel", new[] { typeof(string), typeof(bool) }, "Locale-en", false);
            AssetDatabase.SaveAssetIfDirty(addressableSettings);
            var changedFileSibling = AddSavedSibling(group);
            var unchangedFileSibling = AddSavedSibling(addressableSettings);
            var preview = AssetPreview(request);
            Assert.IsFalse((bool)preview["plan"]["define_locale_label"]);
            byte[] groupBefore = System.IO.File.ReadAllBytes(PathOf(group));
            byte[] settingsBefore = System.IO.File.ReadAllBytes(PathOf(addressableSettings));
            changedFileSibling.name = "Pending group sibling";
            EditorUtility.SetDirty(changedFileSibling);
            unchangedFileSibling.name = "Pending settings sibling";
            EditorUtility.SetDirty(unchangedFileSibling);
            foreach (string action in new[] { "preview_asset_entry", "set_asset_entry" })
            {
                if (action == "set_asset_entry")
                    request["expected_revision"] = preview["revision"];
                var result = Send(action, request);
                Assert.IsFalse((bool)result["success"], result.ToString());
                StringAssert.Contains("dirty_asset", result.ToString());
                Assert.IsTrue(EditorUtility.IsDirty(changedFileSibling));
                CollectionAssert.AreEqual(groupBefore, System.IO.File.ReadAllBytes(PathOf(group)));
                Assert.AreEqual("11111111111111111111111111111111", Get(Entry(assetTable, 201), "Guid"));
            }

            AssetDatabase.SaveAssetIfDirty(changedFileSibling);
            request.Remove("expected_revision");
            request["expected_revision"] = AssetPreview(request)["revision"];
            var applied = Send("set_asset_entry", request);
            Assert.IsTrue((bool)applied["success"], applied.ToString());
            Assert.AreEqual("Pending settings sibling", unchangedFileSibling.name);
            Assert.IsTrue(EditorUtility.IsDirty(unchangedFileSibling));
            CollectionAssert.AreEqual(settingsBefore, System.IO.File.ReadAllBytes(PathOf(addressableSettings)));
        }

        private static Object AddSavedSibling(Object owner)
        {
            var sibling = new Texture2D(1, 1) { name = "Stored sibling" };
            AssetDatabase.AddObjectToAsset(sibling, owner);
            EditorUtility.SetDirty(sibling);
            AssetDatabase.SaveAssetIfDirty(sibling);
            return sibling;
        }

        [Test]
        public void AssetRecoverySkipsAFileWithNewPendingSiblingEdits()
        {
            var request = AssetRequest(out _);
            var sibling = AddSavedSibling(assetTable);
            byte[] tableBefore = System.IO.File.ReadAllBytes(PathOf(assetTable));
            request["expected_revision"] = AssetPreview(request)["revision"];
            void FailWithPendingSibling(Object asset)
            {
                AssetDatabase.SaveAssetIfDirty(asset);
                sibling.name = "Still pending";
                EditorUtility.SetDirty(sibling);
                throw new System.IO.IOException("Simulated failure with new sibling changes.");
            }
            var edit = typeof(MCPForUnity.Editor.Tools.Localization.ManageLocalization).GetMethod(
                "EditAssetEntry",
                BindingFlags.Static | BindingFlags.NonPublic
            );
            var result = JObject.FromObject(edit.Invoke(null, new object[] { request, false, (Action<Object>)FailWithPendingSibling }));
            Assert.IsFalse((bool)result["success"]);
            Assert.IsFalse((bool)result["data"]["restored"]);
            StringAssert.Contains(PathOf(assetTable), (string)result["data"]["recovery_error"]);
            Assert.AreEqual("Still pending", sibling.name);
            Assert.IsTrue(EditorUtility.IsDirty(sibling));
            CollectionAssert.AreEqual(tableBefore, System.IO.File.ReadAllBytes(PathOf(assetTable)));
        }

        [Test]
        public void PartialAssetSaveRecoversRegistrationMetadataAndTableThenAllowsRetry()
        {
            var request = AssetRequest(out var group);
            var preview = AssetPreview(request);
            Assert.IsTrue((bool)preview["plan"]["create_registration"]);
            request["expected_revision"] = preview["revision"];
            int saves = 0;
            void FailSecondSave(Object target)
            {
                AssetDatabase.SaveAssetIfDirty(target);
                if (++saves == 2)
                    throw new System.IO.IOException("Simulated failure after two saves.");
            }
            var edit = typeof(MCPForUnity.Editor.Tools.Localization.ManageLocalization).GetMethod(
                "EditAssetEntry",
                BindingFlags.Static | BindingFlags.NonPublic
            );
            var failed = JObject.FromObject(edit.Invoke(null, new object[] { request, false, (Action<Object>)FailSecondSave }));
            Assert.AreEqual(2, saves);
            Assert.IsFalse((bool)failed["success"]);
            Assert.IsTrue((bool)failed["data"]["restored"], failed.ToString());
            request.Remove("expected_revision");
            var recovered = AssetPreview(request);
            Assert.IsTrue(JToken.DeepEquals(preview, recovered), recovered.ToString());
            request["expected_revision"] = recovered["revision"];
            var result = Send("set_asset_entry", request);
            Assert.IsTrue((bool)result["success"], result.ToString());
            Assert.AreEqual(AssetDatabase.AssetPathToGUID(PathOf(icon)), Get(Entry(assetTable, 201), "Guid"));
        }
    }
}

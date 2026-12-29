using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Tools.Addressables
{
    internal sealed class AddressablesException : Exception
    {
        internal readonly string Code;

        internal AddressablesException(string code, string message)
            : base(message) => Code = code;
    }

#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal static class AddressablesCompatibility
    {
        private static Type checkedSettings;
        private static Func<object, object> readLabels;

        internal static void RequireSnapshot(Type settings, string action)
        {
            if (settings == checkedSettings && settings != null)
                return;
            const string ns = "UnityEditor.AddressableAssets.Settings.";
            Type Native(string name) =>
                settings.Assembly.GetType(ns + name) ?? throw new AddressablesException("addressables_api_unsupported", action + " requires " + name + ".");
            Type group = Native("AddressableAssetGroup"),
                entry = Native("AddressableAssetEntry"),
                schema = Native("AddressableAssetGroupSchema");
            Type profiles = Native("AddressableAssetProfileSettings"),
                profile = Native("AddressableAssetProfileSettings+BuildProfile"),
                variable = Native("AddressableAssetProfileSettings+ProfileIdData"),
                value = Native("AddressableAssetProfileSettings+BuildProfile+ProfileEntry");
            void Stored(Type owner, string name, Type expected) => RequireField(owner, action, name, expected, true);
            void Property(Type owner, string name, Type expected) => RequireProperty(owner, action, name, expected);
            Stored(settings, "m_ActiveProfileId", typeof(string));
            Stored(settings, "m_ProfileSettings", profiles);
            Property(settings, "groups", typeof(IEnumerable<>).MakeGenericType(group));
            Stored(group, "m_GUID", typeof(string));
            Stored(group, "m_GroupName", typeof(string));
            Stored(group, "m_Settings", settings);
            Property(group, "Schemas", typeof(IEnumerable<>).MakeGenericType(schema));
            Property(group, "ReadOnly", typeof(bool));
            Property(group, "entries", typeof(IEnumerable<>).MakeGenericType(entry));
            Property(entry, "parentGroup", group);
            Property(entry, "guid", typeof(string));
            Property(entry, "address", typeof(string));
            Property(entry, "ReadOnly", typeof(bool));
            Property(entry, "labels", typeof(IEnumerable<string>));
            Stored(profiles, "m_ProfileVersion", typeof(int));
            Stored(profiles, "m_Profiles", typeof(List<>).MakeGenericType(profile));
            Stored(profiles, "m_ProfileEntryNames", typeof(List<>).MakeGenericType(variable));
            Stored(profile, "m_Id", typeof(string));
            Stored(profile, "m_ProfileName", typeof(string));
            Stored(profile, "m_InheritedParent", typeof(string));
            Stored(profile, "m_Values", typeof(List<>).MakeGenericType(value));
            Stored(variable, "m_Id", typeof(string));
            Stored(variable, "m_Name", typeof(string));
            Stored(value, "m_Id", typeof(string));
            Stored(value, "m_Value", typeof(string));
            readLabels = LabelReader(settings, action);
            checkedSettings = settings;
        }

        internal static void RequireProperty(Type owner, string action, string name, Type expected)
        {
            PropertyInfo property = owner.GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
            if (
                expected == null
                || property == null
                || !expected.IsAssignableFrom(property.PropertyType)
                || property.GetGetMethod() == null
                || property.GetIndexParameters().Length != 0
            )
                throw new AddressablesException("addressables_api_unsupported", action + " requires the native property: " + name + ".");
        }

        internal static MethodInfo RequireMethod(object target, string action, string name, Type result, params Type[] parameters)
        {
            Type owner = target as Type ?? target?.GetType();
            MethodInfo[] methods = owner
                ?.GetMethods(BindingFlags.Instance | BindingFlags.Public)
                .Where(m =>
                    m.Name == name
                    && !m.ContainsGenericParameters
                    && m.ReturnType == result
                    && m.GetParameters().Select(p => p.ParameterType).SequenceEqual(parameters)
                )
                .ToArray();
            if (methods == null || methods.Length != 1)
                throw new AddressablesException(
                    "addressables_api_unsupported",
                    action + " requires the native public API signature: " + name + ". No edit was started."
                );
            return methods[0];
        }

        private static Func<object, object> LabelReader(Type settings, string action)
        {
            if (settings.GetMethods(BindingFlags.Instance | BindingFlags.Public).Any(m => m.Name == "GetLabels"))
            {
                var getter = RequireMethod(settings, action, "GetLabels", typeof(List<string>));
                return owner => getter.Invoke(owner, null);
            }
            Type table = settings.Assembly.GetType("UnityEditor.AddressableAssets.Settings.LabelTable");
            var stored = RequireField(settings, action, "m_LabelTable", table, true);
            var names = RequireField(table, action, "m_LabelNames", typeof(List<string>), true);
            return owner =>
                names.GetValue(
                    stored.GetValue(owner) ?? throw new AddressablesException("addressables_settings_invalid", "Stored Addressables labels are missing.")
                );
        }

        internal static object Labels(object settings, string action)
        {
            var reader = settings.GetType() == checkedSettings ? readLabels : LabelReader(settings.GetType(), action);
            return reader(settings);
        }

        internal static FieldInfo RequireField(Type type, string action, string name, Type expected, bool nonPublic = false)
        {
            FieldInfo field = type?.GetField(name, BindingFlags.Instance | BindingFlags.Public | (nonPublic ? BindingFlags.NonPublic : 0));
            if (field == null || field.FieldType != expected)
                throw new AddressablesException("addressables_api_unsupported", action + " requires the native stored field: " + name + ".");
            return field;
        }
    }

    internal sealed class AddressablesState
    {
        internal const int ExplicitEntryLimit = 65536;
        internal const int GroupLimit = 1024;
        internal const int GroupFileLimit = 64 * 1024 * 1024;

        // A single bounded address and locale label can expand under YAML/JSON escaping.
        internal const int GroupWriteLimit = GroupFileLimit - 16 * 1024;
        private const int CharacterLimit = 16 * 1024 * 1024;
        private const int SnapshotByteLimit = 64 * 1024 * 1024;
        private const int EntryLabelLimit = 64;
        private const int SettingsLabelLimit = 256;
        private long snapshotBytes;

        private static int EncodedSize(string value) => Encoding.UTF8.GetByteCount(JsonConvert.ToString(value));

        private void RequireGrowth(int text, long bytes)
        {
            if (characters + text > CharacterLimit || snapshotBytes + bytes > SnapshotByteLimit)
                Fail("addressables_budget_exceeded", "The proposed edit would exceed the settings snapshot budget.");
        }

        internal void RequireMove(string from, string to, int sourceCount, int destinationCount)
        {
            // Moving a GUID changes punctuation when a group becomes empty or ceases to be empty.
            int separators = (destinationCount > 0 ? 1 : 0) - (sourceCount > 1 ? 1 : 0);
            RequireGrowth(0, EncodedSize(to) - EncodedSize(from) + separators);
        }

        internal void RequireReplacement(string current, string proposed) =>
            RequireGrowth(proposed.Length - current.Length, EncodedSize(proposed) - EncodedSize(current));

        internal void RequireRegistrationCapacity(string guid, string path, string address = null, string label = null)
        {
            bool adding = guid == null || !Entries.ContainsKey(guid);
            int text = 0;
            int bytes = 0;
            if (adding)
            {
                if (Entries.Count >= ExplicitEntryLimit)
                    Fail("addressables_budget_exceeded", $"Registration would exceed {ExplicitEntryLimit} explicit entries.");
                address ??= path;
                if (path.Length > 512 || address.Length > 512)
                    Fail("addressables_budget_exceeded", "The new path or address exceeds the snapshot field limit.");
                // The provider first assigns the path, even when a later rename is requested.
                text = 32 + path.Length + Math.Max(path.Length, address.Length);
                // Reserve the fixed row fields, dependency hash, and group membership GUID.
                bytes = 512 + EncodedSize(path) + Math.Max(EncodedSize(path), EncodedSize(address));
            }
            if (label != null)
            {
                var labels = adding ? null : (JArray)Document["entries"].Single(e => (string)e["guid"] == guid)["labels"];
                foreach (JArray set in new[] { labels, (JArray)Document["labels"] })
                {
                    if (set != null && set.Values<string>().Contains(label))
                        continue;
                    int limit = ReferenceEquals(set, labels) ? EntryLabelLimit : SettingsLabelLimit;
                    if (label.Length > 128 || (set?.Count ?? 0) >= limit)
                        Fail("addressables_budget_exceeded", "The proposed label would exceed the settings or entry label budget.");
                    text += label.Length;
                    bytes += EncodedSize(label) + 1;
                }
            }
            RequireGrowth(text, bytes);
        }

        internal UnityEngine.Object Settings;
        internal object ProfilesObject;
        internal string Version;
        internal string Revision;
        internal JObject Document;
        internal readonly Dictionary<string, object> Entries = new Dictionary<string, object>(StringComparer.Ordinal);
        internal readonly Dictionary<string, object> Groups = new Dictionary<string, object>(StringComparer.Ordinal);
        private readonly HashSet<string> playerDataGroups = new HashSet<string>(StringComparer.Ordinal);
        private int characters;
        internal int ProfileTokenWork;
        internal JObject PreflightCoverage;
        internal JObject KeyCoverage;

        internal bool IsPlayerDataGroup(string groupGuid) => playerDataGroups.Contains(groupGuid);

        internal static void Fail(string code, string message) => throw new AddressablesException(code, message);

        internal static object Get(object value, string name)
        {
            if (value == null)
                return null;
            var type = value.GetType();
            var property = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
            if (property != null)
                return property.GetValue(value);
            var field = type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (field != null)
                return field.GetValue(value);
            throw new AddressablesException("addressables_api_unsupported", "The declared package adapter lacks a required field: " + name);
        }

        internal static string Text(JToken token, string name, int max = 512, bool empty = false)
        {
            if (token?.Type != JTokenType.String || token.Value<string>().Length > max || (!empty && string.IsNullOrWhiteSpace(token.Value<string>())))
                throw new AddressablesException("invalid_addressables_request", name + " must be a bounded string.");
            return token.Value<string>();
        }

        internal static int Integer(JToken value, int fallback, int max)
        {
            if (value == null)
                return fallback;
            if (
                value.Type != JTokenType.Integer
                || !int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
                || parsed < 1
                || parsed > max
            )
                throw new AddressablesException("invalid_addressables_request", "Invalid strict page bound.");
            return parsed;
        }

        internal static List<object> List(object value, int max)
        {
            if (!(value is IEnumerable sequence))
                throw new AddressablesException("addressables_api_unsupported", "Expected a native collection.");
            var result = new List<object>();
            foreach (object item in sequence)
            {
                if (result.Count >= max)
                    Fail("addressables_budget_exceeded", "Native collection exceeds its bounded scan.");
                result.Add(item);
            }
            return result;
        }

        private string String(object value, int max = 2048)
        {
            string result = value?.ToString() ?? "";
            if (result.Length > max || (characters += result.Length) > CharacterLimit)
                Fail("addressables_budget_exceeded", "Settings text exceeds the snapshot budget.");
            return result;
        }

        internal static JObject Identity(UnityEngine.Object value)
        {
            if (value == null)
                return new JObject
                {
                    ["guid"] = "",
                    ["local_id"] = "",
                    ["instance_id"] = 0,
                };
            AssetDatabase.TryGetGUIDAndLocalFileIdentifier(value, out string guid, out long id);
            return new JObject
            {
                ["guid"] = guid ?? "",
                ["local_id"] = id.ToString(CultureInfo.InvariantCulture),
                ["instance_id"] = value.GetInstanceIDCompat(),
            };
        }

        internal static string Path(JToken token)
        {
            string path = Text(token, "settings_path");
            if (
                !path.StartsWith("Assets/", StringComparison.Ordinal)
                || path.Contains("\\")
                || path.Split('/').Any(p => p == "" || p == "." || p == "..")
                || !path.EndsWith(".asset", StringComparison.OrdinalIgnoreCase)
            )
                Fail("invalid_addressables_request", "An explicit contained existing project settings asset is required.");
            return path;
        }

        internal static void Validate(JObject request, string action)
        {
            var allowed = new List<string> { "action", "page_number", "page_size", "expected_revision" };
            if (request.Property("include_preflight") != null)
            {
                if (
                    request["include_preflight"].Type != JTokenType.Boolean
                    || (action != "set_address" && action != "move_entry" && action != "set_profile_value" && action != "register_existing")
                )
                    Fail("invalid_addressables_request", "include_preflight is a boolean for metadata edits only.");
                allowed.Add("include_preflight");
            }
            Integer(request["page_number"], 1, 1000000);
            Integer(request["page_size"], 50, 100);
            if (request.Property("expected_revision") != null)
            {
                string revision = Text(request["expected_revision"], "expected_revision", 80);
                string prefix = action == "analyze_layout" ? "addr-layout1:" : "addr1:";
                if (!System.Text.RegularExpressions.Regex.IsMatch(revision, @"\A" + prefix + @"[0-9a-f]{64}\z"))
                    Fail("invalid_addressables_request", "Expected revision has an invalid format or scope.");
            }
            switch (action)
            {
                case "read_snapshot":
                    allowed.Add("snapshot_offset");
                    goto case "close_snapshot";
                case "close_snapshot":
                    allowed.AddRange(new[] { "settings_path", "snapshot_id", "snapshot_owner" });
                    break;
                case "open_snapshot":
                    allowed.Add("snapshot_owner");
                    goto case "inspect";
                case "inspect":
                    allowed.AddRange(new[] { "settings_path", "section" });
                    string section = request.Property("section") == null ? "entries" : Text(request["section"], "section", 8);
                    if (section != "entries" && section != "groups" && section != "profiles")
                        Fail("invalid_addressables_request", "section must be groups, entries or profiles.");
                    if (section == "entries")
                        allowed.Add("group_guid");
                    break;
                case "preflight":
                    allowed.Add("settings_path");
                    break;
                case "set_address":
                    allowed.AddRange(new[] { "settings_path", "entry_guid", "address" });
                    break;
                case "preview_registration":
                case "register_existing":
                    allowed.AddRange(new[] { "settings_path", "asset_path", "entry_guid", "group_guid", "address" });
                    break;
                case "move_entry":
                    allowed.AddRange(new[] { "settings_path", "entry_guid", "group_guid" });
                    break;
                case "set_profile_value":
                    allowed.AddRange(new[] { "settings_path", "profile_id", "variable_name", "value" });
                    break;
                case "analyze_layout":
                    allowed.Add("layout_path");
                    break;
                default:
                    Fail("invalid_addressables_action", "Unknown action; no content build action exists.");
                    break;
            }
            if (request.Properties().Any(p => !allowed.Contains(p.Name)))
                Fail("invalid_addressables_request", "A supplied field does not apply to this action.");
        }

        internal static void RequirePackage(out Type type, out string version)
        {
            type = Type.GetType("UnityEditor.AddressableAssets.Settings.AddressableAssetSettings, Unity.Addressables.Editor");
            if (type == null)
                throw new AddressablesException("addressables_unavailable", "Addressables package is not installed.");
            var provider = UnityEditor.PackageManager.PackageInfo.FindForAssembly(type.Assembly);
            if (provider?.name != "com.unity.addressables" || !typeof(ScriptableObject).IsAssignableFrom(type))
                Fail("addressables_api_unsupported", "The settings type must be provided by com.unity.addressables.");
            version = provider.version;
        }

        // All provider access finishes before detached rows leave the Editor thread.
        internal readonly struct CapturedEntry
        {
            internal readonly string Guid,
                Group;
            private readonly string address,
                path,
                dependency;
            private readonly string[] labels;
            private readonly bool readOnly,
                builtin,
                folder;

            internal CapturedEntry(string guid, string group, string address, string path, string[] labels, bool readOnly, bool builtin)
            {
                Guid = guid;
                Group = group;
                this.address = address;
                this.path = path;
                this.labels = labels;
                this.readOnly = readOnly;
                this.builtin = builtin;
                folder = !string.IsNullOrEmpty(path) && AssetDatabase.IsValidFolder(path);
                dependency = string.IsNullOrEmpty(path) || builtin ? "" : AssetDatabase.GetAssetDependencyHash(path).ToString();
            }

            // Keep the addr1 field order identical for live documents, hashing and frozen pages.
            internal void WriteTo(JsonWriter writer)
            {
                writer.WriteStartObject();
                writer.WritePropertyName("guid");
                writer.WriteValue(Guid);
                writer.WritePropertyName("group_guid");
                writer.WriteValue(Group);
                writer.WritePropertyName("address");
                writer.WriteValue(address);
                writer.WritePropertyName("path");
                writer.WriteValue(path);
                writer.WritePropertyName("labels");
                writer.WriteStartArray();
                foreach (string label in labels)
                    writer.WriteValue(label);
                writer.WriteEndArray();
                writer.WritePropertyName("read_only");
                writer.WriteValue(readOnly);
                writer.WritePropertyName("builtin");
                writer.WriteValue(builtin);
                writer.WritePropertyName("folder");
                writer.WriteValue(folder);
                writer.WritePropertyName("dependency_hash");
                writer.WriteValue(dependency);
                writer.WriteEndObject();
            }

            internal JToken Materialize()
            {
                using var writer = new JTokenWriter();
                WriteTo(writer);
                return writer.Token;
            }
        }

        // Resolve the already validated native properties once per entry type, not once per row.
        private sealed class EntryReader
        {
            internal readonly Type Type;
            internal readonly PropertyInfo Parent,
                Guid,
                Address,
                Labels,
                ReadOnly;

            internal EntryReader(Type type)
            {
                Type = type;
                PropertyInfo Property(string key) =>
                    type.GetProperty(key, BindingFlags.Public | BindingFlags.Instance)
                    ?? throw new AddressablesException("addressables_api_unsupported", "Missing native entry property: " + key);
                Parent = Property("parentGroup");
                Guid = Property("guid");
                Address = Property("address");
                Labels = Property("labels");
                ReadOnly = Property("ReadOnly");
            }
        }

        private string[] EntryLabels(object value)
        {
            if (!(value is IEnumerable<string> labels))
                throw new AddressablesException("addressables_api_unsupported", "Expected native entry labels.");
            if (labels is ICollection<string> collection && collection.Count == 0)
                return Array.Empty<string>();
            var result = new List<string>();
            foreach (var label in labels)
            {
                if (result.Count == EntryLabelLimit)
                    Fail("addressables_budget_exceeded", "Native collection exceeds its bounded scan.");
                result.Add(String(label, 128));
            }
            result.Sort(StringComparer.Ordinal);
            return result.ToArray();
        }

        internal static AddressablesState Capture(JObject request) => CaptureChecked(request, null, CancellationToken.None);

        internal static AddressablesState CollectSnapshot(JObject request, List<CapturedEntry> entries, CancellationToken cancellation)
        {
            var native = CaptureChecked(request, entries, cancellation);
            // Deliberately leave all native dictionaries, settings and profiles behind.
            return new AddressablesState { Document = native.Document, Version = native.Version };
        }

        private static AddressablesState CaptureChecked(JObject request, List<CapturedEntry> compact, CancellationToken cancellation)
        {
            string action = request.Value<string>("action") ?? "inspect";
            try
            {
                return CaptureCore(request, action, compact, cancellation);
            }
            catch (AddressablesException error) when (error.Code == "addressables_api_unsupported" || error.Code == "addressables_profile_schema_unsupported")
            {
                throw new AddressablesException(
                    error.Code,
                    error.Message.StartsWith(action + " ", StringComparison.Ordinal) ? error.Message : action + ": " + error.Message
                );
            }
        }

        private static AddressablesState CaptureCore(JObject request, string action, List<CapturedEntry> compact, CancellationToken cancellation)
        {
            if (Encoding.UTF8.GetByteCount(request.ToString(Formatting.None)) > 262144)
                Fail("addressables_budget_exceeded", "Request exceeds256KiB.");
            RequirePackage(out Type type, out string version);
            AddressablesCapabilities.Require(type, action);
            string path = Path(request["settings_path"]);
            UnityEngine.Object settings = AssetDatabase.LoadAssetAtPath(path, type);
            if (settings == null)
                Fail("addressables_settings_not_found", "Explicit Addressables settings asset was not found; no defaults were created.");
            var state = new AddressablesState { Settings = settings, Version = version };
            state.Document = new JObject
            {
                ["settings"] = Identity(settings),
                ["package_version"] = version,
                ["build_target"] = EditorUserBuildSettings.activeBuildTarget.ToString(),
                ["active_profile_id"] = state.String(Get(settings, "m_ActiveProfileId"), 64),
                ["groups"] = new JArray(),
                ["entries"] = new JArray(),
                ["profiles"] = new JArray(),
                ["variables"] = new JArray(),
            };
            var entries = compact ?? new List<CapturedEntry>();
            int preflightRemaining = AddressablesPreflight.EntryLimit;
            EntryReader reader = null;
            foreach (object group in List(Get(settings, "groups"), GroupLimit).Where(g => g != null))
            {
                if (Get(group, "m_Settings") as UnityEngine.Object != settings)
                    Fail("addressables_settings_invalid", "A listed group does not belong to the selected settings.");
                // The public Guid and Name getters can write defaults into persisted groups.
                string groupId = state.String(Get(group, "m_GUID"), 64);
                if (groupId.Length == 0)
                    Fail("addressables_settings_invalid", "A listed group has no stored identity.");
                string groupName = state.String(Get(group, "m_GroupName"), 512);
                if (state.Groups.ContainsKey(groupId))
                    Fail("addressables_settings_invalid", "Duplicate native group identity.");
                state.Groups.Add(groupId, group);
                var schemas = new JArray();
                foreach (object schema in List(Get(group, "Schemas"), 32).Where(s => s != null))
                {
                    var row = new JObject { ["type"] = schema.GetType().FullName, ["asset"] = Identity(schema as UnityEngine.Object) };
                    if (schema.GetType() == type.Assembly.GetType("UnityEditor.AddressableAssets.Settings.GroupSchemas.BundledAssetGroupSchema"))
                    {
                        Type reference = type.Assembly.GetType("UnityEditor.AddressableAssets.Settings.ProfileValueReference");
                        AddressablesCompatibility.RequireProperty(schema.GetType(), action, "BuildPath", reference);
                        AddressablesCompatibility.RequireProperty(schema.GetType(), action, "LoadPath", reference);
                        AddressablesCompatibility.RequireProperty(reference, action, "Id", typeof(string));
                        row["build_path_id"] = state.String(Get(Get(schema, "BuildPath"), "Id"), 64);
                        row["load_path_id"] = state.String(Get(Get(schema, "LoadPath"), "Id"), 64);
                    }
                    schemas.Add(row);
                }
                bool builtin = schemas.Any(s => s.Value<string>("type") == "UnityEditor.AddressableAssets.Settings.GroupSchemas.PlayerDataGroupSchema");
                if (builtin)
                    state.playerDataGroups.Add(groupId);
                var groupRow = new JObject
                {
                    ["guid"] = groupId,
                    ["name"] = groupName.Length == 0 ? groupId : groupName,
                    ["asset"] = Identity(group as UnityEngine.Object),
                    ["read_only"] = (bool)Get(group, "ReadOnly"),
                    ["schemas"] = schemas,
                    ["entry_guids"] = new JArray(),
                };
                ((JArray)state.Document["groups"]).Add(groupRow);
                cancellation.ThrowIfCancellationRequested();
                bool bounded = action == "preflight" && !builtin;
                var groupEntries = List(Get(group, "entries"), bounded ? preflightRemaining : ExplicitEntryLimit);
                if (bounded)
                    preflightRemaining -= groupEntries.Count;
                foreach (object entry in groupEntries)
                {
                    if ((entries.Count & 255) == 0)
                        cancellation.ThrowIfCancellationRequested();
                    if (entry == null)
                        Fail("addressables_settings_invalid", "An explicit entry does not belong to its listed group.");
                    if (reader?.Type != entry.GetType())
                        reader = new EntryReader(entry.GetType());
                    if (!ReferenceEquals(reader.Parent.GetValue(entry), group))
                        Fail("addressables_settings_invalid", "An explicit entry does not belong to its listed group.");
                    if (state.Entries.Count >= ExplicitEntryLimit)
                        Fail("addressables_budget_exceeded", $"Settings exceed {ExplicitEntryLimit} explicit entries.");
                    string guid = state.String(reader.Guid.GetValue(entry), 64);
                    if (state.Entries.ContainsKey(guid))
                        Fail("addressables_settings_invalid", "Duplicate entry GUID identity.");
                    state.Entries.Add(guid, entry);
                    string assetPath = state.String(AssetDatabase.GUIDToAssetPath(guid), 512);
                    string[] labels = state.EntryLabels(reader.Labels.GetValue(entry));
                    entries.Add(
                        new CapturedEntry(
                            guid,
                            groupId,
                            state.String(reader.Address.GetValue(entry), 512),
                            assetPath,
                            labels,
                            (bool)reader.ReadOnly.GetValue(entry),
                            builtin
                        )
                    );
                }
            }
            state.Document["labels"] = new JArray(
                List(AddressablesCompatibility.Labels(settings, action), SettingsLabelLimit)
                    .Select(x => state.String(x, 128))
                    .OrderBy(x => x, StringComparer.Ordinal)
            );
            state.ProfilesObject = Get(settings, "m_ProfileSettings");
            // Public profile getters can create defaults or migrate data. Compatible snapshots require stored schema 1.
            if (state.ProfilesObject == null)
                Fail("addressables_profile_schema_unsupported", "Stored profile settings are missing; no defaults were created.");
            FieldInfo profileVersion = AddressablesCompatibility.RequireField(state.ProfilesObject.GetType(), action, "m_ProfileVersion", typeof(int), true);
            if ((int)profileVersion.GetValue(state.ProfilesObject) != 1)
                Fail("addressables_profile_schema_unsupported", "Stored profiles need an explicit package migration outside this read operation.");
            foreach (object variable in List(Get(state.ProfilesObject, "m_ProfileEntryNames"), 64))
                ((JArray)state.Document["variables"]).Add(
                    new JObject { ["id"] = state.String(Get(variable, "m_Id"), 64), ["name"] = state.String(Get(variable, "m_Name"), 128) }
                );
            foreach (object profile in List(Get(state.ProfilesObject, "m_Profiles"), 32))
            {
                var values = new JObject();
                foreach (object item in List(Get(profile, "m_Values"), 64))
                {
                    string id = state.String(Get(item, "m_Id"), 64);
                    if (values.Property(id) != null)
                        Fail("addressables_settings_invalid", "Duplicate stored profile value identity.");
                    values[id] = state.String(Get(item, "m_Value"));
                }
                ((JArray)state.Document["profiles"]).Add(
                    new JObject
                    {
                        ["id"] = state.String(Get(profile, "m_Id"), 64),
                        ["name"] = state.String(Get(profile, "m_ProfileName"), 128),
                        ["parent"] = state.String(Get(profile, "m_InheritedParent"), 64),
                        ["values"] = values,
                    }
                );
            }
            if (compact == null)
                state.FinishCapture(entries, false, cancellation);
            return state;
        }

        internal void FinishCapture(List<CapturedEntry> entries, bool compact, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            foreach (string collection in new[] { "groups", "profiles", "variables" })
            {
                string key = collection == "groups" ? "guid" : "id";
                var rows = (JArray)Document[collection];
                var ordered = rows.OrderBy(t => t.Value<string>(key), StringComparer.Ordinal).ToArray();
                rows.Clear();
                foreach (JToken row in ordered)
                    rows.Add(row);
            }
            var members = Document["groups"].ToDictionary(g => (string)g["guid"], g => (JArray)g["entry_guids"], StringComparer.Ordinal);
            entries.Sort((a, b) => string.CompareOrdinal(a.Guid, b.Guid));
            var rowsForLiveUse = (JArray)Document["entries"];
            foreach (var entry in entries)
            {
                members[entry.Group].Add(entry.Guid);
                if (!compact)
                    rowsForLiveUse.Add(entry.Materialize());
            }
            Revision = HashSnapshot(Document, "addr1:", out snapshotBytes, compact ? entries : null, cancellation);
        }

        // Stream the canonical JSON into SHA-256 without retaining a second string and UTF-8 array.
        private sealed class SnapshotStream : CryptoStream
        {
            internal long Bytes { get; private set; }

            internal SnapshotStream(SHA256 sha)
                : base(Stream.Null, sha, CryptoStreamMode.Write) { }

            public override void Write(byte[] buffer, int offset, int count)
            {
                Bytes += count;
                if (Bytes > SnapshotByteLimit)
                    Fail("addressables_budget_exceeded", "Settings snapshot exceeds 64 MiB.");
                base.Write(buffer, offset, count);
            }
        }

        internal static string HashSnapshot(
            JObject document,
            string prefix,
            out long bytes,
            List<CapturedEntry> entries = null,
            CancellationToken cancellation = default
        )
        {
            using var sha = SHA256.Create();
            using var stream = new SnapshotStream(sha);
            using (var text = new StreamWriter(stream, new UTF8Encoding(false), 16384, true))
            using (var json = new JsonTextWriter(text))
            {
                if (entries == null)
                    document.WriteTo(json);
                else
                {
                    json.WriteStartObject();
                    foreach (var property in document.Properties())
                    {
                        if (property.Name != "entries")
                        {
                            property.WriteTo(json);
                            continue;
                        }
                        json.WritePropertyName(property.Name);
                        json.WriteStartArray();
                        foreach (var entry in entries)
                        {
                            cancellation.ThrowIfCancellationRequested();
                            entry.WriteTo(json);
                        }
                        json.WriteEndArray();
                    }
                    json.WriteEndObject();
                }
            }
            stream.FlushFinalBlock();
            bytes = stream.Bytes;
            return prefix + BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
        }

        internal static string Hash(string value, string prefix)
        {
            using (var sha = SHA256.Create())
                return prefix + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "").ToLowerInvariant();
        }

        internal string ProfileValue(string profileId, string variableId, HashSet<string> visited = null)
        {
            visited = visited ?? new HashSet<string>(StringComparer.Ordinal);
            if (!visited.Add(profileId) || visited.Count > 32)
                return null;
            JObject profile = ((JArray)Document["profiles"]).OfType<JObject>().SingleOrDefault(p => p.Value<string>("id") == profileId);
            if (profile == null)
                return null;
            var values = (JObject)profile["values"];
            if (values.Property(variableId) != null)
                return values.Value<string>(variableId);
            return ProfileValue(profile.Value<string>("parent"), variableId, visited);
        }

        // Lower bound in the canonical entry rows or one group's sorted GUID list.
        internal static int GuidIndex(JArray sorted, string guid)
        {
            int low = 0,
                high = sorted.Count;
            while (low < high)
            {
                int mid = low + (high - low) / 2;
                var row = sorted[mid];
                string current = row.Type == JTokenType.String ? (string)row : (string)row["guid"];
                if (string.CompareOrdinal(current, guid) < 0)
                    low = mid + 1;
                else
                    high = mid;
            }
            return low;
        }

        internal JArray Rows(JObject request)
        {
            string section = request.Value<string>("section") ?? "entries";
            if (section == "groups" || section == "entries")
            {
                return (JArray)Document[section];
            }
            if (section != "profiles")
                throw new AddressablesException("invalid_addressables_request", "section must be groups, entries or profiles.");
            var rows = new JArray();
            foreach (JObject profile in (JArray)Document["profiles"])
            foreach (JObject variable in (JArray)Document["variables"])
                rows.Add(
                    new JObject
                    {
                        ["profile_id"] = profile["id"],
                        ["profile_name"] = profile["name"],
                        ["variable_id"] = variable["id"],
                        ["variable_name"] = variable["name"],
                        ["value"] = ProfileValue(profile.Value<string>("id"), variable.Value<string>("id")),
                        ["raw_value"] = profile["values"][variable.Value<string>("id")]?.DeepClone(),
                        ["inherited_profile_id"] = profile["parent"],
                    }
                );
            return rows;
        }

        private static JToken PageRow(JToken row)
        {
            // One large group's GUID array alone can exceed the entire wire budget.
            if (row["entry_guids"] is not JArray ids || ids.Count <= 4096 || row["schemas"] == null)
                return row;
            var summary = new JObject(((JObject)row).Properties().Where(p => p.Name != "entry_guids"));
            summary["entry_count"] = ids.Count;
            summary["entry_guids_omitted"] = true;
            summary["entry_lookup"] = "Page inspect section=entries with this group_guid and expected_revision.";
            return summary;
        }

        internal readonly struct RowSelection
        {
            private readonly JArray rows;
            private readonly JArray members;

            internal RowSelection(JArray rows, JArray members)
            {
                this.rows = rows;
                this.members = members;
            }

            internal int Count => members?.Count ?? rows.Count;
            internal JToken this[int index] => PageRow(rows[members == null ? index : GuidIndex(rows, (string)members[index])]);
        }

        internal RowSelection Select(JObject request, JArray rows)
        {
            JArray members = null;
            if (request.Property("group_guid") != null)
            {
                string group = Text(request["group_guid"], "group_guid", 32);
                if (!Groups.ContainsKey(group))
                    Fail("addressables_group_not_found", "Exact existing group is required.");
                members = (JArray)Document["groups"].Single(g => (string)g["guid"] == group)["entry_guids"];
            }
            return new RowSelection(rows, members);
        }

        internal object Page(JObject request, JArray rows)
        {
            string expected = request.Property("expected_revision") == null ? null : Text(request["expected_revision"], "expected_revision", 80);
            int page = Integer(request["page_number"], 1, 1000000),
                size = Integer(request["page_size"], 50, 100);
            if (page > 1 && expected == null)
                Fail("invalid_addressables_request", "Continuation pages require expected_revision.");
            if (expected != null && expected != Revision)
                Fail("stale_addressables_revision", "Settings changed; restart inspection.");
            int start = (page - 1) * size;
            var selected = Select(request, rows);
            int total = selected.Count;
            var items = new JArray();
            for (int i = start; i < total && i < start + size; i++)
                items.Add(selected[i]);
            var data = new JObject
            {
                ["revision"] = Revision,
                ["package_version"] = Version,
                ["build_target"] = Document["build_target"],
                ["settings_identity"] = Document["settings"].DeepClone(),
                ["total"] = total,
                ["page_number"] = page,
                ["page_size"] = size,
                ["items"] = items,
                ["has_more"] = start + size < total,
                ["content_build_started"] = false,
                ["limitations"] = new JArray(
                    "Inspection lists explicit entries. Preflight checks derived folder addresses and bounds reference scanning to explicit main assets and prefab components.",
                    "Profile tokens are inspected syntactically; arbitrary static properties and runtime placeholders are not evaluated. No content build or remote deployment is performed."
                ),
            };
            if (PreflightCoverage != null)
                data["reference_scan_coverage"] = PreflightCoverage.DeepClone();
            if (KeyCoverage != null)
                data["address_key_coverage"] = KeyCoverage.DeepClone();
            return Bounded(new SuccessResponse("Addressables inspection", data));
        }

        internal static object Bounded(object value)
        {
            if (Encoding.UTF8.GetByteCount(JsonConvert.SerializeObject(value)) > 262144)
                Fail("addressables_budget_exceeded", "Response exceeds256KiB; request a smaller page.");
            return value;
        }
    }
}

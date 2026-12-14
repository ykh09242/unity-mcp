using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Tools.Addressables;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using Object = UnityEngine.Object;

namespace MCPForUnity.Editor.Tools.Localization
{
    public static partial class ManageLocalization
    {
        private static readonly Type AssetMetadataType = Kind("Metadata.AssetTypeMetadata");
        private static bool HasAssetAuthoringApi =>
            IdType == typeof(long)
            && Kind("Tables.AssetTableEntry")?.GetProperty("Address")?.CanWrite == true
            && AssetMetadataType != null
            && Type.GetType("UnityEditor.AddressableAssets.Settings.AddressableAssetSettings, Unity.Addressables.Editor") != null;

        private static long DecimalId(JObject p, string field, bool positive)
        {
            string text = Text(p, field, 20);
            if (
                !long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long id)
                || id == 0
                || (positive && id < 0)
                || IdText(id) != text
            )
                throw new ArgumentException(field + " must be a canonical decimal file or key ID.");
            return id;
        }

        private static Object AssetTarget(JObject p, string path, out string guid, out long localId)
        {
            if (path.Split('/').Any(s => new[] { "Editor", "Resources", "StreamingAssets" }.Contains(s, StringComparer.OrdinalIgnoreCase)))
                throw new ArgumentException("asset_path must be a directly addressable runtime asset.");
            Object target = AssetDatabase.LoadMainAssetAtPath(path);
            if (!target || target is DefaultAsset || target is MonoScript || AssetDatabase.GetAssetPath(target) != path)
                throw new ArgumentException("asset_path must contain a persistent runtime asset.");
            if (p["subasset_local_id"] != null)
            {
                long requested = DecimalId(p, "subasset_local_id", false);
                Object[] candidates = AssetDatabase.LoadAllAssetRepresentationsAtPath(path);
                target = candidates.SingleOrDefault(candidate =>
                    candidate && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(candidate, out _, out long id) && id == requested
                );
                if (
                    !target
                    || !AssetDatabase.IsSubAsset(target)
                    || string.IsNullOrEmpty(target.name)
                    || target.name.IndexOfAny(new[] { '[', ']' }) >= 0
                    || candidates.Count(candidate => candidate && candidate.name == target.name) != 1
                )
                    throw new ArgumentException("subasset_local_id must resolve to one uniquely addressable named subasset.");
            }
            if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(target, out guid, out localId) || EditorUtility.IsDirty(target))
                throw new ArgumentException("Save the localized asset before previewing this edit.");
            return target;
        }

        private static void RequireActiveSettings(Object settings)
        {
            if (!EditorBuildSettings.TryGetConfigObject("com.unity.addressableassets", out Object config) || !config)
                throw new ArgumentException("settings_path must identify the current project Addressables settings.");
            using var serialized = new SerializedObject(config);
            if (serialized.FindProperty("m_AddressableAssetSettingsGuid")?.stringValue != AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(settings)))
                throw new ArgumentException("settings_path does not match the current Addressables configuration.");
        }

        // SaveAssetIfDirty writes the whole file, including unowned subassets.
        private static bool HasDirtySibling(Object asset, Object[] owned) =>
            AssetDatabase.LoadAllAssetsAtPath(AssetDatabase.GetAssetPath(asset)).Any(o => o && !owned.Contains(o) && EditorUtility.IsDirty(o));

        private static object EditAssetEntry(JObject p, bool preview, Action<Object> save)
        {
            if (!HasAssetAuthoringApi)
                throw new InvalidOperationException(
                    "unsupported_package_api: this operation requires an AssetTable with subasset addresses and shared type metadata."
                );
            string path = PathValue(Text(p, "asset_path"));
            string settingsPath = PathValue(Text(p, "settings_path"));
            string groupId = Text(p, "group_guid", 32);
            Object table = Load(Text(p, "table_path"), AssetType);
            Object shared = Shared(table);
            long id = DecimalId(p, "key_id", true);
            var keys = TableKeys(table);
            var key = keys.SingleOrDefault(k => k.Id == id);
            if (key.Id == null || keys.Count(k => k.Name == key.Name) != 1)
                throw new ArgumentException("ambiguous_shared_key: an existing unique shared key is required.");
            string locale = Code(table, false);
            Object target = AssetTarget(p, path, out string guid, out long localId);
            string address = AssetDatabase.IsSubAsset(target) ? guid + "[" + target.name + "]" : guid;
            string localeLabel = (string)Kind("AddressHelper").GetMethod("FormatAssetLabel").Invoke(null, new[] { Get(table, "LocaleIdentifier") });
            object previous = Entry(table, id, null);
            string previousAddress = previous == null ? null : (string)GetNullable(previous, "Address");
            // Use the package's existing shared type association, including scripted type overrides.
            IList metadata = MetadataEntries(shared);
            object typeRecord = metadata
                .Cast<object>()
                .Where(AssetMetadataType.IsInstanceOfType)
                .SingleOrDefault(record => (bool)Call(record, "Contains", new[] { typeof(long) }, id));
            if (typeRecord != null && !((Type)Get(typeRecord, "Type")).IsAssignableFrom(target.GetType()))
                throw new ArgumentException("asset_type_conflict: the target is incompatible with the shared key's expected type.");
            typeRecord ??= metadata
                .Cast<object>()
                .FirstOrDefault(record => AssetMetadataType.IsInstanceOfType(record) && (Type)Get(record, "Type") == target.GetType());
            bool addType = typeRecord == null || !(bool)Call(typeRecord, "Contains", new[] { typeof(long), typeof(string) }, id, locale);

            var addrRequest = new JObject { ["settings_path"] = settingsPath };
            var state = AddressablesState.Capture(addrRequest);
            RequireActiveSettings(state.Settings);
            if (!state.Groups.TryGetValue(groupId, out object owner) || (bool)Get(owner, "ReadOnly"))
                throw new ArgumentException("A writable existing destination group is required.");
            if (state.IsPlayerDataGroup(groupId))
                throw new ArgumentException("Localized assets require a regular bundle group without a Player Data schema.");
            var group = (Object)owner;
            object schema = ((IEnumerable)Get(group, "Schemas"))
                .Cast<object>()
                .SingleOrDefault(s => s?.GetType().FullName == "UnityEditor.AddressableAssets.Settings.GroupSchemas.BundledAssetGroupSchema");
            if (schema == null || !(bool)Get(schema, "IncludeInBuild") || !(bool)Get(schema, "IncludeGUIDInCatalog"))
                throw new ArgumentException("The destination group must include its bundle and GUIDs in the catalog.");

            state.RequireRegistrationCapacity(guid, path, label: localeLabel);
            state.Entries.TryGetValue(guid, out object registration);
            if (registration != null && ((Object)Get(registration, "parentGroup") != group || (bool)Get(registration, "ReadOnly")))
                throw new ArgumentException("Select the target's existing writable group to preserve its address and group.");
            if (registration == null)
            {
                var keysInSettings = AddressablesKeys.Read(state, guid, path);
                keysInSettings.RequireAvailable(guid, path);
                if (keysInSettings.Keys.Any(k => k.guid == guid && k.owner != guid))
                    AddressablesState.Fail("addressables_implicit_entry", "An addressable folder already supplies the target asset.");
            }
            string entryAddress = registration == null ? path : (string)Get(registration, "address");
            var labels =
                registration == null
                    ? Array.Empty<string>()
                    : ((IEnumerable)Get(registration, "labels")).Cast<string>().OrderBy(l => l, StringComparer.Ordinal).ToArray();
            bool addLabel = !labels.Contains(localeLabel);
            bool defineLabel = !state.Document["labels"].Values<string>().Contains(localeLabel);
            Object[] assets = { state.Settings, group, shared, table };
            var changes = new List<Object>(4);
            if (defineLabel)
                changes.Add(state.Settings);
            if (registration == null || addLabel)
                changes.Add(group);
            if (addType)
                changes.Add(shared);
            if (previousAddress != address)
                changes.Add(table);
            Object[] changedAssets = changes.ToArray();
            if (assets.Any(EditorUtility.IsDirty))
                throw new InvalidOperationException("dirty_asset: the table, shared data, group or settings contain unsaved state used by this plan.");
            if (changedAssets.Any(o => HasDirtySibling(o, changedAssets)))
                throw new InvalidOperationException("dirty_asset: a file selected for saving contains pending edits.");
            var plan = new JObject
            {
                ["table_path"] = AssetDatabase.GetAssetPath(table),
                ["key_id"] = IdText(id),
                ["key"] = key.Name,
                ["locale"] = locale,
                ["previous_value"] = previousAddress,
                ["value"] = address,
                ["asset_path"] = path,
                ["asset_guid"] = guid,
                ["local_id"] = IdText(localId),
                ["subasset"] = AssetDatabase.IsSubAsset(target),
                ["asset_type"] = target.GetType().FullName,
                ["shared_data_path"] = AssetDatabase.GetAssetPath(shared),
                ["add_locale_type_metadata"] = addType,
                ["settings_path"] = settingsPath,
                ["group_guid"] = groupId,
                ["group_path"] = AssetDatabase.GetAssetPath(group),
                ["create_registration"] = registration == null,
                ["address"] = entryAddress,
                ["existing_labels"] = new JArray(labels),
                ["locale_label"] = localeLabel,
                ["add_locale_label"] = addLabel,
                ["define_locale_label"] = defineLabel,
                ["previous_registration_policy"] = "retain",
            };
            string AssetRevision(Object asset) =>
                asset == group
                    ? Revision(group, limit: changedAssets.Contains(group) ? AddressablesState.GroupWriteLimit : AddressablesState.GroupFileLimit)
                    : Revision(asset);
            string[] revisions = assets.Select(AssetRevision).ToArray();
            string revision = AddressablesState.Hash(
                "localized-asset-v1\n"
                    + plan.ToString(Formatting.None)
                    + state.Revision
                    + AssetDatabase.GetAssetDependencyHash(path)
                    + string.Concat(revisions),
                ""
            );
            if (preview)
                return new SuccessResponse("Localized asset edit preview.", new { revision, plan });

            CheckRevision(p, revision);
            if (changedAssets.Length == 0)
                return new SuccessResponse(
                    "Localized asset already matches.",
                    new
                    {
                        persisted = true,
                        changed = false,
                        plan,
                    }
                );
            AddressablesUndoCache.Prepare(state.Settings, "set_asset_entry");
            var clearCache = AddressablesLookupCache.BindReset(state.Settings.GetType(), "set_asset_entry");
            Undo.IncrementCurrentGroup();
            int undo = Undo.GetCurrentGroup();
            Undo.RegisterCompleteObjectUndo(changedAssets, "Edit localized asset entry");
            try
            {
                if (defineLabel)
                    Call(state.Settings, "AddLabel", new[] { typeof(string), typeof(bool) }, localeLabel, false);
                registration ??= Call(
                    state.Settings,
                    "CreateOrMoveEntry",
                    new[] { typeof(string), group.GetType(), typeof(bool), typeof(bool) },
                    guid,
                    group,
                    false,
                    false
                );
                if (registration == null || (bool)Get(registration, "ReadOnly") || (string)Get(registration, "address") != entryAddress)
                    throw new InvalidOperationException("Addressables did not retain the planned registration.");
                if (addLabel)
                    Call(registration, "SetLabel", new[] { typeof(string), typeof(bool), typeof(bool), typeof(bool) }, localeLabel, true, false, false);
                if (addType)
                {
                    if (typeRecord == null)
                    {
                        typeRecord = Activator.CreateInstance(AssetMetadataType, true);
                        Set(typeRecord, "Type", target.GetType());
                        metadata.Add(typeRecord);
                    }
                    Call(typeRecord, "AddEntry", new[] { typeof(long), typeof(string) }, id, locale);
                    EditorUtility.SetDirty(shared);
                }
                if (previousAddress != address)
                {
                    var entry = previous ?? Call(table, "AddEntry", new[] { typeof(long), typeof(string) }, id, address);
                    Set(entry, "Address", address);
                    EditorUtility.SetDirty(table);
                }
                foreach (Object asset in changedAssets)
                {
                    if (HasDirtySibling(asset, changedAssets))
                        throw new InvalidOperationException("dirty_asset: a sibling acquired pending edits during the operation.");
                    if (EditorUtility.IsDirty(asset))
                        save(asset);
                }

                if (changedAssets.Contains(group))
                    Revision(group, limit: AddressablesState.GroupFileLimit);
                var after = AddressablesState.Capture(addrRequest);
                if (
                    changedAssets.Any(o => EditorUtility.IsDirty(o) || HasDirtySibling(o, changedAssets))
                    || !after.Entries.TryGetValue(guid, out object current)
                    || (Object)Get(current, "parentGroup") != group
                    || (string)Get(current, "address") != entryAddress
                    || !after.Document["labels"].Values<string>().Contains(localeLabel)
                    || !((IEnumerable)Get(current, "labels")).Cast<string>().ToHashSet(StringComparer.Ordinal).SetEquals(labels.Append(localeLabel))
                    || !(bool)Call(typeRecord, "Contains", new[] { typeof(long), typeof(string) }, id, locale)
                    || (string)Get(Entry(table, id, null), "Address") != address
                )
                    throw new InvalidOperationException("Saved registration, metadata or table readback differs from the preview.");
                Undo.CollapseUndoOperations(undo);
                return new SuccessResponse(
                    "Localized asset edit persisted.",
                    new
                    {
                        persisted = true,
                        changed = true,
                        plan,
                    }
                );
            }
            catch (Exception error)
            {
                string recoveryError = null;
                bool restored = false;
                try
                {
                    Undo.RevertAllDownToGroup(undo);
                    clearCache?.Invoke(state.Settings);
                    var skippedPaths = new HashSet<string>();
                    foreach (Object asset in changedAssets)
                    {
                        if (HasDirtySibling(asset, changedAssets))
                        {
                            skippedPaths.Add(AssetDatabase.GetAssetPath(asset));
                            continue;
                        }
                        EditorUtility.SetDirty(asset);
                        AssetDatabase.SaveAssetIfDirty(asset);
                    }
                    if (skippedPaths.Count > 0)
                        recoveryError = "Pending sibling edits prevented saving: " + string.Join(", ", skippedPaths);
                    restored = recoveryError == null && !changedAssets.Any(EditorUtility.IsDirty) && assets.Select(AssetRevision).SequenceEqual(revisions);
                }
                catch (Exception recovery)
                {
                    recoveryError = recovery.GetBaseException().Message;
                }
                return new ErrorResponse(
                    "Localized asset edit failed: " + error.GetBaseException().Message,
                    new
                    {
                        restored,
                        recovery_error = recoveryError,
                        plan,
                        recovery = "Preview again to inspect the retained state before retrying.",
                    }
                );
            }
        }
    }
}

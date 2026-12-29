using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Tools.Addressables
{
    internal static class AddressablesEdit
    {
        internal static object Apply(AddressablesState before, JObject request)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling || EditorApplication.isUpdating)
                AddressablesState.Fail("addressables_editor_unavailable", "Authoring requires stable Edit Mode.");
            string expected = AddressablesState.Text(request["expected_revision"], "expected_revision", 80);
            if (expected != before.Revision)
                AddressablesState.Fail("stale_addressables_revision", "Settings changed; inspect again before authoring.");
            string action = request.Value<string>("action");
            Action<JObject> project = null;
            object entry = null,
                group = null,
                oldGroup = null;
            string address = null,
                profileId = null,
                variableName = null,
                value = null;
            string[] affectedProfiles = null;
            if (action == "set_profile_value")
            {
                profileId = AddressablesState.Text(request["profile_id"], "profile_id", 64);
                variableName = AddressablesState.Text(request["variable_name"], "variable_name", 128);
                value = AddressablesState.Text(request["value"], "value", 2048, true);
                // Only profile data participates in inheritance and token resolution.
                var intended = new JObject { ["profiles"] = before.Document["profiles"], ["variables"] = before.Document["variables"] };
                JObject profile = ((JArray)intended["profiles"]).OfType<JObject>().SingleOrDefault(p => p.Value<string>("id") == profileId);
                JObject variable = ((JArray)intended["variables"]).OfType<JObject>().SingleOrDefault(p => p.Value<string>("name") == variableName);
                if (profile == null || variable == null)
                    AddressablesState.Fail("addressables_profile_not_found", "Exact existing profile and variable are required.");
                string variableId = variable.Value<string>("id");
                if (((JObject)profile["values"]).Property(variableId) == null)
                {
                    if (before.ProfileValue(profileId, variableId) != value)
                        AddressablesState.Fail(
                            "addressables_profile_inherited_only",
                            "The native profile setter requires a stored local value. Edit its owning profile or create a local override in Addressables."
                        );
                }
                else
                {
                    before.RequireReplacement((string)profile["values"][variableId], value);
                    if ((string)profile["values"][variableId] != value)
                    {
                        profile["values"][variableId] = value;
                        project = snapshot => snapshot["profiles"] = intended["profiles"];
                    }
                }
                var proposed = new AddressablesState { Document = intended };
                affectedProfiles = intended["profiles"]
                    .Select(p => (string)p["id"])
                    .Where(id => before.ProfileValue(id, variableId) != proposed.ProfileValue(id, variableId))
                    .ToArray();
                var invalidProfiles = new List<string>();
                foreach (string id in affectedProfiles)
                {
                    var priorIssues = new JArray();
                    var nextIssues = new JArray();
                    AddressablesPreflight.ProfileIssues(before, id, priorIssues);
                    AddressablesPreflight.ProfileIssues(proposed, id, nextIssues);
                    if (nextIssues.Except(priorIssues, JToken.EqualityComparer).Any())
                        invalidProfiles.Add(id);
                }
                if (invalidProfiles.Count != 0)
                    return new MCPForUnity.Editor.Helpers.ErrorResponse(
                        "invalid_profile_value",
                        new
                        {
                            message = "The proposed value introduces a profile token issue.",
                            affected_profile_ids = affectedProfiles,
                            invalid_profile_ids = invalidProfiles,
                        }
                    );
            }
            else
            {
                string guid = AddressablesState.Text(request["entry_guid"], "entry_guid", 32);
                if (!before.Entries.TryGetValue(guid, out entry))
                    AddressablesState.Fail("addressables_entry_not_found", "Exact existing explicit entry is required.");
                oldGroup = AddressablesState.Get(entry, "parentGroup");
                if ((bool)AddressablesState.Get(entry, "ReadOnly") || (bool)AddressablesState.Get(oldGroup, "ReadOnly"))
                    AddressablesState.Fail("addressables_read_only", "Read-only entries or groups cannot be authored.");
                int index = AddressablesState.GuidIndex((JArray)before.Document["entries"], guid);
                JToken row = before.Document["entries"][index];
                if (action == "set_address")
                {
                    address = AddressablesState.Text(request["address"], "address");
                    if (address.Contains('[') && address.Contains(']'))
                        AddressablesState.Fail("invalid_addressables_request", "Addressables addresses cannot contain both '[' and ']'.");
                    AddressablesKeys.Read(before, guid, address).RequireAvailable(guid, address);
                    before.RequireReplacement((string)row["address"], address);
                    if ((string)row["address"] != address)
                        project = snapshot => snapshot["entries"][index]["address"] = address;
                }
                else
                {
                    string groupGuid = AddressablesState.Text(request["group_guid"], "group_guid", 32);
                    if (!before.Groups.TryGetValue(groupGuid, out group))
                        AddressablesState.Fail("addressables_group_not_found", "Exact existing target group is required.");
                    if ((bool)AddressablesState.Get(group, "ReadOnly"))
                        AddressablesState.Fail("addressables_read_only", "Target group is read-only.");
                    // A schema change would also change dependency evidence and preflight coverage.
                    if ((bool)row["builtin"] != before.IsPlayerDataGroup(groupGuid))
                        AddressablesState.Fail("addressables_move_unsupported", "Cannot move entries between Player Data and regular groups.");
                    string previous = (string)row["group_guid"];
                    if (previous != groupGuid)
                        project = snapshot =>
                        {
                            snapshot["entries"][index]["group_guid"] = groupGuid;
                            var source = (JArray)snapshot["groups"].Single(g => (string)g["guid"] == previous)["entry_guids"];
                            var destination = (JArray)snapshot["groups"].Single(g => (string)g["guid"] == groupGuid)["entry_guids"];
                            before.RequireMove(previous, groupGuid, source.Count, destination.Count);
                            source.RemoveAt(AddressablesState.GuidIndex(source, guid));
                            destination.Insert(AddressablesState.GuidIndex(destination, guid), guid);
                        };
                }
            }
            if (project == null)
                return AddressablesState.Bounded(
                    new MCPForUnity.Editor.Helpers.SuccessResponse(
                        "Addressables unchanged",
                        new
                        {
                            revision = before.Revision,
                            changed = false,
                            affected_profile_ids = affectedProfiles,
                            content_build_started = false,
                            verification = request.Value<bool?>("include_preflight") == true
                                ? AddressablesPreflight.ObserveEdit(before, request, affectedProfiles)
                                : null,
                        }
                    )
                );
            // Resolve the complete action signature before Undo, so an unsupported API cannot begin an edit.
            object mutationTarget;
            object[] mutationArguments;
            if (action == "set_address")
            {
                mutationTarget = entry;
                mutationArguments = new object[] { address, true };
            }
            else if (action == "move_entry")
            {
                mutationTarget = before.Settings;
                mutationArguments = new object[] { (string)AddressablesState.Get(entry, "guid"), group, false, true };
            }
            else
            {
                mutationTarget = before.ProfilesObject;
                mutationArguments = new object[] { profileId, variableName, value };
            }
            MethodInfo mutation = AddressablesCapabilities.Writer(
                action,
                before.Settings.GetType(),
                entry?.GetType(),
                group?.GetType(),
                before.ProfilesObject.GetType()
            );
            AddressablesState fresh = AddressablesState.Capture(request);
            if (fresh.Revision != expected || fresh.Settings != before.Settings)
                AddressablesState.Fail("stale_addressables_revision", "Settings or native identity changed before Undo.");
            // The fresh, verified document is private to this request. Reuse it for
            // the exact expected state and keep the original snapshot untouched.
            project(fresh.Document);
            AddressablesUndoCache.Prepare(before.Settings, action);
            int undo = Undo.GetCurrentGroup();
            try
            {
                Undo.IncrementCurrentGroup();
                undo = Undo.GetCurrentGroup();
                var targets = new[] { before.Settings, oldGroup as UnityEngine.Object, group as UnityEngine.Object }.Where(v => v != null).Distinct().ToArray();
                Undo.RegisterCompleteObjectUndo(targets, "Edit Addressables metadata");
                mutation.Invoke(mutationTarget, mutationArguments);
                AddressablesState after = AddressablesState.Capture(request);
                if (!JToken.DeepEquals(fresh.Document, after.Document))
                    AddressablesState.Fail(
                        "addressables_readback_conflict",
                        "Native readback changed state beyond the explicit metadata edit. Inspect current state; no unconditional rollback was attempted."
                    );
                foreach (UnityEngine.Object target in targets)
                    EditorUtility.SetDirty(target);
                Undo.CollapseUndoOperations(undo);
                return AddressablesState.Bounded(
                    new MCPForUnity.Editor.Helpers.SuccessResponse(
                        "Addressables metadata edited",
                        new
                        {
                            revision = after.Revision,
                            changed = true,
                            affected_profile_ids = affectedProfiles,
                            verification = request.Value<bool?>("include_preflight") == true
                                ? AddressablesPreflight.ObserveEdit(after, request, affectedProfiles)
                                : null,
                            undo_registered = true,
                            content_build_started = false,
                            save_behavior = "Only edited assets are dirty; no global SaveAssets call.",
                            recovery = "Native Undo is registered. A callback/readback conflict is reported without overwriting another writer.",
                        }
                    )
                );
            }
            finally
            {
                Undo.CollapseUndoOperations(undo);
            }
        }
    }

#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal static class AddressablesUndoCache
    {
        private sealed class Record
        {
            internal WeakReference<UnityEngine.Object> Settings;
            internal Action<UnityEngine.Object> Clear;
        }

        private static readonly List<Record> Records = new List<Record>();

        static AddressablesUndoCache()
        {
            Undo.undoRedoPerformed += Refresh;
            AssemblyReloadEvents.beforeAssemblyReload += Release;
            EditorApplication.quitting += Release;
        }

        internal static void Prepare(UnityEngine.Object settings, string action)
        {
            Prune();
            if (Records.Any(record => record.Settings.TryGetTarget(out UnityEngine.Object owner) && owner == settings))
                return;
            Action<UnityEngine.Object> clear = AddressablesLookupCache.BindReset(settings.GetType(), action);
            if (clear != null)
                Records.Add(new Record { Settings = new WeakReference<UnityEngine.Object>(settings), Clear = clear });
        }

        private static void Prune() => Records.RemoveAll(record => !record.Settings.TryGetTarget(out UnityEngine.Object owner) || owner == null);

        private static void Refresh()
        {
            Prune();
            foreach (Record record in Records)
                if (record.Settings.TryGetTarget(out UnityEngine.Object owner) && owner != null)
                    try
                    {
                        // Group maps are restored by Undo. Discard only the transient lookup into their old entries.
                        record.Clear(owner);
                    }
                    catch (TargetInvocationException)
                    {
                        Debug.LogWarning(
                            "Addressables lookup cache could not refresh after Undo/Redo; inspect package API compatibility before further authoring."
                        );
                    }
        }

        private static void Release()
        {
            Records.Clear();
            Undo.undoRedoPerformed -= Refresh;
            AssemblyReloadEvents.beforeAssemblyReload -= Release;
            EditorApplication.quitting -= Release;
        }
    }

    internal static class AddressablesLookupCache
    {
        internal static Action<UnityEngine.Object> BindReset(Type settings, string action)
        {
            const BindingFlags instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var assembly = settings.Assembly;
            Type entry = assembly.GetType("UnityEditor.AddressableAssets.Settings.AddressableAssetEntry");
            Type group = assembly.GetType("UnityEditor.AddressableAssets.Settings.AddressableAssetGroup");
            if (
                settings.FullName != "UnityEditor.AddressableAssets.Settings.AddressableAssetSettings"
                || assembly.GetName().Name != "Unity.Addressables.Editor"
                || entry == null
                || group == null
            )
                throw new AddressablesException("addressables_api_unsupported", action + " requires the native Addressables settings, group and entry types.");
            var clear = settings.GetMethod("ClearFindAssetEntryCache", instance, null, Type.EmptyTypes, null);
            if (clear?.DeclaringType == settings && clear.IsAssembly && !clear.ContainsGenericParameters && clear.ReturnType == typeof(void))
                return owner => clear.Invoke(owner, null);
            Type cache = settings.GetNestedType("Cache`2", BindingFlags.NonPublic);
            var field = settings.GetField("m_FindAssetEntryCache", instance);
            if (
                clear == null
                && cache != null
                && field?.DeclaringType == settings
                && field.IsPrivate
                && !field.IsInitOnly
                && !field.IsDefined(typeof(SerializeField), false)
                && !field.IsDefined(typeof(SerializeReference), false)
                && field.FieldType.IsGenericType
                && field.FieldType.GetGenericTypeDefinition() == cache
                && field.FieldType.GetGenericArguments().SequenceEqual(new[] { typeof(string), entry })
            )
                return owner => field.SetValue(owner, null);
            // Earlier lookups search the group's live entry map. Some also expose an includeImplicit overload.
            if (
                clear == null
                && cache == null
                && field == null
                && settings.GetMethod("FindAssetEntry", new[] { typeof(string) })?.ReturnType == entry
                && group.GetMethod("GetAssetEntry", new[] { typeof(string) })?.ReturnType == entry
                && group.GetField("m_EntryMap", instance)?.FieldType == typeof(Dictionary<,>).MakeGenericType(typeof(string), entry)
            )
                return null;
            throw new AddressablesException("addressables_api_unsupported", action + " requires a compatible explicit-entry lookup and Undo cache contract.");
        }
    }
}

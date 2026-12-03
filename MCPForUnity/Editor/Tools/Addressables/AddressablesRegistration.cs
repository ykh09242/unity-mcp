using System;
using System.IO;
using System.Linq;
using System.Reflection;
using MCPForUnity.Editor.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace MCPForUnity.Editor.Tools.Addressables
{
    internal static class AddressablesRegistration
    {
        internal static bool IsAction(string action) => action == "preview_registration" || action == "register_existing";

        internal static MethodInfo PathValidator(Type settings)
        {
            Type utility = settings.Assembly.GetType("UnityEditor.AddressableAssets.Settings.AddressableAssetUtility");
            var method = utility?.GetMethod(
                "IsPathValidForEntry",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public,
                null,
                new[] { typeof(string) },
                null
            );
            if (method == null || method.ReturnType != typeof(bool) || method.ContainsGenericParameters)
                AddressablesState.Fail("addressables_api_unsupported", "Existing-asset registration requires native asset path validation.");
            return method;
        }

        internal static object Handle(AddressablesState before, JObject request)
        {
            bool apply = request.Value<string>("action") == "register_existing";
            string expected =
                apply || request.Property("expected_revision") != null ? AddressablesState.Text(request["expected_revision"], "expected_revision", 80) : null;
            string guid = AddressablesState.Text(request["entry_guid"], "entry_guid", 32);
            string groupGuid = AddressablesState.Text(request["group_guid"], "group_guid", 32);
            string path = AddressablesState.Text(request["asset_path"], "asset_path");
            string address = request.Property("address") == null ? path : AddressablesState.Text(request["address"], "address");
            if (
                !path.StartsWith("Assets/", StringComparison.Ordinal)
                || AssetPathUtility.GetContainedAssetPath(path) != path
                || AssetDatabase.GUIDToAssetPath(guid) != path
                || AssetDatabase.AssetPathToGUID(path) != guid
                || AssetDatabase.IsValidFolder(path)
                || AssetDatabase.GetMainAssetTypeAtPath(path) == null
            )
                AddressablesState.Fail("addressables_asset_identity_mismatch", "An existing main asset at the exact path and GUID is required.");
            if (address.Contains('[') && address.Contains(']'))
                AddressablesState.Fail("invalid_addressables_request", "Addressables addresses cannot contain both '[' and ']'.");
            if (!before.Groups.TryGetValue(groupGuid, out object group))
                AddressablesState.Fail("addressables_group_not_found", "Exact existing target group is required.");
            Object groupAsset = (Object)group;
            string groupPath = AssetDatabase.GetAssetPath(groupAsset);
            if (
                (bool)AddressablesState.Get(group, "ReadOnly")
                || !groupPath.StartsWith("Assets/", StringComparison.Ordinal)
                || !AssetDatabase.IsOpenForEdit(groupPath)
                || new FileInfo(AssetPathUtility.GetFullAssetPath(groupPath)).IsReadOnly
            )
                AddressablesState.Fail("addressables_read_only", "Target group must be a writable Assets group.");
            JObject groupRow = before.Document["groups"].OfType<JObject>().Single(g => (string)g["guid"] == groupGuid);
            if (
                groupRow["schemas"].Any(s => (string)s["type"] == "UnityEditor.AddressableAssets.Settings.GroupSchemas.PlayerDataGroupSchema")
                || !(bool)PathValidator(before.Settings.GetType()).Invoke(null, new object[] { path })
                || path.Split('/')
                    .Any(s =>
                        s.Equals("Resources", StringComparison.OrdinalIgnoreCase)
                        || s.Equals("StreamingAssets", StringComparison.OrdinalIgnoreCase)
                        || s.Equals("Editor", StringComparison.OrdinalIgnoreCase)
                    )
                || EditorBuildSettings.scenes.Any(scene => scene.enabled && scene.path == path)
                || AssetDatabase.GetMainAssetTypeAtPath(path).Assembly == before.Settings.GetType().Assembly
            )
                AddressablesState.Fail(
                    "addressables_registration_unsupported",
                    "Registration requires a directly addressable runtime asset and a regular group."
                );
            JObject existing = before.Document["entries"].OfType<JObject>().SingleOrDefault(e => (string)e["guid"] == guid);
            if (existing == null && before.Entries.Count >= 4096)
                AddressablesState.Fail("addressables_budget_exceeded", "Registration would exceed 4096 explicit entries.");
            if (existing != null && ((string)existing["group_guid"] != groupGuid || (string)existing["address"] != address || (bool)existing["read_only"]))
                AddressablesState.Fail("addressables_registration_conflict", "An explicit entry already owns this GUID with different metadata.");
            if (expected != null && expected != before.Revision && (!apply || existing == null))
                AddressablesState.Fail("stale_addressables_revision", "Settings changed; preview the registration again.");
            AddressablesKeys keys = AddressablesKeys.Read(before, guid, address);
            keys.RequireComplete();
            if (keys.Keys.Any(k => k.guid == guid && k.owner != guid))
                AddressablesState.Fail(
                    "addressables_implicit_entry",
                    "An addressable folder already supplies this asset. Registration would override its metadata."
                );
            keys.RequireAvailable(guid, address);
            if (!apply || existing != null)
                return Result(before, request, guid, path, groupGuid, address, existing != null, false);

            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling || EditorApplication.isUpdating)
                AddressablesState.Fail("addressables_editor_unavailable", "Authoring requires stable Edit Mode.");
            Type settingsType = before.Settings.GetType();
            Type entryType = settingsType.Assembly.GetType("UnityEditor.AddressableAssets.Settings.AddressableAssetEntry");
            var register = AddressablesCapabilities.Writer("register_existing", settingsType, entryType, group.GetType(), null);
            var rename = AddressablesCapabilities.Writer("set_address", settingsType, entryType, group.GetType(), null);
            JObject intended = (JObject)before.Document.DeepClone();
            var row = new JObject
            {
                ["guid"] = guid,
                ["path"] = path,
                ["group_guid"] = groupGuid,
                ["address"] = path,
                ["read_only"] = false,
                ["builtin"] = false,
                ["folder"] = false,
                ["labels"] = new JArray(),
                ["dependency_hash"] = AssetDatabase.GetAssetDependencyHash(path).ToString(),
            };
            var rows = (JArray)intended["entries"];
            rows.Add(row);
            intended["entries"] = new JArray(rows.OrderBy(e => (string)e["guid"], StringComparer.Ordinal));
            var targetGroup = intended["groups"].Single(g => (string)g["guid"] == groupGuid);
            targetGroup["entry_guids"] = new JArray(targetGroup["entry_guids"].Values<string>().Append(guid).OrderBy(g => g, StringComparer.Ordinal));
            var fresh = AddressablesState.Capture(request);
            if (fresh.Revision != expected || fresh.Settings != before.Settings || AssetDatabase.GUIDToAssetPath(guid) != path)
                AddressablesState.Fail("stale_addressables_revision", "Settings or asset identity changed during preview checks.");
            AddressablesUndoCache.Prepare(before.Settings, "register_existing");
            Undo.IncrementCurrentGroup();
            int undo = Undo.GetCurrentGroup();
            try
            {
                Undo.RegisterCompleteObjectUndo(new[] { before.Settings, groupAsset }, "Register existing Addressables asset");
                object added = register.Invoke(before.Settings, new object[] { guid, group, false, address == path });
                AddressablesState after = Verify(request, intended);
                if (address != path)
                {
                    if (added == null || !ReferenceEquals(added, after.Entries[guid]))
                        AddressablesState.Fail(
                            "addressables_readback_conflict",
                            "Native entry identity changed during registration. Inspect the registered GUID."
                        );
                    intended["entries"].Single(e => (string)e["guid"] == guid)["address"] = address;
                    rename.Invoke(added, new object[] { address, true });
                    after = Verify(request, intended);
                }
                EditorUtility.SetDirty(groupAsset);
                return Result(after, request, guid, path, groupGuid, address, true, true);
            }
            finally
            {
                Undo.CollapseUndoOperations(undo);
            }
        }

        private static AddressablesState Verify(JObject request, JObject intended)
        {
            var after = AddressablesState.Capture(request);
            if (!JToken.DeepEquals(intended, after.Document))
                AddressablesState.Fail(
                    "addressables_readback_conflict",
                    "Registration readback differs from the requested edit. Inspect the settings before retrying."
                );
            return after;
        }

        private static object Result(
            AddressablesState state,
            JObject request,
            string guid,
            string path,
            string groupGuid,
            string address,
            bool registered,
            bool changed
        ) =>
            AddressablesState.Bounded(
                new SuccessResponse(
                    "Existing asset registration",
                    new
                    {
                        entry_guid = guid,
                        asset_path = path,
                        group_guid = groupGuid,
                        address,
                        registered,
                        changed,
                        revision = state.Revision,
                        undo_registered = changed,
                        content_build_started = false,
                        save_behavior = "Registration leaves the edited group dirty for the normal project save.",
                        verification = registered && request.Value<bool?>("include_preflight") == true
                            ? AddressablesPreflight.ObserveEdit(state, request)
                            : null,
                    }
                )
            );
    }
}

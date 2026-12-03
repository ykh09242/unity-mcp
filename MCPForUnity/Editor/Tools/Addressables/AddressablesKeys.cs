using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using MCPForUnity.Editor.Helpers;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Tools.Addressables
{
    internal sealed class AddressablesKeys
    {
        private const int FileSystemEntryLimit = 4096;
        private const int FolderLimit = 64;
        private int visited;
        private int folders;
        private string incomplete;
        internal readonly List<(string address, string guid, string owner)> Keys = new List<(string, string, string)>();

        internal JObject Coverage =>
            new JObject
            {
                ["scope"] = "explicit_addresses_and_implicit_folder_asset_addresses",
                ["complete"] = incomplete == null,
                ["reason"] = incomplete,
                ["filesystem_entry_limit"] = FileSystemEntryLimit,
                ["folder_limit"] = FolderLimit,
            };

        internal static AddressablesKeys Read(AddressablesState state, string editGuid = null, string address = null)
        {
            var result = new AddressablesKeys();
            foreach (JObject row in state.Document["entries"])
            {
                string guid = row.Value<string>("guid");
                string key = guid == editGuid ? address : row.Value<string>("address");
                if (editGuid != null || !row.Value<bool>("builtin"))
                    result.Keys.Add((key, guid, guid));
                if (!row.Value<bool>("folder") || row.Value<bool>("builtin") || result.incomplete != null)
                    continue;
                try
                {
                    string path = row.Value<string>("path");
                    if (!path.StartsWith("Assets/", StringComparison.Ordinal) || !result.AdmitFolder(path))
                    {
                        result.incomplete = "Folder expansion requires contained Assets folders within the scan budget.";
                        continue;
                    }
                    result.Gather(state, row, key);
                }
                catch (Exception error)
                    when (error is IOException
                        || error is UnauthorizedAccessException
                        || error is ArgumentException
                        || error is InvalidOperationException
                        || error is TargetInvocationException
                        || error is AddressablesException
                    )
                {
                    result.incomplete = "Native folder addresses could not be enumerated for the selected settings.";
                }
            }
            return result;
        }

        // The package recursively materializes its folder walk. Bound that input before entering native code.
        private bool AdmitFolder(string path)
        {
            if (++folders > FolderLimit)
                return false;
            var pending = new Stack<DirectoryInfo>();
            pending.Push(new DirectoryInfo(AssetPathUtility.GetFullAssetPath(path)));
            while (pending.Count > 0)
            {
                foreach (FileSystemInfo child in pending.Pop().EnumerateFileSystemInfos())
                {
                    if (++visited > FileSystemEntryLimit || (child.Attributes & FileAttributes.ReparsePoint) != 0)
                        return false;
                    if (child is DirectoryInfo directory)
                        pending.Push(directory);
                }
            }
            return true;
        }

        private void Gather(AddressablesState state, JObject row, string address)
        {
            string guid = row.Value<string>("guid");
            object group = state.Groups[row.Value<string>("group_guid")];
            Type entryType = state.Entries[guid].GetType();
            Type listType = typeof(List<>).MakeGenericType(entryType);
            Type filterType = typeof(Func<,>).MakeGenericType(entryType, typeof(bool));
            // Gather writes transient SubAssets/IsFolder on its receiver. Use a detached entry for the proposed prefix.
            var ctor = entryType.GetConstructor(
                BindingFlags.Instance | BindingFlags.NonPublic,
                null,
                new[] { typeof(string), typeof(string), group.GetType(), typeof(bool) },
                null
            );
            var gather = entryType.GetMethod("GatherAllAssets", new[] { listType, typeof(bool), typeof(bool), typeof(bool), filterType });
            var children = (IList)Activator.CreateInstance(listType);
            object[] args = { children, false, true, false, null };
            if (gather == null)
            {
                gather = entryType.GetMethod("GatherAllAssets", new[] { listType, typeof(bool), typeof(bool), filterType });
                args = new object[] { children, false, true, null };
            }
            if (ctor == null || gather == null || gather.ReturnType != typeof(void))
                AddressablesState.Fail("addressables_api_unsupported", "Native folder enumeration is unavailable.");
            object folder = ctor.Invoke(new object[] { guid, address, group, true });
            gather.Invoke(folder, args);
            foreach (object child in children)
            {
                string childGuid = (string)AddressablesState.Get(child, "guid");
                if (!state.Entries.ContainsKey(childGuid))
                    Keys.Add(((string)AddressablesState.Get(child, "address"), childGuid, guid));
            }
        }

        internal void RequireComplete()
        {
            if (incomplete != null)
                AddressablesState.Fail("addressables_key_coverage_incomplete", incomplete);
        }

        internal void RequireAvailable(string ownerGuid, string address)
        {
            RequireComplete();
            var others = Keys.Where(k => k.owner != ownerGuid).Select(k => k.address).ToHashSet(StringComparer.Ordinal);
            if (others.Contains(address) || Keys.Any(k => k.owner == ownerGuid && others.Contains(k.address)))
                AddressablesState.Fail("duplicate_address", "The requested address or a derived folder address is already assigned to another entry.");
        }
    }
}

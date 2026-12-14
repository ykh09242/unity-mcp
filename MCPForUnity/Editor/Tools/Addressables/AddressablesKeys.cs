using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using MCPForUnity.Editor.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Tools.Addressables
{
    internal sealed class AddressablesKeys
    {
        private const int FileSystemEntryLimit = 2 * AddressablesState.ExplicitEntryLimit;
        private const int FolderLimit = 1024;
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
            string path = row.Value<string>("path");
            // GatherAllAssets calls CreateSubEntryIfUnique, which can modify a child held in the live settings cache.
            // Enumerate only the native catalog paths, then project the requested address onto their relative paths.
            foreach (string file in FolderFiles(state, path))
            {
                if (!file.StartsWith(path + "/", StringComparison.Ordinal))
                    AddressablesState.Fail("addressables_api_unsupported", "Native folder enumeration returned a path outside the folder.");
                string childGuid = AssetDatabase.AssetPathToGUID(file);
                if (!string.IsNullOrEmpty(childGuid) && !state.Entries.ContainsKey(childGuid))
                    Keys.Add((address + file.Substring(path.Length), childGuid, guid));
            }
        }

        private static IEnumerable<string> FolderFiles(AddressablesState state, string path)
        {
            Type settings = state.Settings.GetType();
            const string ns = "UnityEditor.AddressableAssets.Settings.";
            Type enumeration = settings.Assembly.GetType(ns + "AddressablesFileEnumeration");
            if (enumeration != null)
            {
                Type logger = Type.GetType("UnityEditor.Build.Pipeline.Interfaces.IBuildLogger, Unity.ScriptableBuildPipeline.Editor");
                MethodInfo files =
                    logger == null
                        ? null
                        : enumeration.GetMethod(
                            "EnumerateAddressableFolder",
                            BindingFlags.Static | BindingFlags.Public,
                            null,
                            new[] { typeof(string), settings, typeof(bool), logger },
                            null
                        );
                if (files == null || files.ReturnType != typeof(List<string>))
                    AddressablesState.Fail("addressables_api_unsupported", "The provider lacks compatible native folder path enumeration.");
                return (List<string>)files.Invoke(null, new object[] { path, state.Settings, true, null });
            }
            // The early provider walks files directly and excludes invalid paths and built-in scenes.
            var valid = AddressablesRegistration.PathValidator(settings);
            var scenes = settings.Assembly.GetType(ns + "BuiltinSceneCache")?.GetMethod("Contains", new[] { typeof(GUID) });
            if (
                scenes == null
                || !scenes.IsStatic
                || scenes.ReturnType != typeof(bool)
                || settings.GetMethod("FindAssetEntry", new[] { typeof(string), typeof(bool) }) != null
            )
                AddressablesState.Fail("addressables_api_unsupported", "The provider lacks compatible legacy folder path enumeration.");
            return Directory
                .EnumerateFiles(path, "*.*", SearchOption.AllDirectories)
                .Select(file => file.Replace('\\', '/'))
                .Where(file =>
                    (bool)valid.Invoke(null, new object[] { file }) && !(bool)scenes.Invoke(null, new object[] { AssetDatabase.GUIDFromAssetPath(file) })
                );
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

using System;
using System.Collections.Generic;
using System.Linq;
using MCPForUnity.Editor.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
#if UNITY_VFX_GRAPH
using UnityEngine.VFX;
#endif

namespace MCPForUnity.Editor.Tools.Vfx
{
    /// <summary>
    /// Asset management operations for VFX Graph.
    /// Handles creating, assigning, and listing VFX assets.
    /// Requires com.unity.visualeffectgraph package and UNITY_VFX_GRAPH symbol.
    /// </summary>
    internal static class VfxGraphAssets
    {
#if !UNITY_VFX_GRAPH
        public static object CreateAsset(JObject @params)
        {
            return new { success = false, message = "VFX Graph package (com.unity.visualeffectgraph) not installed" };
        }

        public static object AssignAsset(JObject @params)
        {
            return new { success = false, message = "VFX Graph package (com.unity.visualeffectgraph) not installed" };
        }

        public static object ListTemplates(JObject @params)
        {
            return new { success = false, message = "VFX Graph package (com.unity.visualeffectgraph) not installed" };
        }

        public static object ListAssets(JObject @params)
        {
            return new { success = false, message = "VFX Graph package (com.unity.visualeffectgraph) not installed" };
        }
#else
        /// <summary>
        /// Creates a new VFX Graph asset file from a template.
        /// </summary>
        public static object CreateAsset(JObject @params)
        {
            string assetName = @params["assetName"]?.ToString();
            string folderPath = @params["folderPath"]?.ToString() ?? "Assets/VFX";
            string template = @params["template"]?.ToString();

            if (string.IsNullOrWhiteSpace(assetName))
            {
                return new { success = false, message = "assetName is required" };
            }
            if (assetName.Contains("/") || assetName.Contains("\\"))
                return new { success = false, message = "assetName must not contain path separators" };

            bool overwrite;
            try
            {
                overwrite = @params["overwrite"]?.ReadScalar<bool?>() ?? false;
            }
            catch (ArgumentException ex)
            {
                return new { success = false, message = $"Invalid overwrite: {ex.Message}" };
            }

            string assetPath;
            string fullPath;
            try
            {
                folderPath = AssetPathUtility.GetContainedAssetPath(folderPath);
                assetPath = AssetPathUtility.GetContainedAssetPath($"{folderPath}/{assetName}.vfx");
                fullPath = AssetPathUtility.GetFullAssetPath(assetPath);
            }
            catch (Exception ex)
            {
                return new { success = false, message = $"Invalid folderPath or assetName: {ex.Message}" };
            }

            var existing = AssetDatabase.LoadMainAssetAtPath(assetPath);
            if (
                existing != null && existing is not VisualEffectAsset
                || System.IO.Directory.Exists(fullPath)
                || existing == null && (System.IO.File.Exists(fullPath) || System.IO.File.Exists(fullPath + ".meta"))
            )
                return new { success = false, message = $"An unrelated asset already exists at {assetPath}" };
            if (existing != null && !overwrite)
                return new { success = false, message = $"Asset already exists at {assetPath}. Set overwrite=true to replace." };

            string versionError = ValidateVfxGraphVersion();
            if (!string.IsNullOrEmpty(versionError))
            {
                return new { success = false, message = versionError };
            }

            var candidates = FindTemplates(template);
            if (candidates.Length == 0)
                return new { success = false, message = "VFX template not found. Use vfx_list_templates to choose a template." };
            if (candidates.Length > 1)
                return new
                {
                    success = false,
                    message = "Ambiguous VFX template. Use one of the listed paths.",
                    candidates,
                };
            string templateAssetPath = candidates[0];

            var pathComparison = System.IO.Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            bool needsCopy = existing == null || !string.Equals(templateAssetPath, assetPath, pathComparison);
            if (needsCopy && AssetPathUtility.PendingEditsBeforeCopy() is string pending)
                return new { success = false, message = pending };
            using var folders = new AssetFolderScope();
            folders.EnsureFolder(folderPath);
            string stagedPath = null;
            string stagedGuid = null;
            Exception operationFailure = null;
            VisualEffectAsset newAsset;
            try
            {
                // Selecting the destination itself as template is already the requested content.
                if (needsCopy)
                {
                    string copyPath = assetPath;
                    if (existing != null)
                    {
                        copyPath = AssetPathUtility.GetContainedAssetPath($"{folderPath}/__McpVfxOverwrite_{Guid.NewGuid():N}.vfx");
                        string candidateFullPath = AssetPathUtility.GetFullAssetPath(copyPath);
                        if (
                            System.IO.File.Exists(candidateFullPath)
                            || System.IO.Directory.Exists(candidateFullPath)
                            || System.IO.File.Exists(candidateFullPath + ".meta")
                            || !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(copyPath, AssetPathToGUIDOptions.OnlyExistingAssets))
                        )
                            return new { success = false, message = "VFX overwrite staging path is already occupied" };
                        stagedPath = copyPath;
                    }

                    templateAssetPath = AssetPathUtility.GetAssetReferencePath(templateAssetPath, allowPackages: true);
                    AssetPathUtility.GetFullAssetPath(copyPath);
                    if (AssetPathUtility.PendingEditsBeforeCopy() is string newEdits)
                        return new { success = false, message = newEdits };
                    bool copied = AssetDatabase.CopyAsset(templateAssetPath, copyPath);
                    if (stagedPath != null)
                        stagedGuid = AssetDatabase.AssetPathToGUID(stagedPath, AssetPathToGUIDOptions.OnlyExistingAssets);
                    if (!copied || AssetDatabase.LoadAssetAtPath<VisualEffectAsset>(copyPath) == null)
                    {
                        operationFailure = new System.IO.IOException($"Failed to copy VFX template from {templateAssetPath}");
                        return new { success = false, message = operationFailure.Message };
                    }
                    if (stagedPath != null)
                    {
                        // Keep destination bytes and GUID until a complete, loadable copy exists.
                        System.IO.File.Replace(AssetPathUtility.GetFullAssetPath(stagedPath), AssetPathUtility.GetFullAssetPath(assetPath), null);
                        AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
                    }
                }
                newAsset = AssetDatabase.LoadAssetAtPath<VisualEffectAsset>(assetPath);
            }
            catch (Exception ex)
            {
                operationFailure = ex;
                throw;
            }
            finally
            {
                try
                {
                    if (stagedPath != null)
                    {
                        string stagedFullPath = AssetPathUtility.GetFullAssetPath(stagedPath);
                        string currentGuid = AssetDatabase.AssetPathToGUID(stagedPath, AssetPathToGUIDOptions.OnlyExistingAssets);
                        if (
                            System.IO.Directory.Exists(stagedFullPath)
                            || !string.IsNullOrEmpty(stagedGuid)
                                && (
                                    !string.IsNullOrEmpty(currentGuid)
                                        ? !string.Equals(stagedGuid, currentGuid, StringComparison.Ordinal)
                                        : System.IO.File.Exists(stagedFullPath)
                                )
                        )
                            throw new System.IO.IOException("VFX staging asset ownership changed; cleanup refused.");
                        if (!AssetDatabase.DeleteAsset(stagedPath))
                        {
                            // A failed native copy may leave an unregistered partial file at the exact owned path.
                            System.IO.File.Delete(stagedFullPath);
                            System.IO.File.Delete(stagedFullPath + ".meta");
                        }
                    }
                }
                catch (Exception cleanupFailure) when (operationFailure != null)
                {
                    throw new AggregateException("VFX creation failed and its staging asset could not be cleaned up.", operationFailure, cleanupFailure);
                }
            }
            if (newAsset == null)
            {
                return new { success = false, message = "Failed to create VFX asset. Try using a template from list_templates." };
            }

            folders.Complete();
            return new
            {
                success = true,
                message = $"Created VFX asset: {assetPath}",
                data = new
                {
                    assetPath = assetPath,
                    assetName = newAsset.name,
                    template = System.IO.Path.GetFileNameWithoutExtension(templateAssetPath),
                    templatePath = templateAssetPath,
                },
            };
        }

        private static string[] FindTemplates(string name)
        {
            // Prefer a shipped template, independent of similarly named project assets.
            if (name == null)
            {
                var shipped = PackageTemplates().ToArray();
                foreach (string preferred in new[] { "01_Minimal_System", "Empty", "Minimal_System", "Simple_Loop", "Simple" })
                {
                    var matches = shipped
                        .Where(p => string.Equals(System.IO.Path.GetFileNameWithoutExtension(p), preferred, StringComparison.OrdinalIgnoreCase))
                        .ToArray();
                    if (matches.Length != 0)
                        return matches;
                }
                return Array.Empty<string>();
            }
            if (string.IsNullOrWhiteSpace(name))
                return Array.Empty<string>();
            var paths = TemplatePaths();
            if (name.Contains("/") || name.Contains("\\"))
                return paths.Where(p => p == name.Replace('\\', '/')).ToArray();
            if (name.EndsWith(".vfx", StringComparison.OrdinalIgnoreCase))
                name = name.Substring(0, name.Length - 4);
            if (string.IsNullOrWhiteSpace(name))
                return Array.Empty<string>();
            var possible = paths.Where(p => System.IO.Path.GetFileNameWithoutExtension(p).IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
            foreach (var comparison in new[] { StringComparison.Ordinal, StringComparison.OrdinalIgnoreCase })
            {
                var exact = possible.Where(p => string.Equals(System.IO.Path.GetFileNameWithoutExtension(p), name, comparison)).ToArray();
                if (exact.Length != 0)
                    return exact;
            }
            return possible;
        }

        private static IEnumerable<string> PackageTemplates()
        {
            var package = UnityEditor.PackageManager.PackageInfo.FindForAssetPath("Packages/com.unity.visualeffectgraph");
            if (package == null)
                yield break;
            foreach (string folder in new[] { "Editor/Templates", "Samples" })
            {
                string root = System.IO.Path.Combine(package.resolvedPath, folder);
                if (!System.IO.Directory.Exists(root))
                    continue;
                foreach (string file in FindContainedTemplateFiles(root, "*.vfx"))
                    yield return TryGetAssetPathFromFileSystem(file);
            }
        }

        private static string[] TemplatePaths()
        {
            var project = AssetDatabase
                .FindAssets("t:VisualEffectAsset", new[] { "Assets" })
                .Select(guid => AssetPathUtility.GetAssetPathFromGuid(guid))
                .Where(path => !string.IsNullOrEmpty(path) && path.EndsWith(".vfx", StringComparison.OrdinalIgnoreCase));
            return PackageTemplates().Concat(project).Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal).ToArray();
        }

        private static string[] FindContainedTemplateFiles(string root, string pattern)
        {
            var files = new List<string>();
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                string directory = pending.Pop();
                if (string.IsNullOrEmpty(TryGetAssetPathFromFileSystem(directory)))
                    continue;
                foreach (string file in System.IO.Directory.GetFiles(directory, pattern, System.IO.SearchOption.TopDirectoryOnly))
                {
                    if ((System.IO.File.GetAttributes(file) & System.IO.FileAttributes.ReparsePoint) != 0)
                        continue;
                    if (!string.IsNullOrEmpty(TryGetAssetPathFromFileSystem(file)))
                        files.Add(file);
                }
                foreach (string child in System.IO.Directory.GetDirectories(directory))
                {
                    if ((System.IO.File.GetAttributes(child) & System.IO.FileAttributes.ReparsePoint) == 0)
                        pending.Push(child);
                }
            }
            files.Sort(StringComparer.Ordinal);
            return files.ToArray();
        }

        /// <summary>
        /// Assigns a VFX asset to a VisualEffect component.
        /// </summary>
        public static object AssignAsset(JObject @params)
        {
            VisualEffect vfx = VfxGraphCommon.FindVisualEffect(@params);
            if (vfx == null)
            {
                return new { success = false, message = "VisualEffect component not found" };
            }

            string assetPath = @params["assetPath"]?.ToString();
            if (string.IsNullOrEmpty(assetPath))
            {
                return new { success = false, message = "assetPath is required" };
            }

            // Validate and normalize path
            // Reject absolute paths, parent directory traversal, and backslashes
            if (assetPath.Contains("\\") || assetPath.Contains("..") || System.IO.Path.IsPathRooted(assetPath))
            {
                return new { success = false, message = "Invalid assetPath: traversal and absolute paths are not allowed" };
            }

            if (assetPath.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase))
            {
                return new { success = false, message = "Invalid assetPath: VFX assets must live under Assets/." };
            }

            bool isExplicitPath = assetPath.Contains("/");
            if (!assetPath.EndsWith(".vfx", StringComparison.OrdinalIgnoreCase))
                assetPath += ".vfx";

            if (!isExplicitPath)
            {
                var candidates = AssetDatabase
                    .FindAssets("t:VisualEffectAsset", new[] { "Assets" })
                    .Select(AssetDatabase.GUIDToAssetPath)
                    .Where(path => string.Equals(System.IO.Path.GetFileName(path), assetPath, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(path => path, StringComparer.Ordinal)
                    .ToArray();
                if (candidates.Length > 1)
                {
                    return new
                    {
                        success = false,
                        message = $"Multiple VFX assets match '{assetPath}'. Supply an explicit asset path.",
                        data = new { candidates },
                    };
                }
                if (candidates.Length == 0)
                    return new { success = false, message = $"VFX asset not found: {assetPath}" };
                assetPath = candidates[0];
            }

            assetPath = AssetPathUtility.GetContainedAssetPath(assetPath);
            var asset = AssetDatabase.LoadAssetAtPath<VisualEffectAsset>(assetPath);
            if (asset == null)
            {
                return new { success = false, message = $"VFX asset not found: {assetPath}" };
            }

            Undo.RecordObject(vfx, "Assign VFX Asset");
            vfx.visualEffectAsset = asset;
            EditorUtility.SetDirty(vfx);

            return new
            {
                success = true,
                message = $"Assigned VFX asset '{asset.name}' to {vfx.gameObject.name}",
                data = new
                {
                    gameObject = vfx.gameObject.name,
                    assetName = asset.name,
                    assetPath = assetPath,
                    verification = Graphics.RenderingObservation.Read(vfx, "m_Asset"),
                },
            };
        }

        /// <summary>
        /// Lists available VFX templates.
        /// </summary>
        public static object ListTemplates(JObject @params)
        {
            var templates = TemplatePaths()
                .Select(path => new
                {
                    name = System.IO.Path.GetFileNameWithoutExtension(path),
                    path,
                    source = path.StartsWith("Packages/", StringComparison.Ordinal) ? "package" : "project",
                })
                .ToArray();
            return new { success = true, data = new { count = templates.Length, templates } };
        }

        /// <summary>
        /// Lists all VFX assets in the project.
        /// </summary>
        public static object ListAssets(JObject @params)
        {
            string searchFolder = @params["folder"]?.ToString();
            string searchPattern = @params["search"]?.ToString();

            string filter = "t:VisualEffectAsset";
            if (!string.IsNullOrEmpty(searchPattern))
            {
                filter += " " + searchPattern;
            }

            string[] guids;
            if (!string.IsNullOrEmpty(searchFolder))
            {
                if (searchFolder.Contains("\\") || searchFolder.Contains("..") || System.IO.Path.IsPathRooted(searchFolder))
                {
                    return new { success = false, message = "Invalid folder: traversal and absolute paths are not allowed" };
                }

                if (searchFolder.StartsWith("Packages/"))
                {
                    return new { success = false, message = "Invalid folder: VFX assets must live under Assets/." };
                }

                if (!searchFolder.StartsWith("Assets/"))
                {
                    searchFolder = "Assets/" + searchFolder;
                }

                string fullPath = System.IO.Path.Combine(UnityEngine.Application.dataPath, searchFolder.Substring("Assets/".Length));
                string canonicalProjectRoot = System.IO.Path.GetFullPath(UnityEngine.Application.dataPath);
                string canonicalSearchFolder = System.IO.Path.GetFullPath(fullPath);
                if (
                    !canonicalSearchFolder.StartsWith(canonicalProjectRoot + System.IO.Path.DirectorySeparatorChar)
                    && canonicalSearchFolder != canonicalProjectRoot
                )
                {
                    return new { success = false, message = "Invalid folder: would escape project directory" };
                }

                guids = AssetDatabase.FindAssets(filter, new[] { searchFolder });
            }
            else
            {
                guids = AssetDatabase.FindAssets(filter);
            }

            var assets = new List<object>();
            foreach (string guid in guids)
            {
                string path = AssetPathUtility.GetAssetPathFromGuid(guid, allowPackages: true);
                var asset = AssetDatabase.LoadAssetAtPath<VisualEffectAsset>(path);
                if (asset != null)
                {
                    assets.Add(
                        new
                        {
                            name = asset.name,
                            path = path,
                            guid = guid,
                        }
                    );
                }
            }

            return new { success = true, data = new { count = assets.Count, assets = assets } };
        }

        private static string ValidateVfxGraphVersion()
        {
            // UNITY_VFX_GRAPH is set by the asmdef versionDefines whenever the package is
            // installed, so reaching this branch already implies presence. Keep a runtime
            // double-check for the rare window during install/uninstall where the compile
            // gate and the package state can briefly disagree.
            var info = UnityEditor.PackageManager.PackageInfo.FindForAssetPath("Packages/com.unity.visualeffectgraph");
            if (info == null)
            {
                return "VFX Graph package (com.unity.visualeffectgraph) not installed";
            }

            return null;
        }

        private static string TryGetAssetPathFromFileSystem(string templatePath)
        {
            if (string.IsNullOrEmpty(templatePath))
            {
                return null;
            }

            string normalized = templatePath.Replace("\\", "/");
            string assetsRoot = Application.dataPath.Replace("\\", "/");
            var comparison = System.IO.Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

            if (normalized.StartsWith(assetsRoot + "/", comparison))
            {
                return AssetPathUtility.GetAssetReferencePath("Assets/" + normalized.Substring(assetsRoot.Length + 1));
            }

            var packageInfo = UnityEditor.PackageManager.PackageInfo.FindForAssetPath("Packages/com.unity.visualeffectgraph");
            if (packageInfo != null)
            {
                string packageRoot = packageInfo.resolvedPath.Replace("\\", "/");
                if (normalized.StartsWith(packageRoot + "/", comparison))
                {
                    return AssetPathUtility.GetAssetReferencePath(
                        "Packages/" + packageInfo.name + "/" + normalized.Substring(packageRoot.Length + 1),
                        allowPackages: true
                    );
                }
            }

            return null;
        }
#endif
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Services;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace MCPForUnity.Editor.Helpers
{
    /// <summary>
    /// Provides common utility methods for working with Unity asset paths.
    /// </summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    public static class AssetPathUtility
    {
        // Reject whole batches without a direct dependency before resolving individual paths.
        internal static IEnumerable<string> DirectDependents(string owner, string filter)
        {
            const int batchSize = 128;
            // Unity already owns the full GUID array. Resolve paths one batch
            // at a time and retain only matches for duplicate suppression.
            var guids = AssetDatabase.FindAssets(filter);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var batch = new string[Math.Min(batchSize, guids.Length)];
            for (int offset = 0; offset < guids.Length; )
            {
                int count = 0;
                while (offset < guids.Length && count < batch.Length)
                {
                    string path = AssetDatabase.GUIDToAssetPath(guids[offset++]);
                    if (!string.IsNullOrEmpty(path) && path != owner)
                        batch[count++] = path;
                }
                if (count == 0)
                    yield break;
                if (count != batch.Length)
                    Array.Resize(ref batch, count);
                if (!AssetDatabase.GetDependencies(batch, false).Contains(owner))
                    continue;
                foreach (string path in batch)
                    if (AssetDatabase.GetDependencies(path, false).Contains(owner) && seen.Add(path))
                        yield return path;
            }
        }

        /// <summary>Returns a canonical Assets path after checking the physical filesystem boundary.</summary>
        public static string GetContainedAssetPath(string path)
        {
            return UnityAssetPath.Resolve(path);
        }

        public static string GetAssetReferencePath(string path, bool allowPackages = false, bool allowBuiltIn = false) =>
            UnityAssetPath.Resolve(path, allowPackages, allowBuiltIn);

        internal static string ResolveSearchRow(string guid, SafePathUtility.SearchFolders folders, out string physical)
        {
            physical = null;
            string path = AssetDatabase.GUIDToAssetPath(guid);
            return string.IsNullOrEmpty(path) ? path : UnityAssetPath.ResolveRead(path, true, false, folders, out physical);
        }

        // An exhausted directory cache must not publish unchecked paths.
        // Rewalk only the rows that will survive discovery, without retaining
        // any additional directories or imposing a limit on the result set.
        internal static bool SearchRowsStillValid(IEnumerable<string> paths)
        {
            try
            {
                foreach (string path in paths)
                {
                    UnityAssetPath.ResolveRead(path, true, false, null, out string physical);
                    if (physical != null && !Directory.Exists(Path.GetDirectoryName(physical)))
                        return false;
                }
                return true;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <summary>Returns the physical modification time, or null when no checked file/folder is available.</summary>
        internal static DateTime? GetLastWriteTimeUtc(string path)
        {
            try
            {
                UnityAssetPath.ResolveRead(path, true, false, null, out string physical);
                return ReadSearchTimestamp(physical);
            }
            catch (Exception error)
                when (error is IOException || error is UnauthorizedAccessException || error is ArgumentException || error is InvalidOperationException)
            {
                return null;
            }
        }

        internal static DateTime? ReadSearchTimestamp(string physical)
        {
            try
            {
                FileSystemInfo entry = Directory.Exists(physical) ? (FileSystemInfo)new DirectoryInfo(physical) : new FileInfo(physical);
                entry.Refresh();
                return entry.Exists ? entry.LastWriteTimeUtc : (DateTime?)null;
            }
            catch (Exception error)
                when (error is IOException || error is UnauthorizedAccessException || error is ArgumentException || error is InvalidOperationException)
            {
                return null;
            }
        }

        internal static string ResolvePackageFilePath(string path, string assetRoot, string physicalRoot)
        {
            if (string.IsNullOrEmpty(assetRoot) || string.IsNullOrEmpty(physicalRoot) || !path.StartsWith(assetRoot + "/", StringComparison.Ordinal))
                throw new ArgumentException("A registered package asset and its physical root are required.");
            string root = Path.GetFullPath(physicalRoot);
            SafePathUtility.ResolveWithinRoot(Path.GetPathRoot(root), root);
            return SafePathUtility.ResolveWithinRoot(root, path.Substring(assetRoot.Length + 1));
        }

        public static string GetAssetPathFromGuid(string guid, bool allowPackages = false, bool allowBuiltIn = false)
        {
            string path = AssetDatabase.GUIDToAssetPath(guid?.Replace("-", "").ToLowerInvariant());
            return string.IsNullOrEmpty(path) ? path : GetAssetReferencePath(path, allowPackages, allowBuiltIn);
        }

        public static string GetFullAssetPath(string path)
        {
            string canonical = GetContainedAssetPath(path);
            return SafePathUtility.ResolveWithinRoot(Application.dataPath, canonical.Length == 6 ? "." : canonical.Substring(7));
        }

        internal static string PendingAssetEdits(UnityEngine.Object target)
        {
            string path = AssetDatabase.GetAssetPath(target);
            GetFullAssetPath(path);
            // SaveAssetIfDirty serializes the whole file, including hidden subassets.
            foreach (var asset in AssetDatabase.LoadAllAssetsAtPath(path))
                if (asset != null && EditorUtility.IsDirty(asset))
                    return $"Asset '{path}' has unsaved edits. Save or discard them before modifying it.";
            return null;
        }

        // Setters, OnValidate and Undo callbacks can dirty another object after admission.
        // Capture identity before mutation and check the whole file immediately before save.
        internal static Func<string> CheckBeforeSave(UnityEngine.Object target, ICollection<UnityEngine.Object> owned = null)
        {
            string path = AssetDatabase.GetAssetPath(target);
            bool identified = AssetDatabase.TryGetGUIDAndLocalFileIdentifier(target, out string guid, out long id);
            return () =>
            {
                GetFullAssetPath(path);
                if (
                    !identified
                    || target == null
                    || AssetDatabase.GetAssetPath(target) != path
                    || !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(target, out string currentGuid, out long currentId)
                    || currentGuid != guid
                    || currentId != id
                )
                    return "The asset identity changed during the edit. Inspect the unsaved change before retrying.";
                bool UnownedDirty(UnityEngine.Object asset) =>
                    asset != null && asset != target && (owned == null || !owned.Contains(asset)) && EditorUtility.IsDirty(asset);
                if (target is GameObject prefab)
                    foreach (var component in prefab.GetComponentsInChildren<Component>(true))
                        if (component != null && (UnownedDirty(component) || UnownedDirty(component.gameObject)))
                            return $"Prefab '{path}' acquired unsaved changes outside the requested components. Review it before saving.";
                foreach (var asset in AssetDatabase.LoadAllAssetsAtPath(path))
                    if (UnownedDirty(asset))
                        return $"Asset '{path}' acquired unsaved sibling edits. The requested change remains in the Editor. Review the file before saving.";
                return null;
            };
        }

        internal static string PendingEditsBeforeCopy()
        {
            // CopyAsset may flush dirty persistent assets outside the source and destination.
            foreach (var asset in UnityEngine.Resources.FindObjectsOfTypeAll<UnityEngine.Object>())
            {
                if (asset == null || !EditorUtility.IsPersistent(asset) || !EditorUtility.IsDirty(asset))
                    continue;
                string path = AssetDatabase.GetAssetPath(asset);
                if (path.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase))
                {
                    var info = PackageInfo.FindForAssetPath(path);
                    // Imported package-cache and built-in objects can stay dirty in a clean project.
                    // Local and embedded package assets are editable files and share the copy/save risk.
                    if (
                        info != null
                        && info.source != UnityEditor.PackageManager.PackageSource.Embedded
                        && info.source != UnityEditor.PackageManager.PackageSource.Local
                        && info.source != UnityEditor.PackageManager.PackageSource.Unknown
                    )
                        continue;
                }
                if (path.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) || path.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase))
                    return $"Copy would save pending edits in '{path}'. Save or discard those edits before copying.";
            }
            return null;
        }

        internal static bool IsAssetDestinationOccupied(string path)
        {
            string fullPath = GetFullAssetPath(path);
            return File.Exists(fullPath)
                || Directory.Exists(fullPath)
                || File.Exists(fullPath + ".meta")
                || Directory.Exists(fullPath + ".meta")
                || AssetDatabase.LoadMainAssetAtPath(path) != null;
        }

        /// <summary>
        /// Normalizes path separators to forward slashes without modifying the path structure.
        /// Use this for non-asset paths (e.g., file system paths, relative directories).
        /// </summary>
        public static string NormalizeSeparators(string path)
        {
            if (string.IsNullOrEmpty(path))
                return path;
            return path.Replace('\\', '/');
        }

        /// <summary>
        /// Canonicalizes an Assets path and rejects traversal, links and junctions before use.
        /// Empty values retain the legacy sentinel; unsafe nonempty values throw before an asset load.
        /// </summary>
        public static string SanitizeAssetPath(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return path;
            }

            return GetContainedAssetPath(path);
        }

        /// <summary>
        /// Checks if a given asset path is valid and safe (no traversal, within Assets folder).
        /// </summary>
        /// <returns>True if the path is valid, false otherwise.</returns>
        public static bool IsValidAssetPath(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            // Normalize for comparison
            string normalized = NormalizeSeparators(path);

            // Must start with Assets/
            if (!normalized.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Must not contain traversal sequences
            if (normalized.Contains(".."))
            {
                return false;
            }

            // Must not contain invalid path characters
            char[] invalidChars = { ':', '*', '?', '"', '<', '>', '|' };
            foreach (char c in invalidChars)
            {
                if (normalized.IndexOf(c) >= 0)
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Gets the MCP for Unity package root path.
        /// Works for registry Package Manager, local Package Manager, and Asset Store installations.
        /// </summary>
        /// <returns>The package root path (virtual for PM, absolute for Asset Store), or null if not found</returns>
        public static string GetMcpPackageRootPath()
        {
            try
            {
                // Try Package Manager first (registry and local installs)
                var packageInfo = PackageInfo.FindForAssembly(typeof(AssetPathUtility).Assembly);
                if (packageInfo != null && !string.IsNullOrEmpty(packageInfo.assetPath))
                {
                    return packageInfo.assetPath;
                }

                // Fallback to AssetDatabase for Asset Store installs (Assets/MCPForUnity)
                string[] guids = AssetDatabase.FindAssets($"t:Script {nameof(AssetPathUtility)}");

                if (guids.Length == 0)
                {
                    McpLog.Warn("Could not find AssetPathUtility script in AssetDatabase");
                    return null;
                }

                string scriptPath = GetAssetPathFromGuid(guids[0], allowPackages: true);

                // Script is at: {packageRoot}/Editor/Helpers/AssetPathUtility.cs
                // Extract {packageRoot}
                int editorIndex = scriptPath.LastIndexOf("/Editor/", StringComparison.Ordinal);

                if (editorIndex >= 0)
                {
                    return scriptPath.Substring(0, editorIndex);
                }

                McpLog.Warn($"Could not determine package root from script path: {scriptPath}");
                return null;
            }
            catch (Exception ex)
            {
                McpLog.Error($"Failed to get package root path: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Reads and parses the package.json file for MCP for Unity.
        /// Handles both Package Manager (registry/local) and Asset Store installations.
        /// </summary>
        /// <returns>JObject containing package.json data, or null if not found or parse failed</returns>
        public static JObject GetPackageJson()
        {
            try
            {
                string packageRoot = GetMcpPackageRootPath();
                if (string.IsNullOrEmpty(packageRoot))
                {
                    return null;
                }

                string packageJsonPath = Path.Combine(packageRoot, "package.json");

                // Convert virtual asset path to file system path
                if (packageRoot.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase))
                {
                    // Package Manager install - must use PackageInfo.resolvedPath
                    // Virtual paths like "Packages/..." don't work with File.Exists()
                    // Registry packages live in Library/PackageCache/package@version/
                    var packageInfo = PackageInfo.FindForAssembly(typeof(AssetPathUtility).Assembly);
                    if (packageInfo != null && !string.IsNullOrEmpty(packageInfo.resolvedPath))
                    {
                        packageJsonPath = Path.Combine(packageInfo.resolvedPath, "package.json");
                    }
                    else
                    {
                        McpLog.Warn("Could not resolve Package Manager path for package.json");
                        return null;
                    }
                }
                else if (packageRoot.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                {
                    // Asset Store install - convert to absolute file system path
                    // Application.dataPath is the absolute path to the Assets folder
                    string relativePath = packageRoot.Substring("Assets/".Length);
                    packageJsonPath = Path.Combine(Application.dataPath, relativePath, "package.json");
                }

                if (!File.Exists(packageJsonPath))
                {
                    McpLog.Warn($"package.json not found at: {packageJsonPath}");
                    return null;
                }

                string json = File.ReadAllText(packageJsonPath);
                return JObject.Parse(json);
            }
            catch (Exception ex)
            {
                McpLog.Warn($"Failed to read or parse package.json: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Gets the package source for the MCP server (used with uvx --from).
        /// Checks for EditorPrefs override first (supports git URLs, file:// paths, etc.),
        /// then uses the immutable fork source declared in package.json.
        /// When the override is a local path, auto-corrects to the "Server" subdirectory
        /// if the path doesn't contain pyproject.toml but Server/pyproject.toml exists.
        /// </summary>
        /// <returns>Package source string for uvx --from argument</returns>
        public static string GetMcpServerPackageSource() => ResolveMcpServerPackageSource(persistCorrection: true);

        internal static string ResolveMcpServerPackageSource(bool persistCorrection)
        {
            // Check for override first (supports git URLs, file:// paths, local paths)
            string sourceOverride = EditorPrefs.GetString(EditorPrefKeys.GitUrlOverride, "");
            if (!string.IsNullOrEmpty(sourceOverride))
            {
                string resolved = ResolveLocalServerPath(sourceOverride);
                // Persist the corrected path so future reads are consistent
                if (persistCorrection && resolved != sourceOverride)
                {
                    EditorPrefs.SetString(EditorPrefKeys.GitUrlOverride, resolved);
                    McpLog.Info($"Auto-corrected server source override from '{sourceOverride}' to '{resolved}'");
                }
                return resolved;
            }

            return GetPinnedServerSource(GetPackageJson());
        }

        internal static string GetPinnedServerSource(JObject packageJson)
        {
            var token = packageJson?["mcpServerSource"];
            string source = token?.Type == JTokenType.String ? token.Value<string>() : null;
            return ValidatePinnedServerSource(source);
        }

        private static string ValidatePinnedServerSource(string source)
        {
            // Commit archives avoid Git for Windows checking out unrelated long repository paths.
            const string archivePrefix = "https://github.com/ykh09242/unity-mcp/archive/";
            bool isArchive = source != null && source.StartsWith(archivePrefix, StringComparison.Ordinal);
            string prefix = isArchive ? archivePrefix : "git+https://github.com/ykh09242/unity-mcp.git@";
            string suffix = isArchive ? ".zip#subdirectory=Server" : "#subdirectory=Server";
            bool valid =
                source != null
                && source.StartsWith(prefix, StringComparison.Ordinal)
                && source.EndsWith(suffix, StringComparison.Ordinal)
                && source.Length == prefix.Length + 40 + suffix.Length;
            if (valid)
            {
                for (int i = prefix.Length; i < prefix.Length + 40; i++)
                {
                    char c = source[i];
                    if (!(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f') && !(c >= 'A' && c <= 'F'))
                    {
                        valid = false;
                        break;
                    }
                }
            }
            if (!valid)
                throw new InvalidOperationException(
                    "package.json mcpServerSource must pin https://github.com/ykh09242/unity-mcp/archive/<40-hex-commit>.zip#subdirectory=Server or the equivalent full-commit Git source. Reinstall a valid fork package or set an explicit development server source override."
                );
            return source;
        }

        /// <summary>
        /// Validates and auto-corrects a local server source path to ensure it points to the
        /// directory containing pyproject.toml. If the path points to a parent directory
        /// (e.g. the repo root "unity-mcp") instead of the Python package directory ("Server"),
        /// this checks for a "Server" subdirectory with pyproject.toml and returns that path.
        /// Non-local paths (URLs, PyPI references) are returned unchanged.
        /// </summary>
        internal static string ResolveLocalServerPath(string path)
        {
            if (string.IsNullOrEmpty(path))
                return path;

            // Skip non-local paths (git URLs, PyPI package names, etc.)
            if (
                path.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("git+", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase)
            )
            {
                return path;
            }

            if (!path.Contains('/') && !path.Contains('\\') && !path.Contains(':'))
                return path;
            string local = path;
            if (path.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                if (
                    !Uri.TryCreate(path, UriKind.Absolute, out var uri)
                    || !uri.IsFile
                    || !uri.IsLoopback
                    || uri.IsUnc
                    || !string.IsNullOrEmpty(uri.Query)
                    || !string.IsNullOrEmpty(uri.Fragment)
                )
                    throw new ArgumentException("Use an absolute local file URI without a remote host, query or fragment.", nameof(path));
                local = uri.LocalPath;
            }
            if (
                !Path.IsPathFullyQualified(local)
                || local.StartsWith(@"\\", StringComparison.Ordinal)
                || (local.Length >= 2 && local[1] == ':' && (local.Length < 3 || (local[2] != '/' && local[2] != '\\')))
            )
                throw new ArgumentException("Use a fully qualified local server directory.", nameof(path));
            local = Path.GetFullPath(local).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!File.Exists(Path.Combine(local, "pyproject.toml")) && File.Exists(Path.Combine(local, "Server", "pyproject.toml")))
                local = Path.Combine(local, "Server");
            return local;
        }

        /// <summary>
        /// Deprecated: Use GetMcpServerPackageSource() instead.
        /// Kept for backwards compatibility.
        /// </summary>
        [System.Obsolete("Use GetMcpServerPackageSource() instead")]
        public static string GetMcpServerGitUrl() => GetMcpServerPackageSource();

        /// <summary>
        /// Gets structured uvx command parts for different client configurations
        /// </summary>
        /// <returns>Tuple containing (uvxPath, fromUrl, packageName)</returns>
        public static (string uvxPath, string fromUrl, string packageName) GetUvxCommandParts()
        {
            string uvxPath = MCPServiceLocator.Paths.GetUvxPath();
            if (string.IsNullOrEmpty(uvxPath))
                throw new UvxUnavailableException();
            string fromUrl = GetMcpServerPackageSource();
            string packageName = "mcp-for-unity";

            return (uvxPath, fromUrl, packageName);
        }

        internal sealed class UvxUnavailableException : InvalidOperationException
        {
            internal UvxUnavailableException()
                : base(PathResolverService.UvxUnavailableMessage) { }
        }

        /// <summary>
        /// Builds the uvx Python requirement and package source arguments for the MCP server.
        /// Uses the pinned fork source or an explicit development override for all transports.
        /// NOTE: This overload reads from EditorPrefs/cache and MUST be called from the main thread.
        /// For background threads, use the overload that accepts pre-captured parameters.
        /// </summary>
        /// <param name="quoteFromPath">Whether to quote the --from path (needed for command-line strings, not for arg lists)</param>
        /// <returns>The --python requirement and --from package source arguments</returns>
        public static string GetBetaServerFromArgs(bool quoteFromPath = false)
        {
            return FormatServerFromArgs(GetMcpServerPackageSource(), quoteFromPath);
        }

        /// <summary>
        /// Thread-safe overload that accepts pre-captured values.
        /// Use this when calling from background threads.
        /// </summary>
        /// <param name="gitUrlOverride">Pre-captured value from EditorPrefs GitUrlOverride</param>
        /// <param name="packageSource">Pre-captured value from GetMcpServerPackageSource()</param>
        /// <param name="quoteFromPath">Whether to quote the --from path</param>
        public static string GetBetaServerFromArgs(string gitUrlOverride, string packageSource, bool quoteFromPath = false)
        {
            return FormatServerFromArgs(GetEffectiveServerSource(gitUrlOverride, packageSource), quoteFromPath);
        }

        private static string FormatServerFromArgs(string source, bool quoteFromPath)
        {
            string fromValue = quoteFromPath ? $"\"{source}\"" : source;
            return $"--python \">=3.11\" --from {fromValue}" + (IsLocalServerSource(source) ? $" --with-editable {fromValue}" : "");
        }

        // Custom executable names are treated as uvx-compatible wrappers.
        internal static bool IsUvExecutable(string executable)
        {
            if (string.IsNullOrWhiteSpace(executable))
                return false;
            string name = executable.Replace('\\', '/');
            name = name.Substring(name.LastIndexOf('/') + 1);
            return string.Equals(name, "uv", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "uv.exe", StringComparison.OrdinalIgnoreCase);
        }

        internal static List<string> UvxArgumentPrefix(string executable) =>
            IsUvExecutable(executable) ? new List<string> { "tool", "run" } : new List<string>();

        /// <summary>
        /// Builds the uvx Python requirement and package source arguments as a list (for JSON config builders).
        /// Priority: explicit development override > pinned fork source.
        /// NOTE: This overload reads from EditorPrefs/cache and MUST be called from the main thread.
        /// For background threads, use the overload that accepts pre-captured parameters.
        /// </summary>
        /// <returns>List of arguments to add to uvx command</returns>
        public static System.Collections.Generic.IList<string> GetBetaServerFromArgsList()
        {
            return FormatServerFromArgsList(GetMcpServerPackageSource());
        }

        /// <summary>
        /// Thread-safe overload that accepts pre-captured values.
        /// Use this when calling from background threads.
        /// </summary>
        /// <param name="gitUrlOverride">Pre-captured value from EditorPrefs GitUrlOverride</param>
        /// <param name="packageSource">Pre-captured value from GetMcpServerPackageSource()</param>
        public static System.Collections.Generic.IList<string> GetBetaServerFromArgsList(string gitUrlOverride, string packageSource)
        {
            return FormatServerFromArgsList(GetEffectiveServerSource(gitUrlOverride, packageSource));
        }

        private static System.Collections.Generic.IList<string> FormatServerFromArgsList(string source)
        {
            var args = new List<string> { "--python", ">=3.11", "--from", source };
            if (IsLocalServerSource(source))
                args.AddRange(new[] { "--with-editable", source });
            return args;
        }

        private static string GetEffectiveServerSource(string sourceOverride, string packageSource)
        {
            return !string.IsNullOrEmpty(sourceOverride) ? ResolveLocalServerPath(sourceOverride) : ValidatePinnedServerSource(packageSource);
        }

        /// <summary>
        /// Determines whether uvx should use --no-cache --refresh flags.
        /// Only the explicit refresh preference disables persistent caching. Local sources use editable installations.
        /// Note: --reinstall is not supported by uvx and will cause a warning.
        /// </summary>
        public static bool ShouldForceUvxRefresh()
        {
            bool devForceRefresh = false;
            try
            {
                devForceRefresh = EditorPrefs.GetBool(EditorPrefKeys.DevModeForceServerRefresh, false);
            }
            catch { }

            return devForceRefresh;
        }

        private static readonly UvxOfflineProbe OfflineProbe = new(
            (executable, arguments) => ExecPath.TryRun(executable, arguments, null, out _, out _, timeoutMs: 3000)
        );

        /// <summary>Returns a cached probe result immediately; cold probes run off the editor thread.</summary>
        public static bool ShouldUseUvxOffline() => !ShouldForceUvxRefresh() && GetCachedOfflineProbeResult();

        private static bool GetCachedOfflineProbeResult()
        {
            string source = GetMcpServerPackageSource();
            // Editable source freshness and dependency metadata must be resolved by uv at each launch.
            if (IsLocalServerSource(source))
                return false;
            return OfflineProbe.GetCachedOrSchedule(MCPServiceLocator.Paths.GetUvxPath(), FormatServerFromArgs(source, true));
        }

        internal static async System.Threading.Tasks.Task<string> GetUvxDevFlagsAsync(
            string executable,
            string source,
            bool forceRefresh,
            System.Threading.CancellationToken cancellationToken
        )
        {
            bool offline =
                !forceRefresh
                && !IsLocalServerSource(source)
                && await OfflineProbe.ProbeAsync(executable, FormatServerFromArgs(source, true), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return GetUvxDevFlags(forceRefresh, offline);
        }

        /// <summary>
        /// Returns the uvx dev-mode flags as a single string for command-line builders.
        /// Returns "--no-cache --refresh " if force refresh is enabled,
        /// "--offline " if the cache is warm, or string.Empty otherwise.
        /// Must be called on the main thread (reads EditorPrefs).
        /// </summary>
        public static string GetUvxDevFlags()
        {
            bool forceRefresh = ShouldForceUvxRefresh();
            return GetUvxDevFlags(forceRefresh, !forceRefresh && GetCachedOfflineProbeResult());
        }

        /// <summary>
        /// Returns the uvx dev-mode flags from pre-captured bool values.
        /// Use this overload when values were captured on the main thread for background use.
        /// </summary>
        public static string GetUvxDevFlags(bool forceRefresh, bool useOffline)
        {
            if (forceRefresh)
                return "--no-cache --refresh ";
            if (useOffline)
                return "--offline ";
            return string.Empty;
        }

        /// <summary>
        /// Returns the uvx dev-mode flags as a list of individual arguments.
        /// Suitable for callers that build argument lists (ConfigJsonBuilder, CodexConfigHelper).
        /// Must be called on the main thread (reads EditorPrefs).
        /// </summary>
        public static IReadOnlyList<string> GetUvxDevFlagsList()
        {
            bool forceRefresh = ShouldForceUvxRefresh();
            if (forceRefresh)
                return new[] { "--no-cache", "--refresh" };
            if (GetCachedOfflineProbeResult())
                return new[] { "--offline" };
            return Array.Empty<string>();
        }

        /// <summary>
        /// Returns true if the server URL is a local path (file:// or absolute path).
        /// </summary>
        public static bool IsLocalServerPath() => IsLocalServerSource(GetMcpServerPackageSource());

        internal static bool IsLocalServerSource(string fromUrl)
        {
            if (string.IsNullOrEmpty(fromUrl))
                return false;

            try
            {
                return Path.IsPathFullyQualified(ResolveLocalServerPath(fromUrl));
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        /// <summary>
        /// Gets the local server path if GitUrlOverride points to a local directory.
        /// Returns null if not using a local path.
        /// </summary>
        public static string GetLocalServerPath()
        {
            string fromUrl = GetMcpServerPackageSource();
            if (!IsLocalServerSource(fromUrl))
                return null;

            return ResolveLocalServerPath(fromUrl);
        }

        /// <summary>
        /// Retained for compatibility. Configuring or starting a server must not delete a caller-owned source tree.
        /// Package freshness is handled by uv's build cache, not recursive source-directory cleanup.
        /// </summary>
        public static bool CleanLocalServerBuildArtifacts()
        {
            return false;
        }

        /// <summary>
        /// Gets the package version from package.json
        /// </summary>
        /// <returns>Version string, or "unknown" if not found</returns>
        public static string GetPackageVersion()
        {
            try
            {
                var packageJson = GetPackageJson();
                if (packageJson == null)
                {
                    return "unknown";
                }

                string version = packageJson["version"]?.ToString();
                return string.IsNullOrEmpty(version) ? "unknown" : version;
            }
            catch (Exception ex)
            {
                McpLog.Warn($"Failed to get package version: {ex.Message}");
                return "unknown";
            }
        }

        /// <summary>
        /// Returns true if the installed package version is a prerelease (beta, alpha, rc, etc.).
        /// Used to auto-enable beta server mode for beta package users.
        /// </summary>
        public static bool IsPreReleaseVersion()
        {
            try
            {
                string version = GetPackageVersion();
                if (string.IsNullOrEmpty(version) || version == "unknown")
                    return false;

                return IsSemVerPreRelease(version);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsSemVerPreRelease(string version)
        {
            if (string.IsNullOrEmpty(version))
                return false;

            // Common semver prerelease indicators:
            // e.g., "9.3.0-beta.1", "9.3.0-alpha", "9.3.0-rc.2", "9.3.0-preview"
            return version.Contains("-beta", StringComparison.OrdinalIgnoreCase)
                || version.Contains("-alpha", StringComparison.OrdinalIgnoreCase)
                || version.Contains("-rc", StringComparison.OrdinalIgnoreCase)
                || version.Contains("-preview", StringComparison.OrdinalIgnoreCase)
                || version.Contains("-pre", StringComparison.OrdinalIgnoreCase);
        }
    }
}

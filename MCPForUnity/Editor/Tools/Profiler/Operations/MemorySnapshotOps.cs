using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Tools.Profiler
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal static class MemorySnapshotOps
    {
        private static readonly Type MemoryProfilerType = Type.GetType("Unity.Profiling.Memory.MemoryProfiler, UnityEngine.CoreModule")
            ?? Type.GetType("UnityEngine.Profiling.Memory.Experimental.MemoryProfiler, UnityEngine.CoreModule")
            ?? Type.GetType("Unity.MemoryProfiler.MemoryProfiler, Unity.MemoryProfiler.Editor");

        private static bool HasPackage => MemoryProfilerType != null;

        internal static string DefaultSnapshotName(DateTime now) =>
            $"snapshot_{now.ToString("yyyyMMdd_HHmmss", System.Globalization.CultureInfo.InvariantCulture)}_{Guid.NewGuid():N}.snap";

        internal static async Task<object> TakeSnapshotAsync(JObject @params)
        {
            double timeoutSeconds;
            try
            {
                timeoutSeconds = OperationTimeouts.ReadSeconds(@params, 300);
            }
            catch (ArgumentException error)
            {
                return new ErrorResponse(error.Message);
            }
            var elapsed = Stopwatch.StartNew();
            var p = new ToolParams(@params);
            if (!ProfilerPathUtility.TryResolve(p, "snapshot_path", false, false, out string snapshotPath, out var pathError))
                return pathError;
            bool defaultPath = snapshotPath == null;
            if (defaultPath)
            {
                string dir = Path.Combine(Application.temporaryCachePath, "MemoryCaptures");
                try
                {
                    snapshotPath = ProfilerPathUtility.Resolve(Path.Combine(dir, DefaultSnapshotName(DateTime.Now)));
                }
                catch (Exception ex)
                {
                    return new ErrorResponse($"Invalid 'snapshot_path': {ex.Message}");
                }
            }
            else if (!Directory.Exists(Path.GetDirectoryName(snapshotPath)))
                return new ErrorResponse("Invalid 'snapshot_path': parent directory does not exist.");

            if (!string.Equals(Path.GetExtension(snapshotPath), ".snap", StringComparison.OrdinalIgnoreCase))
                return new ErrorResponse("The snapshot_path must end in .snap.");
            if (File.Exists(snapshotPath))
                return new ErrorResponse("The snapshot_path already exists. Choose a new destination.");

            if (!HasPackage)
                return PackageMissingError();

            var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            OutputFolderScope folders = null;

            try
            {
                var debugScreenCaptureType = Type.GetType("Unity.Profiling.DebugScreenCapture, UnityEngine.CoreModule")
                    ?? Type.GetType("UnityEngine.Profiling.Experimental.DebugScreenCapture, UnityEngine.CoreModule")
                    ?? Type.GetType("Unity.Profiling.Memory.Experimental.DebugScreenCapture, Unity.MemoryProfiler.Editor");
                var captureFlagsType = Type.GetType("Unity.Profiling.Memory.CaptureFlags, UnityEngine.CoreModule")
                    ?? Type.GetType("UnityEngine.Profiling.Memory.Experimental.CaptureFlags, UnityEngine.CoreModule");

                System.Reflection.MethodInfo takeMethod = null;

                if (debugScreenCaptureType != null && captureFlagsType != null)
                {
                    var screenshotCallbackType = typeof(Action<,,>).MakeGenericType(typeof(string), typeof(bool), debugScreenCaptureType);
                    takeMethod = MemoryProfilerType.GetMethod(
                        "TakeSnapshot",
                        new[] { typeof(string), typeof(Action<string, bool>), screenshotCallbackType, captureFlagsType }
                    );
                }

                if (takeMethod == null && captureFlagsType != null)
                {
                    takeMethod = MemoryProfilerType.GetMethod("TakeSnapshot", new[] { typeof(string), typeof(Action<string, bool>), captureFlagsType });
                }

                if (takeMethod == null && debugScreenCaptureType != null)
                {
                    var screenshotCallbackType = typeof(Action<,,>).MakeGenericType(typeof(string), typeof(bool), debugScreenCaptureType);
                    takeMethod = MemoryProfilerType.GetMethod(
                        "TakeSnapshot",
                        new[] { typeof(string), typeof(Action<string, bool>), screenshotCallbackType, typeof(uint) }
                    );
                }

                if (takeMethod == null)
                {
                    takeMethod = MemoryProfilerType.GetMethod("TakeSnapshot", new[] { typeof(string), typeof(Action<string, bool>) });
                }

                if (takeMethod == null)
                    return new ErrorResponse("Could not find TakeSnapshot method on MemoryProfiler. API may have changed.");

                var takeMethodParams = takeMethod.GetParameters();
                int paramCount = takeMethodParams.Length;
                if (
                    !(paramCount == 4 && (takeMethodParams[3].ParameterType == captureFlagsType || takeMethodParams[3].ParameterType == typeof(uint)))
                    && !(paramCount == 3 && takeMethodParams[2].ParameterType == captureFlagsType)
                    && paramCount != 2
                )
                    return new ErrorResponse($"TakeSnapshot has unexpected {paramCount} parameters. API may have changed.");

                if (defaultPath)
                {
                    folders = new OutputFolderScope(Application.temporaryCachePath);
                    folders.EnsureParentDirectory(snapshotPath);
                }
                snapshotPath = ProfilerPathUtility.Resolve(snapshotPath);
                if (File.Exists(snapshotPath))
                    throw new IOException("The snapshot_path already exists. Choose a new destination.");
                Action<string, bool> callback = (path, result) =>
                {
                    if (result)
                        folders?.Complete();
                    folders?.Dispose();
                    CompleteSnapshot(tcs, path, result);
                };

                if (paramCount == 4 && takeMethodParams[3].ParameterType == captureFlagsType)
                    takeMethod.Invoke(null, new object[] { snapshotPath, callback, null, GetCaptureFlagsDefault(takeMethodParams[3]) });
                else if (paramCount == 3 && takeMethodParams[2].ParameterType == captureFlagsType)
                    takeMethod.Invoke(null, new object[] { snapshotPath, callback, GetCaptureFlagsDefault(takeMethodParams[2]) });
                else if (paramCount == 4 && takeMethodParams[3].ParameterType == typeof(uint))
                    takeMethod.Invoke(null, new object[] { snapshotPath, callback, null, GetCaptureFlagsDefault(takeMethodParams[3]) });
                else
                    takeMethod.Invoke(null, new object[] { snapshotPath, callback });
            }
            catch (Exception ex)
            {
                folders?.Dispose();
                return new ErrorResponse($"Failed to take snapshot: {ex.Message}");
            }

            return await ObserveSnapshotAsync(tcs.Task, TimeSpan.FromSeconds(Math.Max(0, timeoutSeconds - elapsed.Elapsed.TotalSeconds)), snapshotPath);
        }

        internal static async Task<object> ObserveSnapshotAsync(Task<object> completion, TimeSpan budget, string snapshotPath)
        {
            if (completion.IsCompleted)
                return await completion;
            using var cancellation = new CancellationTokenSource();
            try
            {
                var timeout = Task.Delay(budget, cancellation.Token);
                if (await Task.WhenAny(completion, timeout) == completion)
                    return await completion;
                // Observation ending cannot cancel Unity's native writer. Its callback
                // retains folder ownership; never dispose active output here.
                return new ErrorResponse(
                    "Snapshot observation timed out; capture may still be running. Inspect snapshot_path before retrying.",
                    new { reason = "outcome_unknown", snapshot_path = snapshotPath }
                );
            }
            finally
            {
                cancellation.Cancel();
            }
        }

        private static object GetCaptureFlagsDefault(System.Reflection.ParameterInfo parameter)
        {
            if (parameter.HasDefaultValue)
                return parameter.DefaultValue;

            // Preserve the existing fallback for signatures without an optional default.
            return parameter.ParameterType == typeof(uint) ? (object)0u : Enum.ToObject(parameter.ParameterType, 0);
        }

        private static void CompleteSnapshot(TaskCompletionSource<object> completion, string path, bool result)
        {
            try
            {
                if (result)
                {
                    var fi = new FileInfo(path);
                    long size = fi.Exists ? fi.Length : 0;
                    completion.TrySetResult(
                        new SuccessResponse(
                            "Memory snapshot captured.",
                            new
                            {
                                path,
                                size_bytes = size,
                                size_mb = Math.Round(size / (1024.0 * 1024.0), 2),
                            }
                        )
                    );
                }
                else
                {
                    completion.TrySetResult(new ErrorResponse($"Snapshot capture failed for path: {path}"));
                }
            }
            catch (Exception ex)
            {
                completion.TrySetResult(new ErrorResponse($"Failed to read snapshot metadata: {ex.Message}"));
            }
        }

        private sealed class SnapshotListing : IDisposable
        {
            internal readonly List<string> Dirs;
            internal int DirectoryIndex;
            internal IEnumerator<string> Entries;
            internal JObject Pending;
            internal DateTime Expires;

            internal SnapshotListing(List<string> dirs)
            {
                Dirs = dirs;
            }

            public void Dispose()
            {
                Entries?.Dispose();
                Entries = null;
            }
        }

        private static readonly Dictionary<string, SnapshotListing> SnapshotListings = new Dictionary<string, SnapshotListing>();
        private const int SnapshotListingCapacity = 8;
        private const int SnapshotEntryBudget = 256;
        private const int SnapshotBytesBudget = 48 * 1024;

        private static void DisposeSnapshotListings()
        {
            foreach (var listing in SnapshotListings.Values)
                listing.Dispose();
            SnapshotListings.Clear();
            EditorApplication.update -= CleanupSnapshotListings;
            AssemblyReloadEvents.beforeAssemblyReload -= DisposeSnapshotListings;
        }

        private static void CleanupSnapshotListings()
        {
            var expired = new List<string>();
            foreach (var item in SnapshotListings)
                if (item.Value.Expires <= DateTime.UtcNow)
                    expired.Add(item.Key);
            foreach (string key in expired)
            {
                SnapshotListings[key].Dispose();
                SnapshotListings.Remove(key);
            }
            if (SnapshotListings.Count == 0)
            {
                EditorApplication.update -= CleanupSnapshotListings;
                AssemblyReloadEvents.beforeAssemblyReload -= DisposeSnapshotListings;
            }
        }

        internal static object ListSnapshots(JObject @params)
        {
            int limit = MemoryAnalysisParams.Integer(@params, "snapshot_limit", 1, 128, 64);
            var p = new ToolParams(@params);
            JToken cursorToken = @params["snapshot_cursor"];
            if (
                cursorToken != null
                && cursorToken.Type != JTokenType.Null
                && (cursorToken.Type != JTokenType.String || cursorToken.Value<string>().Length != 32)
            )
                throw new ArgumentException("snapshot_cursor must be a returned cursor.");
            string cursor = cursorToken?.Value<string>();
            CleanupSnapshotListings();
            SnapshotListing listing;
            if (cursor != null)
            {
                if (p.Get("search_path") != null)
                    throw new ArgumentException("Omit search_path when continuing a snapshot listing.");
                if (!SnapshotListings.TryGetValue(cursor, out listing))
                    return new ErrorResponse("Snapshot cursor is invalid or expired; start a new listing.");
                SnapshotListings.Remove(cursor);
            }
            else
            {
                if (!ProfilerPathUtility.TryResolve(p, "search_path", false, true, out string searchPath, out var pathError))
                    return pathError;
                var dirs = new List<string>();
                if (!string.IsNullOrEmpty(searchPath))
                    dirs.Add(searchPath);
                else
                {
                    dirs.Add(Path.Combine(Application.temporaryCachePath, "MemoryCaptures"));
                    dirs.Add(Path.Combine(Path.GetDirectoryName(Application.dataPath), "MemoryCaptures"));
                }
                for (int i = 0; i < dirs.Count; i++)
                    dirs[i] = ProfilerPathUtility.Resolve(dirs[i]);
                if (Encoding.UTF8.GetByteCount(JsonConvert.SerializeObject(dirs)) > 8192)
                    return new ErrorResponse("Snapshot search paths exceed the response size limit.");
                listing = new SnapshotListing(dirs);
            }
            var snapshots = new JArray();
            int bytes = 0;
            int visited = 0;
            bool complete = false;
            try
            {
                while (snapshots.Count < limit && visited < SnapshotEntryBudget)
                {
                    if (listing.Pending == null)
                    {
                        if (listing.Entries == null)
                        {
                            if (listing.DirectoryIndex == listing.Dirs.Count)
                            {
                                complete = true;
                                break;
                            }
                            string dir = listing.Dirs[listing.DirectoryIndex++];
                            if (!Directory.Exists(dir))
                                continue;
                            listing.Entries = Directory.EnumerateFileSystemEntries(dir).GetEnumerator();
                        }
                        if (!listing.Entries.MoveNext())
                        {
                            listing.Dispose();
                            continue;
                        }
                        visited++;
                        string file = listing.Entries.Current;
                        if (!string.Equals(Path.GetExtension(file), ".snap", StringComparison.OrdinalIgnoreCase))
                            continue;
                        var fi = new FileInfo(ProfilerPathUtility.Resolve(file));
                        if ((fi.Attributes & FileAttributes.Directory) != 0)
                            continue;
                        listing.Pending = JObject.FromObject(
                            new
                            {
                                path = fi.FullName,
                                size_bytes = fi.Length,
                                size_mb = Math.Round(fi.Length / (1024.0 * 1024.0), 2),
                                created = fi.CreationTimeUtc.ToString("o"),
                            }
                        );
                    }
                    int rowBytes = Encoding.UTF8.GetByteCount(listing.Pending.ToString(Formatting.None)) + 1;
                    if (rowBytes > SnapshotBytesBudget)
                        throw new ArgumentException("A snapshot path exceeds the response size limit.");
                    if (bytes + rowBytes > SnapshotBytesBudget)
                        break;
                    snapshots.Add(listing.Pending);
                    listing.Pending = null;
                    bytes += rowBytes;
                }
            }
            catch (Exception ex)
            {
                listing.Dispose();
                return new ErrorResponse($"Invalid 'search_path': {ex.Message}");
            }
            string nextCursor = null;
            if (complete)
                listing.Dispose();
            else
            {
                if (SnapshotListings.Count >= SnapshotListingCapacity)
                {
                    listing.Dispose();
                    return new ErrorResponse("Too many active snapshot listings; retry after they expire.");
                }
                nextCursor = Guid.NewGuid().ToString("N");
                listing.Expires = DateTime.UtcNow.AddMinutes(2);
                SnapshotListings.Add(nextCursor, listing);
                EditorApplication.update -= CleanupSnapshotListings;
                EditorApplication.update += CleanupSnapshotListings;
                AssemblyReloadEvents.beforeAssemblyReload -= DisposeSnapshotListings;
                AssemblyReloadEvents.beforeAssemblyReload += DisposeSnapshotListings;
            }
            return new SuccessResponse(
                $"Found {snapshots.Count} snapshot(s).",
                new
                {
                    snapshots,
                    searched_dirs = listing.Dirs,
                    next_cursor = nextCursor,
                }
            );
        }

        internal static object CompareSnapshots(JObject @params)
        {
            var p = new ToolParams(@params);
            if (!ProfilerPathUtility.TryResolve(p, "snapshot_a", true, false, out string pathA, out var pathAError))
                return pathAError;
            if (!ProfilerPathUtility.TryResolve(p, "snapshot_b", true, false, out string pathB, out var pathBError))
                return pathBError;

            if (!File.Exists(pathA))
                return new ErrorResponse($"Snapshot file not found: {pathA}");
            if (!File.Exists(pathB))
                return new ErrorResponse($"Snapshot file not found: {pathB}");

            var fiA = new FileInfo(pathA);
            var fiB = new FileInfo(pathB);

            return new SuccessResponse(
                "Snapshot comparison (file-level metadata).",
                new
                {
                    snapshot_a = new
                    {
                        path = fiA.FullName,
                        size_bytes = fiA.Length,
                        size_mb = Math.Round(fiA.Length / (1024.0 * 1024.0), 2),
                        created = fiA.CreationTimeUtc.ToString("o"),
                    },
                    snapshot_b = new
                    {
                        path = fiB.FullName,
                        size_bytes = fiB.Length,
                        size_mb = Math.Round(fiB.Length / (1024.0 * 1024.0), 2),
                        created = fiB.CreationTimeUtc.ToString("o"),
                    },
                    delta = new
                    {
                        size_delta_bytes = fiB.Length - fiA.Length,
                        size_delta_mb = Math.Round((fiB.Length - fiA.Length) / (1024.0 * 1024.0), 2),
                        time_delta_seconds = (fiB.CreationTimeUtc - fiA.CreationTimeUtc).TotalSeconds,
                    },
                    note = "For detailed object-level comparison, open both snapshots in the Memory Profiler window.",
                }
            );
        }

        private static ErrorResponse PackageMissingError()
        {
            return new ErrorResponse(
                "Package com.unity.memoryprofiler is required. "
                    + "Install via Package Manager or: manage_packages action=add_package package_id=com.unity.memoryprofiler"
            );
        }
    }

    internal static class ProfilerPathUtility
    {
        internal static bool TryResolve(ToolParams parameters, string key, bool required, bool directory, out string path, out ErrorResponse error)
        {
            path = null;
            error = null;
            var token = parameters.GetRaw(key);
            if (token == null || token.Type == JTokenType.Null || (token.Type == JTokenType.String && token.Value<string>() == ""))
            {
                if (!required)
                    return true;
                error = new ErrorResponse($"'{key}' parameter is required.");
                return false;
            }
            try
            {
                if (token.Type != JTokenType.String)
                    throw new ArgumentException("Path must be a string.");
                path = Resolve(token.Value<string>());
                if (directory && File.Exists(path))
                    throw new ArgumentException("Path must name a directory.");
                if (!directory && (Directory.Exists(path) || string.IsNullOrEmpty(Path.GetFileName(path))))
                    throw new ArgumentException("Path must name a file.");
                return true;
            }
            catch (Exception ex)
            {
                error = new ErrorResponse($"Invalid '{key}': {ex.Message}");
                return false;
            }
        }

        internal static string Resolve(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("Path must not be blank.");
            foreach (char character in path)
                if (char.IsControl(character) || "*?\"<>|".IndexOf(character) >= 0)
                    throw new ArgumentException("Path contains an invalid character.");
            string normalized = path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
            foreach (string part in normalized.Split(Path.DirectorySeparatorChar))
            {
                if (part == "..")
                    throw new InvalidOperationException("Parent traversal is not permitted.");
                if (Path.DirectorySeparatorChar != '\\' || part.Length == 0 || part == ".")
                    continue;
                if (part.EndsWith(".", StringComparison.Ordinal) || part.EndsWith(" ", StringComparison.Ordinal))
                    throw new ArgumentException("Windows path components must not end in a dot or space.");
                string name = part.Split('.')[0].ToUpperInvariant();
                if (
                    name == "CON"
                    || name == "PRN"
                    || name == "AUX"
                    || name == "NUL"
                    || (
                        name.Length == 4
                        && (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal))
                        && name[3] >= '1'
                        && name[3] <= '9'
                    )
                )
                    throw new ArgumentException("Windows device names are not permitted.");
            }
            int colon = normalized.IndexOf(':');
            if (
                colon >= 0
                && !(
                    Path.DirectorySeparatorChar == '\\'
                    && colon == 1
                    && char.IsLetter(normalized[0])
                    && normalized.Length > 2
                    && normalized[2] == '\\'
                    && normalized.LastIndexOf(':') == colon
                )
            )
                throw new ArgumentException("Drive-relative paths and alternate data streams are not permitted.");

            string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            string fullPath = Path.GetFullPath(Path.Combine(projectRoot, normalized));
            var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string root =
                fullPath.Equals(projectRoot, comparison) || fullPath.StartsWith(projectRoot + Path.DirectorySeparatorChar, comparison)
                    ? projectRoot
                    : Path.GetFullPath(Application.temporaryCachePath);
            return SafePathUtility.ResolveWithinRoot(root, fullPath);
        }
    }
}

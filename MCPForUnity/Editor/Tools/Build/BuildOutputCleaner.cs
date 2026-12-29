using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Runtime.Helpers;

namespace MCPForUnity.Editor.Tools.Build
{
    /// <summary>Bounded cleanup of explicit build outputs, never project source directories.</summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal static class BuildOutputCleaner
    {
        internal const int MaxEntries = 250000;
        private const int MaxDepth = 64;
        private const int MaxPreviewEntries = 100;
        private const int MaxScanMilliseconds = 120000;
        private const int SliceMilliseconds = 5;
        internal static bool Busy { get; private set; }

        // Task.Yield can wait for the next player-loop synchronization pass
        // in edit mode. Use exactly one Editor update between slices.
        private static Task NextUpdate()
        {
            var next = new TaskCompletionSource<bool>();
            void Resume()
            {
                UnityEditor.EditorApplication.update -= Resume;
                next.SetResult(true);
            }
            UnityEditor.EditorApplication.update += Resume;
            UnityEditor.EditorApplication.QueuePlayerLoopUpdate();
            return next.Task;
        }

        internal static object Clean(string projectRoot, string outputPath, bool dryRun, bool buildActive = false, int maxEntries = MaxEntries) =>
            CleanAsync(projectRoot, outputPath, dryRun, () => buildActive, CancellationToken.None, false, maxEntries).GetAwaiter().GetResult();

        internal static async Task<object> CleanAsync(
            string projectRoot,
            string outputPath,
            bool dryRun,
            Func<bool> buildActive,
            CancellationToken token,
            bool cooperative,
            int maxEntries = MaxEntries
        )
        {
            if (Busy)
                return new ErrorResponse("Build-output cleanup is in progress.");
            Busy = true;
            try
            {
                return await Run(projectRoot, outputPath, dryRun, buildActive, token, cooperative, maxEntries);
            }
            finally
            {
                Busy = false;
            }
        }

        private static async Task<object> Run(
            string projectRoot,
            string outputPath,
            bool dryRun,
            Func<bool> buildActive,
            CancellationToken token,
            bool cooperative,
            int maxEntries
        )
        {
            if (maxEntries < 1 || maxEntries > MaxEntries)
                throw new ArgumentOutOfRangeException(nameof(maxEntries));
            if (buildActive())
                return new ErrorResponse("Cannot clean build outputs while a build is pending or running.");
            if (string.IsNullOrWhiteSpace(outputPath))
                return new ErrorResponse("'output_path' is required for clean_output; choose an explicit descendant of Builds/.");

            try
            {
                string root = Path.GetFullPath(projectRoot);
                if (root.Length > Path.GetPathRoot(root).Length)
                    root = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string builds = Path.Combine(root, "Builds");
                string requested = outputPath.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                // Reject ambiguous components before normalization, including Windows ADS and
                // trailing-dot/space aliases. Traversal is unnecessary for an explicit output.
                string components = Path.IsPathRooted(requested) ? requested.Substring(Path.GetPathRoot(requested).Length) : requested;
                foreach (string part in components.Split(Path.DirectorySeparatorChar))
                {
                    if (
                        part == "."
                        || part == ".."
                        || part.EndsWith(".", StringComparison.Ordinal)
                        || part.EndsWith(" ", StringComparison.Ordinal)
                        || part.IndexOfAny(new[] { ':', '*', '?', '\0' }) >= 0
                    )
                        throw new InvalidOperationException("'output_path' contains an unsafe or ambiguous path component.");
                }

                string target = SafePathUtility
                    .ResolveWithinRoot(builds, Path.GetFullPath(Path.Combine(root, requested)))
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (target.Equals(builds, comparison))
                    throw new InvalidOperationException("Choose a descendant of Builds/; the Builds root itself cannot be cleaned.");
                // Also inspect ancestors of the permitted root, so a linked project or Builds
                // parent cannot make a lexically contained selection escape its real location.
                SafePathUtility.ResolveWithinRoot(Path.GetPathRoot(root), target);

                // A preview only needs counters and the bounded sample. Never retain
                // every filename or allocate a destructive inventory for it.
                int fileCount = 0;
                var files = dryRun ? null : new List<(string path, long length, DateTime modified, (ulong, ulong, long, long) identity)>();
                string volume = Path.GetPathRoot(root);
                var folders = new SafePathUtility.SearchFolders();
                var slice = Stopwatch.StartNew();
                void Resume()
                {
                    if (token.IsCancellationRequested)
                        throw new InvalidOperationException("Build-output cleanup cancelled.");
                    if (buildActive())
                        throw new InvalidOperationException("A build started during output cleanup.");
                    folders = new SafePathUtility.SearchFolders();
                    slice.Restart();
                }
                Resume();
                var directories = new List<(string path, int depth, (ulong, ulong, long, long) revision)>();
                var preview = new List<string>();
                long bytes = 0;
                int entries = 0;
                var timer = Stopwatch.StartNew();
                void CheckTime()
                {
                    if (timer.ElapsedMilliseconds > MaxScanMilliseconds)
                        throw new InvalidOperationException("Build-output scan exceeded the 120-second budget; select a smaller output subtree.");
                }
                void Observe(string path, int depth, FileSystemInfo entry)
                {
                    CheckTime();
                    if (depth > MaxDepth || ++entries > maxEntries)
                        throw new InvalidOperationException(
                            $"Build-output cleanup is limited to {maxEntries} entries and {MaxDepth} directory levels; select a smaller output subtree."
                        );
                    // target was checked from the volume and each enumerated parent
                    // is checked before traversal and again on every resumption.
                    var attributes = entry.Attributes;
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidOperationException("Build outputs containing symbolic links or junctions cannot be cleaned.");
                    if (preview.Count < MaxPreviewEntries)
                        preview.Add(Relative(root, path));
                    if ((attributes & FileAttributes.Directory) != 0)
                        directories.Add((path, depth, dryRun ? default : FileRevision.Require(path, true)));
                    else
                    {
                        if (!dryRun && (attributes & FileAttributes.ReadOnly) != 0)
                            throw new InvalidOperationException("Build output contains read-only files; no files were deleted.");
                        fileCount++;
                        var info = entry as FileInfo ?? new FileInfo(path);
                        long length = info.Length;
                        if (!dryRun)
                            files.Add((path, length, info.LastWriteTimeUtc, FileRevision.Require(path)));
                        bytes += length;
                    }
                }
                bool exists = File.Exists(target) || Directory.Exists(target);
                if (exists)
                    Observe(target, 0, new FileInfo(target));
                for (int i = 0; i < directories.Count; i++)
                {
                    var current = directories[i];
                    void CheckDirectory()
                    {
                        CheckTime();
                        SafePathUtility.ResolveForRead(volume, current.path, folders);
                        if (!dryRun && FileRevision.Require(current.path, true) != current.revision)
                            throw new InvalidOperationException("Build output directory changed during the scan.");
                    }
                    CheckDirectory();
                    // Capture identity on discovery. Do not queue an unverified path across a yield.
                    foreach (var child in new DirectoryInfo(current.path).EnumerateFileSystemInfos())
                    {
                        string childPath = child.FullName;
                        if (!string.Equals(Path.GetDirectoryName(childPath), current.path, StringComparison.Ordinal))
                            throw new IOException("Build output changed directory during enumeration.");
                        Observe(childPath, current.depth + 1, child);
                        if (cooperative && slice.ElapsedMilliseconds >= SliceMilliseconds)
                        {
                            await NextUpdate();
                            Resume();
                            CheckDirectory();
                        }
                    }
                    if (cooperative && slice.ElapsedMilliseconds >= SliceMilliseconds)
                    {
                        await NextUpdate();
                        Resume();
                    }
                    CheckDirectory();
                }
                CheckTime();

                int deleted = 0;
                if (!dryRun)
                {
                    // Revalidate immediately before each operation. Never use recursive delete:
                    // newly added entries fail an empty-directory delete instead of being swept up.
                    try
                    {
                        // Cache only path strings. Recheck the entire ancestor chain
                        // from the volume before each deletion, even within one slice.
                        var ancestors = new Stack<string>();
                        string previousParent = null;
                        void VerifyParents(string path)
                        {
                            string parent = Path.GetDirectoryName(path);
                            if (!string.Equals(parent, previousParent, StringComparison.Ordinal))
                            {
                                ancestors.Clear();
                                for (var directory = parent; directory != null; directory = Path.GetDirectoryName(directory))
                                    ancestors.Push(directory);
                                if (ancestors.Count == 0 || !ancestors.Peek().Equals(volume, comparison))
                                    throw new IOException("Unexpected build output volume.");
                                previousParent = parent;
                            }
                            foreach (string directory in ancestors)
                            {
                                if ((File.GetAttributes(directory) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                                    throw new IOException("Build output parent changed or became a link.");
                            }
                        }
                        foreach (var file in files)
                        {
                            if (cooperative && slice.ElapsedMilliseconds >= SliceMilliseconds)
                            {
                                await NextUpdate();
                                Resume();
                            }
                            VerifyParents(file.path);
                            var current = new FileInfo(file.path);
                            current.Refresh();
                            if (
                                (current.Attributes & (FileAttributes.Directory | FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) != 0
                                || current.Length != file.length
                                || current.LastWriteTimeUtc != file.modified
                                || FileRevision.Require(file.path) != file.identity
                            )
                                throw new InvalidOperationException("Build output changed after the scan.");
                            File.Delete(file.path);
                            deleted++;
                        }
                        for (int i = directories.Count - 1; i >= 0; i--)
                        {
                            if (cooperative && slice.ElapsedMilliseconds >= SliceMilliseconds)
                            {
                                await NextUpdate();
                                Resume();
                            }
                            var dir = directories[i];
                            VerifyParents(dir.path);
                            if ((File.GetAttributes(dir.path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory)
                                throw new IOException("Build output directory changed or became a link.");
                            // Removing children changes directory timestamps, never the directory ID.
                            if (!FileRevision.SameObject(FileRevision.Require(dir.path, true), dir.revision))
                                throw new InvalidOperationException("Build output directory changed after the scan.");
                            Directory.Delete(dir.path, false);
                            deleted++;
                        }
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException)
                    {
                        return new ErrorResponse(
                            $"Build-output cleanup stopped: {ex.Message}",
                            new
                            {
                                output_path = Relative(root, target),
                                dry_run = false,
                                deleted_entries = deleted,
                                partial = deleted > 0,
                            }
                        );
                    }
                }

                return new SuccessResponse(
                    dryRun ? "Build-output cleanup preview; no files deleted." : "Build-output cleanup completed.",
                    new
                    {
                        output_path = Relative(root, target),
                        dry_run = dryRun,
                        file_count = fileCount,
                        exists,
                        directory_count = directories.Count,
                        total_bytes = bytes,
                        entries = preview,
                        entries_truncated = entries > preview.Count,
                        deleted_entries = deleted,
                    }
                );
            }
            catch (Exception ex)
                when (ex is IOException
                    || ex is UnauthorizedAccessException
                    || ex is InvalidOperationException
                    || ex is ArgumentException
                    || ex is NotSupportedException
                )
            {
                return new ErrorResponse($"Build-output cleanup refused: {ex.Message}");
            }
        }

        private static string Relative(string root, string path) =>
            path.Substring(root.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal) ? root.Length : root.Length + 1).Replace('\\', '/');
    }
}

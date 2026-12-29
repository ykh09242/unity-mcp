using System;
using System.Collections.Generic;
using System.IO;

namespace MCPForUnity.Runtime.Helpers
{
    /// <summary>Checks filesystem boundaries before tools read or write caller-selected paths.</summary>
    public static class SafePathUtility
    {
        public static string ResolveWithinRoot(string root, string path) => ResolveForRead(root, path, null);

        // One synchronous discovery only. Never reuse a folder proof across
        // requests, while loading assets or for writes. Always probe each leaf.
#if UNITY_7000_0_OR_NEWER
        [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
        internal sealed class SearchFolders
        {
            internal readonly HashSet<string> Verified = new HashSet<string>(StringComparer.Ordinal);
            internal int Inspections;

            // A high-cardinality tree must not turn this per-pass accelerator
            // into an unbounded directory inventory. Saturation only costs probes.
            internal static int BudgetBytes = 1024 * 1024;
            internal int RemainingBytes = BudgetBytes;
            internal bool Saturated { get; private set; }

            internal void Remember(string path)
            {
                long charge = 128L + 2L * path.Length;
                if (charge > RemainingBytes)
                    Saturated = true;
                else if (Verified.Add(path))
                    RemainingBytes -= (int)charge;
            }

            // Invalidation callbacks may arrive after a synchronous discovery.
            // Before returning its rows, confirm that no reused directory
            // disappeared or became a link while Unity was resolving GUIDs.
            internal bool StillValid()
            {
                try
                {
                    foreach (string path in Verified)
                    {
                        var attributes = File.GetAttributes(path);
                        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                            return false;
                    }
                    return true;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    return false;
                }
            }
        }

        internal static string ResolveForRead(string root, string path, SearchFolders folders)
        {
            string fullRoot = Path.GetFullPath(root);
            string volumeRoot = Path.GetPathRoot(fullRoot);
            if (fullRoot.Length > volumeRoot.Length)
                fullRoot = fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string fullPath = Path.GetFullPath(Path.Combine(fullRoot, path));
            var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (
                !fullPath.Equals(fullRoot, comparison)
                && !fullPath.StartsWith(
                    fullRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal) ? fullRoot : fullRoot + Path.DirectorySeparatorChar,
                    comparison
                )
            )
                throw new InvalidOperationException("Path must stay inside the permitted directory.");

            // A lexically contained path can still escape through a symlink or junction.
            // Inspect parents before children: even the dangling-entry fallback must not enumerate
            // a directory behind a link while waiting to reject that ancestor.
            string current = fullRoot;
            InspectEntry(current, comparison, folders, fullPath);
            foreach (
                string part in fullPath
                    .Substring(fullRoot.Length)
                    .Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries)
            )
            {
                current = Path.Combine(current, part);
                InspectEntry(current, comparison, folders, fullPath);
            }
            return fullPath;
        }

        private static void InspectEntry(string path, StringComparison comparison, SearchFolders folders, string leaf)
        {
            bool parent = folders != null && !path.Equals(leaf, comparison);
            if (parent && folders.Verified.Contains(path))
                return;
            try
            {
                if (folders != null)
                    folders.Inspections++;
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("Paths through symbolic links or junctions are not permitted.");
                if (parent && (attributes & FileAttributes.Directory) != 0)
                    folders.Remember(path);
            }
            catch (FileNotFoundException)
            {
                RejectUnresolvedEntry(path, comparison);
            }
            catch (DirectoryNotFoundException)
            {
                RejectUnresolvedEntry(path, comparison);
            }
        }

        private static void RejectUnresolvedEntry(string path, StringComparison comparison)
        {
            // Some Unity/Mono versions report dangling links as missing targets.
            // Only a genuinely absent directory entry may be created later.
            string parent = Path.GetDirectoryName(path);
            if (parent == null || !Directory.Exists(parent))
                return;
            foreach (string entry in Directory.EnumerateFileSystemEntries(parent, Path.GetFileName(path)))
                if (string.Equals(Path.GetFileName(entry), Path.GetFileName(path), comparison))
                    throw new InvalidOperationException("An existing path could not be safely inspected.");
        }
    }
}

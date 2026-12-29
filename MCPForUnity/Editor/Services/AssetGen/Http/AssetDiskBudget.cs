using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;

namespace MCPForUnity.Editor.Services.AssetGen.Http
{
    /// <summary>
    /// Per-Editor, per-project transient disk reservations. Existing project assets are
    /// accounted for by the filesystem's free-space reading, not by this in-flight ledger.
    /// Other processes can consume disk concurrently, so writes still handle IOException.
    /// </summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal static class AssetDiskBudget
    {
        internal const long DefaultAggregateBytes = 32L * 1024 * 1024 * 1024;
        internal const long DefaultHeadroomBytes = 1L * 1024 * 1024 * 1024;
        private const string AggregateSetting = "MCPFORUNITY_ASSETGEN_TRANSIENT_BUDGET_GIB";
        private const string HeadroomSetting = "MCPFORUNITY_ASSETGEN_DISK_HEADROOM_GIB";
        private static readonly object Sync = new();
        private static readonly Dictionary<string, Totals> Projects = new(
            Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
        );
        private static readonly SemaphoreSlim DownloadSlots = new(2, 2);
        private static readonly SemaphoreSlim ExtractionSlots = new(1, 1);

        internal static Func<string, long> FreeBytesForTests = null;
        internal static Func<string, long> ProbeFreeBytesForTests = null;
        internal static long? AggregateBytesForTests = null;
        internal static long? HeadroomBytesForTests = null;

        private sealed class Totals
        {
            internal long Reserved;
            internal long Written;
            internal int ActiveLeases;
            internal readonly LinkedList<Lease> PendingCleanup = new();
        }

        private static string ProjectKey(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
                throw new ArgumentException("An absolute project path is required for disk reservations.", nameof(path));
            string full = Path.GetFullPath(path);
            string trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return trimmed.Length == 0 ? full : trimmed;
        }

        private static long Setting(string name, long fallback)
        {
            string text = Environment.GetEnvironmentVariable(name);
            return long.TryParse(text, out long gib) && gib >= 1 && gib <= 1024 ? gib * 1024 * 1024 * 1024 : fallback;
        }

        // DriveInfo(Path.GetPathRoot(path)) probes / on Unix even when the project is
        // mounted elsewhere. On Windows DriveInfo also resolves mounted folders to the
        // parent drive and rejects UNC paths, so query the actual existing directory.
        private static long FreeBytes(string project)
        {
            if (FreeBytesForTests != null)
                return FreeBytesForTests(project);
            string directory = ExistingDirectory(project);
            string probe = Path.DirectorySeparatorChar == '\\' ? WithTrailingSeparator(directory) : directory;
            if (ProbeFreeBytesForTests != null)
                return ProbeFreeBytesForTests(probe);
            if (Path.DirectorySeparatorChar != '\\')
            {
                // Unity Mono's DriveInfo(string) accepts an arbitrary path but maps it to
                // a mount with a case-insensitive prefix check that ignores path boundaries.
                // Select a listed drive ourselves, then query that DriveInfo object directly.
                DriveInfo[] drives = DriveInfo.GetDrives();
                string[] mounts = new string[drives.Length];
                for (int i = 0; i < drives.Length; i++)
                    mounts[i] = drives[i].Name;
                return drives[SelectUnixDriveIndex(probe, mounts, RuntimeInformation.IsOSPlatform(OSPlatform.OSX))].AvailableFreeSpace;
            }
            if (!GetDiskFreeSpaceEx(probe, out ulong available, IntPtr.Zero, IntPtr.Zero))
                throw new IOException($"Unable to inspect project disk capacity (Windows error {Marshal.GetLastWin32Error()}).");
            return available > long.MaxValue ? long.MaxValue : (long)available;
        }

        private static string ExistingDirectory(string path)
        {
            string current = Path.GetFullPath(path);
            while (true)
            {
                try
                {
                    if ((File.GetAttributes(current) & FileAttributes.Directory) == 0)
                        throw new IOException("The asset project path is not a directory.");
                    return current;
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                string parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || parent == current)
                    throw new IOException("Unable to find an existing directory for the asset disk capacity check.");
                current = parent;
            }
        }

        private static string WithTrailingSeparator(string path) =>
            path.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal) ? path : path + Path.DirectorySeparatorChar;

        internal static int SelectUnixDriveIndex(string directory, string[] mountNames, bool isMacOS = false)
        {
            int best = -1;
            int length = -1;
            int caseOnlyLength = -1;
            for (int i = 0; i < mountNames.Length; i++)
            {
                string mount = mountNames[i];
                if (string.IsNullOrEmpty(mount) || mount[0] != '/')
                    continue;
                mount = mount.TrimEnd('/');
                if (mount.Length == 0)
                    mount = "/";
                if (ContainsUnixPath(directory, mount, StringComparison.Ordinal) && mount.Length > length)
                {
                    best = i;
                    length = mount.Length;
                }
                else if (isMacOS && ContainsUnixPath(directory, mount, StringComparison.OrdinalIgnoreCase))
                    caseOnlyLength = Math.Max(caseOnlyLength, mount.Length);
            }
            if (best < 0)
                throw new IOException("Unable to identify the project filesystem for the asset disk capacity check.");
            if (isMacOS && caseOnlyLength > length)
                throw new IOException(
                    "Project path casing differs from a mounted filesystem. Open the project using its canonical mount path before generating assets."
                );
            return best;
        }

        private static bool ContainsUnixPath(string directory, string mount, StringComparison comparison) =>
            string.Equals(directory, mount, comparison)
            || (mount == "/" && directory.StartsWith("/", comparison))
            || (directory.Length > mount.Length && directory.StartsWith(mount, comparison) && directory[mount.Length] == '/');

        [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetDiskFreeSpaceEx(string directoryName, out ulong available, IntPtr totalBytes, IntPtr totalFreeBytes);

        private readonly struct PendingFile
        {
            internal readonly string Path;
            internal readonly Ownership Identity;

            internal PendingFile(string path, Ownership identity)
            {
                Path = path;
                Identity = identity;
            }
        }

        // A different regular file in the original directory ends ownership.
        // An unknown ID, a link or a replaced parent is never permission to mutate.
        internal readonly struct Ownership
        {
            private readonly (ulong, ulong, long, long)? file;
            private readonly (ulong, ulong, long, long)? parent;

            internal Ownership((ulong, ulong, long, long)? file, (ulong, ulong, long, long)? parent)
            {
                this.file = file;
                this.parent = parent;
            }

            internal Ownership MovedTo((ulong, ulong, long, long) destination) => new Ownership(file, destination);

            internal static (ulong, ulong, long, long) RequireDirectory(string directory)
            {
                if (!DirectoryChainIsRegular(directory))
                    throw new IOException("Cannot stage through a linked directory.");
                return FileRevision.ReadObject(directory, true) ?? throw new IOException("A stable directory identity is required for safe rollback.");
            }

            internal static bool IsDirectory(string directory, (ulong, ulong, long, long)? expected)
            {
                return expected.HasValue
                    && DirectoryChainIsRegular(directory)
                    && FileRevision.ReadObject(directory, true) is { } id
                    && FileRevision.SameObject(expected.Value, id);
            }

            private bool? Matches(string path, out bool removed)
            {
                removed = false;
                try
                {
                    if (parent.HasValue && !IsDirectory(Path.GetDirectoryName(path), parent))
                        return null;
                    if (FileIsGone(path))
                    {
                        removed = true;
                        return false;
                    }
                    if (!file.HasValue || !parent.HasValue || (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                        return null;
                    if (FileRevision.ReadObject(path) is { } current)
                    {
                        removed = !FileRevision.SameObject(file.Value, current);
                        return !removed;
                    }
                }
                catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException) { }
                return null;
            }

            internal bool Owns(string path) => Matches(path, out _) == true;

            internal bool Removed(string path)
            {
                Matches(path, out bool removed);
                return removed;
            }
        }

        internal static Action<string> ProbeForTests;

        internal static bool FileIsGone(string path)
        {
            if (path == null)
                return true;
            try
            {
                if (!Path.IsPathRooted(path))
                    return false;
                string full = Path.GetFullPath(path);
                string parent = Path.GetDirectoryName(full);
                // A failed lookup through a missing, replaced or linked ancestor does not
                // prove deletion: the owned directory may have been moved with its bytes.
                if (parent == null || !DirectoryChainIsRegular(parent))
                    return false;
                try
                {
                    File.GetAttributes(full);
                    return false;
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }

                string name = Path.GetFileName(full);
                if (string.IsNullOrEmpty(name))
                    return false;
                var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                // Some Mono versions report dangling links as missing targets. Verify the
                // directory entry too, and retain credit when either inspection is uncertain.
                foreach (string entry in Directory.EnumerateFileSystemEntries(parent, name))
                    if (string.Equals(Path.GetFileName(entry), name, comparison))
                        return false;
                return DirectoryChainIsRegular(parent);
            }
            catch
            {
                return false; // Unknown cleanup state must retain its credit.
            }
        }

        private static bool DirectoryChainIsRegular(string directory)
        {
            var ancestors = new Stack<string>();
            for (string current = directory; current != null; current = Path.GetDirectoryName(current))
                ancestors.Push(current);
            foreach (string ancestor in ancestors)
            {
                FileAttributes attributes = File.GetAttributes(ancestor);
                if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
                    return false;
            }
            return true;
        }

        internal static long ReservedBytesForTests(string project)
        {
            lock (Sync)
                return Projects.TryGetValue(ProjectKey(project), out Totals totals) ? totals.Reserved : 0;
        }

        internal static async Task<Lease> ReserveDownloadAsync(string project, long declaredBytes, CancellationToken ct)
        {
            if (declaredBytes < -1)
                throw new ArgumentOutOfRangeException(nameof(declaredBytes));
            await DownloadSlots.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var lease = new Lease(ProjectKey(project), DownloadSlots);
                lease.Increase(Math.Max(0, declaredBytes));
                return lease;
            }
            catch
            {
                DownloadSlots.Release();
                throw;
            }
        }

        internal static Lease ReserveExtraction(string project, long declaredBytes, CancellationToken ct)
        {
            if (declaredBytes < 0)
                throw new ArgumentOutOfRangeException(nameof(declaredBytes));
            ExtractionSlots.Wait(ct);
            try
            {
                var lease = new Lease(ProjectKey(project), ExtractionSlots);
                lease.Increase(declaredBytes);
                return lease;
            }
            catch
            {
                ExtractionSlots.Release();
                throw;
            }
        }

        internal sealed class Lease : IDisposable
        {
            private readonly string project;
            private SemaphoreSlim slot;
            private long reserved;
            private long written;
            private bool registered;
            private LinkedListNode<Lease> pendingNode;
            private Queue<PendingFile> pending;
            private Ownership stage;

            internal void BindStage(string path, bool deleteOnClose = false)
            {
                var parent = Ownership.RequireDirectory(Path.GetDirectoryName(path));
                stage = new Ownership(null, parent);
                try
                {
                    var file = FileRevision.ReadObject(path);
                    if (!file.HasValue && !deleteOnClose)
                        throw new IOException("Cannot identify newly created output.");
                    stage = new Ownership(file, parent);
                }
                catch (Exception e) when (deleteOnClose && (e is IOException or InvalidOperationException or UnauthorizedAccessException))
                {
                    // DeleteOnClose retains the handle. Only confirmed absence can release it.
                }
            }

            internal bool OwnsStage(string path) => stage.Owns(path);

            internal bool StageRemoved(string path) => path == null || stage.Removed(path);

            private bool disposed;

            internal Lease(string project, SemaphoreSlim slot)
            {
                this.project = project;
                this.slot = slot;
            }

            internal void Increase(long bytes)
            {
                if (bytes < 0)
                    throw new ArgumentOutOfRangeException(nameof(bytes));
                // Review a small rotating sample on admission. Growing an already
                // admitted transfer by another MiB normally needs no filesystem walk.
                if (!registered)
                    ReconcileCleanup(project, false);
                for (int attempt = 0; ; attempt++)
                {
                    lock (Sync)
                    {
                        if (disposed)
                            throw new ObjectDisposedException(nameof(Lease));
                        bool existing = Projects.TryGetValue(project, out Totals totals);
                        totals ??= new Totals();
                        long aggregate = AggregateBytesForTests ?? Setting(AggregateSetting, DefaultAggregateBytes);
                        long headroom = HeadroomBytesForTests ?? Setting(HeadroomSetting, DefaultHeadroomBytes);
                        long free = FreeBytes(project);
                        if (bytes > aggregate - totals.Reserved || bytes > free - headroom - (totals.Reserved - totals.Written))
                        {
                            if (attempt != 0 || totals.PendingCleanup.Count == 0)
                                throw new IOException(
                                    $"Insufficient transient asset disk capacity (reserved {totals.Reserved} of {aggregate} bytes; available {free} bytes; headroom {headroom} bytes). Free project disk space or adjust the Editor's asset-generation budget, then retry."
                                );
                        }
                        else
                        {
                            if (!existing)
                                Projects.Add(project, totals);
                            if (!registered)
                            {
                                totals.ActiveLeases++;
                                registered = true;
                            }
                            totals.Reserved += bytes;
                            reserved += bytes;
                            return;
                        }
                    }
                    // Reclaim before refusing a request. Do not hold the accounting
                    // lock across filesystem probes for this or any other project.
                    ReconcileCleanup(project, true);
                }
            }

            internal void RecordWritten(long bytes)
            {
                lock (Sync)
                {
                    if (disposed || bytes < 0 || bytes > reserved - written)
                        throw new InvalidOperationException("Asset disk reservation does not cover this write.");
                    written += bytes;
                    Projects[project].Written += bytes;
                }
            }

            internal void TrimToWritten()
            {
                lock (Sync)
                {
                    if (disposed)
                        throw new ObjectDisposedException(nameof(Lease));
                    long unused = reserved - written;
                    reserved -= unused;
                    Projects[project].Reserved -= unused;
                }
            }

            // A finished download keeps its byte reservation while the staged file exists,
            // but frees the transfer slot for another job waiting on provider bytes.
            internal void CompleteTransfer()
            {
                SemaphoreSlim current = Interlocked.Exchange(ref slot, null);
                current?.Release();
            }

            // Keep ownership in the ledger if a terminal caller cannot remove its stage.
            // Admission only verifies absence; it never deletes a path on another owner's behalf.
            internal void RetainUntilFileRemoved(string path) => RetainUntilFilesRemoved(new[] { path }, new[] { stage });

            internal void RetainUntilFilesRemoved(IEnumerable<string> paths, IReadOnlyList<Ownership> identities)
            {
                var owned = new Queue<PendingFile>();
                foreach (string path in paths)
                {
                    if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
                        throw new ArgumentException("Absolute owned stage paths are required.", nameof(paths));
                    owned.Enqueue(new PendingFile(Path.GetFullPath(path), identities[owned.Count]));
                }
                Queue<PendingFile> existing;
                lock (Sync)
                {
                    if (disposed)
                        return;
                    existing = pending;
                    if (pendingNode == null)
                    {
                        pending = owned;
                        pendingNode = Projects[project].PendingCleanup.AddLast(this);
                    }
                }
                if (existing != null)
                {
                    // Owner retries and admission may each have proved removals. Intersect
                    // under the retired lease lock, without holding the project lock.
                    var remaining = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var f in owned)
                        remaining.Add(f.Path);
                    lock (existing)
                    {
                        int count = existing.Count;
                        while (count-- > 0)
                        {
                            var f = existing.Dequeue();
                            if (remaining.Contains(f.Path))
                                existing.Enqueue(f);
                        }
                    }
                    Sweep(0);
                }
                CompleteTransfer();
            }

            public void Dispose() => Sweep(int.MaxValue);

            internal int Sweep(int budget)
            {
                Queue<PendingFile> queue;
                lock (Sync)
                {
                    if (disposed)
                        return 0;
                    queue = pending;
                    if (queue == null)
                    {
                        Release();
                        return 0;
                    }
                }

                // Serialize only observers of this retired lease. There is no
                // path from a held project lock into this per-lease lock.
                lock (queue)
                {
                    int count = Math.Min(budget, queue.Count);
                    for (int i = 0; i < count; i++)
                    {
                        PendingFile file = queue.Peek();
                        ProbeForTests?.Invoke(file.Path);
                        bool removed = file.Identity.Removed(file.Path);
                        queue.Dequeue();
                        if (!removed)
                            queue.Enqueue(file);
                    }
                    if (queue.Count == 0)
                    {
                        lock (Sync)
                        {
                            if (!disposed)
                                Release();
                        }
                    }
                    return count;
                }
            }

            private void Release()
            {
                disposed = true;
                if (registered)
                {
                    var totals = Projects[project];
                    if (pendingNode != null)
                        totals.PendingCleanup.Remove(pendingNode);
                    pendingNode = null;
                    pending = null;
                    totals.Reserved -= reserved;
                    totals.Written -= written;
                    totals.ActiveLeases--;
                    if (totals.ActiveLeases == 0)
                        Projects.Remove(project);
                }
                CompleteTransfer();
            }
        }

        private static void ReconcileCleanup(string project, bool pressure)
        {
            Lease[] snapshot;
            lock (Sync)
            {
                if (!Projects.TryGetValue(project, out var totals) || totals.PendingCleanup.Count == 0)
                    return;
                var leases = totals.PendingCleanup;
                if (pressure)
                {
                    snapshot = new Lease[leases.Count];
                    leases.CopyTo(snapshot, 0);
                }
                else
                {
                    var node = leases.First;
                    leases.RemoveFirst();
                    leases.AddLast(node);
                    snapshot = new[] { node.Value };
                }
            }
            foreach (var lease in snapshot)
                lease.Sweep(pressure ? int.MaxValue : 16);
        }
    }
}

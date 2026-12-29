using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using MCPForUnity.Editor.Helpers;

namespace MCPForUnity.Editor.Services.AssetGen.Http
{
    /// <summary>Owns only files created by this staging operation, and their project-volume reservation.</summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal sealed class LocalAssetCopy : IDisposable
    {
        private readonly AssetDiskBudget.Lease lease;
        private readonly List<string> created = new();

        // Keep the identity captured while CreateNew still holds the file. Paths
        // can change at publication or be reclaimed by another writer on failure.
        private readonly List<AssetDiskBudget.Ownership> identities = new();
        private readonly Dictionary<string, (ulong, ulong, long, long)> parents = new(StringComparer.Ordinal);
        private readonly List<(long length, byte[] digest)> sealedFiles = new();

        // Cap outstanding handles even for a 16,384-entry archive. Large local
        // outputs keep the original Windows writer through rename. Others
        // carry a SHA-256 proof, independent of coarse write timestamps.
        internal const int MaxPinnedOutputs = 64;
        private readonly Dictionary<int, FileStream> pins = new();
        private byte[] verificationBuffer;

        private const int MinPinBytes = 256 * 1024;
        private Dictionary<long, int> pinSizes;

        // Prefer the largest outputs even if a ZIP starts with many smaller files.
        // This is just a work estimate. Every unpinned file still needs its digest.
        internal void PrioritizePins(IEnumerable<long> sizes)
        {
            if (Path.DirectorySeparatorChar != '\\')
                return;
            pinSizes = sizes
                .Where(n => n >= MinPinBytes)
                .OrderByDescending(n => n)
                .Take(MaxPinnedOutputs)
                .GroupBy(n => n)
                .ToDictionary(g => g.Key, g => g.Count());
        }

        internal bool TryReserveWriter(long length)
        {
            if (Path.DirectorySeparatorChar != '\\' || length < MinPinBytes || pins.Count >= MaxPinnedOutputs)
                return false;
            if (pinSizes == null)
                return true;
            if (!pinSizes.TryGetValue(length, out var count) || count == 0)
                return false;
            pinSizes[length] = count - 1;
            return true;
        }

        private readonly List<string> privateDirectories = new();
        private readonly List<string> outputDirectories = new();

        // A failed destination check has no published output to roll back.
        internal bool OwnsOutputDirectory => outputDirectories.Count != 0;
        internal bool MovedFile { get; private set; }

        internal static Action<string> BeforeTreeMoveForTests;
        internal static Action<string> BeforeSealForTests,
            AfterTreeMoveForTests;

        internal void EnsurePrivateDirectory(string root, string path)
        {
            if (!path.Equals(root, StringComparison.Ordinal) && !path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new IOException("Outside the private staging directory.");
            // Iterative so a deeply nested archive cannot exhaust the stack.
            var missing = new Stack<string>();
            while (!parents.ContainsKey(path))
            {
                if (File.Exists(path) || Directory.Exists(path))
                    throw new IOException("Unexpected directory in private model staging.");
                missing.Push(path);
                if (path == root)
                    break;
                path = Path.GetDirectoryName(path);
            }
            if (parents.ContainsKey(path))
                RegisterDirectory(path);
            while (missing.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                var directory = missing.Pop();
                Directory.CreateDirectory(directory);
                RegisterDirectory(directory);
                privateDirectories.Add(directory);
            }
        }

        private void RemoveDirectories(List<string> directories)
        {
            for (int i = directories.Count - 1; i >= 0; i--)
            {
                var path = directories[i];
                try
                {
                    if (AssetDiskBudget.Ownership.IsDirectory(path, parents[path]))
                        Directory.Delete(path, false);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
                { /* Retain unowned or nonempty folders. */
                }
            }
        }

        private bool pendingCleanup;
        internal static Func<string, bool> SupportsOwnershipForTests;
        private readonly CancellationToken token;
        private bool complete;
        internal static Action<string> DeleteForTests = null;
        internal static Func<string, Stream> OpenReadForTests = null;

        internal LocalAssetCopy(string project, long bytes, CancellationToken token)
        {
            this.token = token;
            lease = AssetDiskBudget.ReserveExtraction(project, bytes, token);
        }

        internal void Copy(string source, string destination, long expectedBytes, byte[] expectedHash = null, Action<long> progress = null)
        {
            token.ThrowIfCancellationRequested();
            using var input = OpenReadForTests == null ? new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read) : OpenReadForTests(source);
            if (input.Length != expectedBytes)
                throw new IOException("Local asset changed length after inspection.");
            bool retain = TryReserveWriter(expectedBytes);
            using var hash = expectedHash != null || !retain ? new ArtifactDigest() : null;
            var output = CreateOutput(destination, retain);
            using (retain ? null : output)
            {
                var buffer = new byte[81920];
                long written = 0;
                int count;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    count = input.Read(buffer, 0, buffer.Length);
                    token.ThrowIfCancellationRequested();
                    if (count == 0)
                        break;
                    if (count > expectedBytes - written)
                        throw new IOException("Local asset grew beyond its inspected byte budget.");
                    output.Write(buffer, 0, count);
                    lease.RecordWritten(count);
                    hash?.Append(buffer, count);
                    written += count;
                    progress?.Invoke(count);
                }
                token.ThrowIfCancellationRequested();
                if (written != expectedBytes)
                    throw new IOException("Local asset ended before its inspected byte length.");
            }
            byte[] actual = hash?.Finish();
            if (expectedHash != null && !System.Linq.Enumerable.SequenceEqual(actual, expectedHash))
                throw new IOException("Local model metadata changed after dependency inspection.");
            SealOutput(destination, expectedBytes, actual);
        }

        // The original write handle must cover the handoff. Reopening after
        // close would let a same-length edit acquire a new, invalid proof.
        internal void SealOutput(string path, long length, byte[] digest)
        {
            int index = sealedFiles.Count;
            if (pins.TryGetValue(index, out var writer))
                writer.Flush();
            BeforeSealForTests?.Invoke(path);
            if (index >= created.Count || created[index] != path)
                throw new InvalidOperationException("Outputs must be sealed in creation order.");
            var info = new FileInfo(path);
            if (info.Length != length)
                throw new IOException("Staged output changed length.");
            if (digest == null && writer == null)
                throw new InvalidOperationException("A staged file is missing its content proof.");
            sealedFiles.Add((length, digest));
        }

        // A standalone glTF inspection rehashes the closed output under its own
        // read lease against the source digest. Keep that lease through import.
        internal FileStream OpenForInspection(string path)
        {
            int index = created.IndexOf(path);
            if (index < 0)
                throw new IOException("Unknown inspected output.");
            if (pins.TryGetValue(index, out var writer))
            {
                writer.Dispose();
                pins[index] = OpenPin(path);
            }
            return OpenPin(path);
        }

        private void CheckPublication(int index)
        {
            string path = created[index];
            if (index >= sealedFiles.Count || !identities[index].Owns(path))
                throw new IOException("Cannot verify the staged output.");
            if (new FileInfo(path).Length != sealedFiles[index].length)
                throw new IOException("The staged output changed after preparation.");
        }

        private static FileStream OpenPin(string path) => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096);

        private FileStream VerifyContent(int index)
        {
            var expected = sealedFiles[index];
            if (pins.ContainsKey(index))
                return null;
            if (expected.digest == null)
                throw new IOException("Missing staged file lease.");
            var stream = OpenPin(created[index]);
            try
            {
                verificationBuffer ??= new byte[81920];
                using var hash = new ArtifactDigest();
                long remaining = expected.length;
                while (remaining > 0)
                {
                    token.ThrowIfCancellationRequested();
                    int n = stream.Read(verificationBuffer, 0, (int)Math.Min(remaining, verificationBuffer.Length));
                    if (n == 0)
                        throw new EndOfStreamException();
                    hash.Append(verificationBuffer, n);
                    remaining -= n;
                }
                if (stream.Length != expected.length || !System.Linq.Enumerable.SequenceEqual(hash.Finish(), expected.digest))
                    throw new IOException("Staged content changed after preparation.");
                if (Path.DirectorySeparatorChar == '\\' && pins.Count < MaxPinnedOutputs)
                {
                    pins.Add(index, stream);
                    return null;
                }
                return stream;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        internal (ulong, ulong, long, long) RegisterDirectory(string parent)
        {
            var id = AssetDiskBudget.Ownership.RequireDirectory(parent);
            if (parents.TryGetValue(parent, out var previous) && !FileRevision.SameObject(previous, id))
                throw new IOException("Staging directory changed between outputs.");
            parents[parent] = id;
            return id;
        }

        internal FileStream CreateOutput(string destination, bool retain = false)
        {
            token.ThrowIfCancellationRequested();
            string parent = Path.GetDirectoryName(Path.GetFullPath(destination));
            if (SupportsOwnershipForTests?.Invoke(parent) == false)
                throw new IOException("This destination lacks file IDs for safe rollback. Use a filesystem with stable file identities.");
            if (retain && pins.Count >= MaxPinnedOutputs)
                throw new IOException("Too many staging handles.");
            var parentIdentity = RegisterDirectory(parent);
            var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, retain ? FileShare.Read | FileShare.Delete : FileShare.None);
            created.Add(destination);
            identities.Add(new AssetDiskBudget.Ownership(null, parentIdentity));
            try
            {
                identities[identities.Count - 1] = new AssetDiskBudget.Ownership(
                    FileRevision.ReadObject(destination) ?? throw new IOException("Cannot identify newly created output."),
                    parentIdentity
                );
                if (retain)
                    pins.Add(created.Count - 1, output);
                return output;
            }
            catch (Exception error)
            {
                output.Dispose();
                throw new IOException($"Could not confirm the new empty output at '{destination}'. Check the path before retrying.", error);
            }
        }

        internal void RecordWritten(int count) => lease.RecordWritten(count);

        internal void Complete() => complete = true;

        internal void CompleteTransfer() => lease.CompleteTransfer();

        // Exclusive content leases permit same-volume renaming.
        // Keep the lease and cleanup ownership attached to the new paths until commit.
        internal void MoveFile(string source, string destination)
        {
            int index = created.IndexOf(source);
            if (index < 0)
                throw new InvalidOperationException("Only an owned local copy can be published.");
            MoveOwnedFile(index, destination);
            CheckPublication(index);
            CheckMetadata(destination);
            ReleasePins();
        }

        private void MoveOwnedFile(int index, string destination)
        {
            string source = created[index];
            token.ThrowIfCancellationRequested();
            CheckPublication(index);
            var next = RegisterDirectory(Path.GetDirectoryName(destination));
            CheckMetadata(destination);
            using var pin = VerifyContent(index);
            if (!identities[index].Owns(source))
                throw new IOException("Cannot verify the staged output.");
            File.Move(source, destination);
            MovedFile = true;
            created[index] = destination;
            identities[index] = identities[index].MovedTo(next);
        }

        // The root's sidecar is a sibling. Enumerating children cannot detect it.
        private static void CheckMetadata(string path)
        {
            if (File.Exists(path + ".meta") || Directory.Exists(path + ".meta"))
                throw new IOException("Unexpected asset metadata during publication.");
        }

        // Never promote an entire private directory. Only the files in this
        // inventory may cross into Assets, even if a late sibling appears.
        internal void MoveDirectory(string source, string destination)
        {
            string prefix = source + Path.DirectorySeparatorChar;
            var expected = new HashSet<string>(created, StringComparer.Ordinal);
            void VerifyInventory(bool moved)
            {
                foreach (var dir in privateDirectories)
                    if (dir != source)
                        expected.Add(dir);
                foreach (var directory in privateDirectories)
                {
                    token.ThrowIfCancellationRequested();
                    if (!AssetDiskBudget.Ownership.IsDirectory(directory, parents[directory]))
                        throw new IOException("The prepared bundle directory changed.");
                    foreach (var child in Directory.EnumerateFileSystemEntries(directory))
                    {
                        if (!expected.Remove(child))
                            throw new IOException("Unexpected content in the prepared bundle.");
                    }
                }
                if (expected.Count != 0)
                    throw new IOException(moved ? "A prepared directory disappeared." : "An entry is missing from the prepared bundle.");
            }
            // Refuse a known replacement before creating a destination. The
            // indexed move repeats this check immediately before each rename.
            for (int i = 0; i < created.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                CheckPublication(i);
            }
            VerifyInventory(false);
            BeforeTreeMoveForTests?.Invoke(source);
            foreach (var path in privateDirectories)
            {
                token.ThrowIfCancellationRequested();
                string target = destination + path.Substring(source.Length);
                if (Directory.Exists(target) || File.Exists(target) || File.Exists(target + ".meta") || Directory.Exists(target + ".meta"))
                    throw new IOException("Unexpected content at the publication destination.");
                if (path != source)
                    RegisterDirectory(Path.GetDirectoryName(target));
                Directory.CreateDirectory(target);
                RegisterDirectory(target);
                outputDirectories.Add(target);
            }
            for (int i = 0; i < created.Count; i++)
            {
                if (!created[i].StartsWith(prefix, StringComparison.Ordinal))
                    throw new InvalidOperationException("Publication must include only owned local copies.");
                MoveOwnedFile(i, Path.Combine(destination, created[i].Substring(prefix.Length)));
                AfterTreeMoveForTests?.Invoke(created[i]);
            }
            VerifyInventory(true);
            // Check the destination too. A late sibling or an edit to an earlier
            // member must be rejected before handing the directory to Unity.
            foreach (var file in created)
                expected.Add(file);
            foreach (var dir in outputDirectories)
                if (dir != destination)
                    expected.Add(dir);
            foreach (var dir in outputDirectories)
            {
                token.ThrowIfCancellationRequested();
                if (!AssetDiskBudget.Ownership.IsDirectory(dir, parents[dir]))
                    throw new IOException("A published directory changed.");
                foreach (var child in Directory.EnumerateFileSystemEntries(dir))
                    if (!expected.Remove(child))
                        throw new IOException("Unexpected content at the model destination.");
            }
            if (expected.Count != 0)
                throw new IOException("A published entry disappeared.");
            for (int i = 0; i < created.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                CheckPublication(i);
                using var proof = VerifyContent(i);
            }
            CheckMetadata(destination);
            ReleasePins();
        }

        private static bool RollBack(string path, AssetDiskBudget.Ownership expected)
        {
            try
            {
                if (expected.Owns(path))
                {
                    if (DeleteForTests == null)
                        File.Delete(path);
                    else
                        DeleteForTests(path);
                }
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                // Retain the reservation until absence is confirmed.
            }
            return expected.Removed(path);
        }

        internal static Action AfterPinDisposeForTests;

        private void ReleasePins(bool rollback = false)
        {
            Exception failure = null;
            foreach (var pin in pins.Values)
            {
                try
                {
                    pin.Dispose();
                    AfterPinDisposeForTests?.Invoke();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    failure ??= error;
                }
            }
            pins.Clear();
            // A failed flush invalidates publication. During rollback the original
            // failure takes precedence and cleanup must still release its transfer slot.
            if (failure != null && !rollback)
                throw new IOException("Could not finalize a staged output.", failure);
        }

        public void Dispose()
        {
            ReleasePins(rollback: true);
            if (!complete)
            {
                // Confirm each absence while the parent still exists. Folder rollback
                // may remove empty sibling directories before the next admission.
                int pending = 0;
                for (int i = 0; i < created.Count; i++)
                {
                    if (RollBack(created[i], identities[i]))
                        continue;
                    created[pending] = created[i];
                    identities[pending] = identities[i];
                    pending++;
                }
                created.RemoveRange(pending, created.Count - pending);
                identities.RemoveRange(pending, identities.Count - pending);
            }
            bool release = complete || created.Count == 0;
            if (!release || pendingCleanup)
            {
                lease.RetainUntilFilesRemoved(created, identities);
                pendingCleanup = true;
            }
            if (release)
                lease.Dispose();
            RemoveDirectories(privateDirectories);
            if (!complete)
                RemoveDirectories(outputDirectories);
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using MCPForUnity.Editor.Helpers;

namespace MCPForUnity.Editor.Services.AssetGen.Http
{
    /// <summary>Owns only files created by this staging operation, and their project-volume reservation.</summary>
    internal sealed class LocalAssetCopy : IDisposable
    {
        private readonly AssetDiskBudget.Lease lease;
        private readonly List<string> created = new();

        // Keep the identity captured while CreateNew still holds the file. Paths
        // can change at publication or be reclaimed by another writer on failure.
        private readonly List<AssetDiskBudget.Ownership> identities = new();
        private readonly Dictionary<string, (ulong, ulong, long, long)> parents = new(StringComparer.Ordinal);
        private readonly List<string> privateDirectories = new();
        private readonly List<string> outputDirectories = new();
        internal static Action<string> BeforeTreeMoveForTests;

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
            using var output = CreateOutput(destination);
            using var hash = expectedHash == null ? null : new ArtifactDigest();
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
            if (hash != null)
            {
                byte[] actual = hash.Finish();
                bool equal = actual.Length == expectedHash.Length;
                for (int i = 0; equal && i < expectedHash.Length; i++)
                    equal = expectedHash[i] == actual[i];
                if (!equal)
                    throw new IOException("Local model metadata changed after dependency inspection.");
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

        internal FileStream CreateOutput(string destination)
        {
            token.ThrowIfCancellationRequested();
            string parent = Path.GetDirectoryName(Path.GetFullPath(destination));
            if (SupportsOwnershipForTests?.Invoke(parent) == false)
                throw new IOException("This destination lacks file IDs for safe rollback. Use a filesystem with stable file identities.");
            var parentIdentity = RegisterDirectory(parent);
            var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            created.Add(destination);
            identities.Add(new AssetDiskBudget.Ownership(null, parentIdentity));
            try
            {
                identities[identities.Count - 1] = new AssetDiskBudget.Ownership(
                    FileRevision.ReadObject(destination) ?? throw new IOException("Cannot identify newly created output."),
                    parentIdentity
                );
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

        // Publication moves the closed outputs. A separate read lease may allow renaming.
        // Keep the lease and cleanup ownership attached to the new paths until commit.
        internal void MoveFile(string source, string destination)
        {
            int index = created.IndexOf(source);
            if (index < 0)
                throw new InvalidOperationException("Only an owned local copy can be published.");
            MoveOwnedFile(index, destination);
        }

        private void MoveOwnedFile(int index, string destination)
        {
            string source = created[index];
            token.ThrowIfCancellationRequested();
            if (!identities[index].Owns(source))
                throw new IOException("Cannot verify the staged output.");
            var next = RegisterDirectory(Path.GetDirectoryName(destination));
            if (File.Exists(destination + ".meta") || Directory.Exists(destination + ".meta"))
                throw new IOException("Unexpected asset metadata before publication.");
            File.Move(source, destination);
            created[index] = destination;
            identities[index] = identities[index].MovedTo(next);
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
                if (!identities[i].Owns(created[i]))
                    throw new IOException("The prepared bundle file was replaced.");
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
            }
            VerifyInventory(true);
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

        public void Dispose()
        {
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

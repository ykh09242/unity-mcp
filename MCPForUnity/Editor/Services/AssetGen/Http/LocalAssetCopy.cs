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
        private bool pendingCleanup;
        internal static Func<string, bool> SupportsOwnershipForTests;
        private readonly CancellationToken token;
        private bool complete;
        internal static Action<string> DeleteForTests = null;
        internal static Func<string, Stream> OpenReadForTests = null;
        internal IReadOnlyList<string> CreatedFiles => created;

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

        internal FileStream CreateOutput(string destination)
        {
            token.ThrowIfCancellationRequested();
            string parent = Path.GetDirectoryName(Path.GetFullPath(destination));
            if (SupportsOwnershipForTests?.Invoke(parent) == false)
                throw new IOException("This destination lacks file IDs for safe rollback. Use a filesystem with stable file identities.");
            var parentIdentity = AssetDiskBudget.Ownership.RequireDirectory(parent);
            if (parents.TryGetValue(parent, out var previous) && !FileRevision.SameObject(previous, parentIdentity))
                throw new IOException("Staging directory changed between outputs.");
            parents[parent] = parentIdentity;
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
            token.ThrowIfCancellationRequested();
            if (!identities[index].Owns(source))
                throw new IOException("Cannot verify the staged output.");
            var next = AssetDiskBudget.Ownership.RequireDirectory(Path.GetDirectoryName(destination));
            File.Move(source, destination);
            created[index] = destination;
            identities[index] = identities[index].MovedTo(next);
        }

        internal void MoveDirectory(
            string source,
            string destination,
            IReadOnlyList<string> directories,
            IReadOnlyList<(ulong, ulong, long, long)> directoryIds
        )
        {
            string prefix = source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var moved = new string[created.Count];
            var expected = new HashSet<string>(created, StringComparer.Ordinal);
            foreach (var path in directories)
                if (path != source)
                    expected.Add(path);
            for (int i = 0; i < directories.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                string directory = directories[i];
                if (!AssetDiskBudget.Ownership.IsDirectory(directory, directoryIds[i]))
                    throw new IOException("The prepared bundle directory changed.");
                foreach (string path in Directory.EnumerateFileSystemEntries(directory))
                {
                    if (!expected.Remove(path))
                        throw new IOException("Unexpected content in the prepared bundle.");
                }
            }
            if (expected.Count != 0)
                throw new IOException("An entry is missing from the prepared bundle.");
            for (int i = 0; i < created.Count; i++)
            {
                if (!created[i].StartsWith(prefix, StringComparison.Ordinal))
                    throw new InvalidOperationException("Publication must include only owned local copies.");
                token.ThrowIfCancellationRequested();
                if (!identities[i].Owns(created[i]))
                    throw new IOException("The prepared bundle file was replaced.");
                moved[i] = Path.Combine(destination, created[i].Substring(prefix.Length));
            }
            token.ThrowIfCancellationRequested();
            Directory.Move(source, destination);
            for (int i = 0; i < moved.Length; i++)
                created[i] = moved[i];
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
        }
    }
}

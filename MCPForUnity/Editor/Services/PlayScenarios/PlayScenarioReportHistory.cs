using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Runtime.Helpers;

namespace MCPForUnity.Editor.Services.PlayScenarios
{
    /// <summary>Retain job identities when their full reports are unavailable.</summary>
    internal sealed class PlayScenarioReportHistory
    {
        internal const int RetiredLimit = 256;
        internal const int ReportLimit = 20;
        private const int IdBytes = 32;
        private readonly string root;
        private readonly string directory;

        internal PlayScenarioReportHistory(string root, string directory)
        {
            this.root = root;
            this.directory = directory;
        }

        private string Checked(string path) => SafePathUtility.ResolveWithinRoot(root, path);

        internal List<string> ReadRetired()
        {
            FileStream stream;
            try
            {
                stream = new FileStream(Checked(directory + "/retired.ids"), FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            catch (IOException exception) when (exception is FileNotFoundException || exception is DirectoryNotFoundException)
            {
                return new List<string>();
            }
            using (stream)
            using (var reader = new BinaryReader(stream))
            {
                long length = stream.Length;
                if (length > RetiredLimit * IdBytes || length % IdBytes != 0 || length == 0)
                    throw new InvalidDataException("Invalid retired report ID history length.");
                var ids = new List<string>((int)length / IdBytes);
                for (int index = 0; index < length / IdBytes; index++)
                {
                    string id = Encoding.ASCII.GetString(reader.ReadBytes(IdBytes));
                    PlayScenarioSuiteStore.ValidateId(id);
                    ids.Add(id);
                }
                if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Count)
                    throw new InvalidDataException("Duplicate retired report ID.");
                return ids;
            }
        }

        internal T FindForStart<T>(string id, Func<string, T> getReport, string field)
            where T : class
        {
            try
            {
                return getReport(id);
            }
            catch (IOException exception) when (exception is FileNotFoundException || exception is DirectoryNotFoundException)
            {
                if (ReadRetired().Contains(id))
                    throw new InvalidOperationException(field + " was already used and its full report is unavailable.");
                return null;
            }
        }

        internal void Retire(string id)
        {
            PlayScenarioSuiteStore.ValidateId(id);
            var ids = ReadRetired();
            if (ids.Contains(id))
                return;
            if (ids.Count == RetiredLimit)
                ids.RemoveAt(0);
            ids.Add(id);
            byte[] bytes = Encoding.ASCII.GetBytes(string.Concat(ids));
            Directory.CreateDirectory(Checked(directory));
            string path = Checked(directory + "/retired.ids");
            string stage = Checked(directory + "/" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                AtomicFilePublication.StageNew(stage, stream => stream.Write(bytes, 0, bytes.Length));
                Checked(stage);
                Checked(path);
                if (!File.Exists(path))
                    AtomicFilePublication.Create(stage, path);
                else if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    File.Replace(stage, path, null);
                else
                    AtomicFilePublication.Exchange(stage, path);
            }
            finally
            {
                if (File.Exists(stage))
                    File.Delete(Checked(stage));
            }
        }

        internal static string Digest(byte[] bytes, int count)
        {
            using var hash = SHA256.Create();
            return Hex(hash.ComputeHash(bytes, 0, count));
        }

        private static string Hex(byte[] digest) => BitConverter.ToString(digest).Replace("-", "").ToLowerInvariant();

        // Hash the file as a stream even for the largest allowed screenshots.
        internal static bool Matches(string path, long size, string expected, long maximum)
        {
            if (size < 1 || size > maximum || expected?.Length != 64 || !File.Exists(path))
                return false;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length != size)
                return false;
            using var hash = SHA256.Create();
            return Hex(hash.ComputeHash(stream)) == expected;
        }

        // Check the whole retirement set before removing any attachments.
        // A locked manifest must leave its readable report intact.
        internal static void CheckRemoval(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }

        // A reload can lose the final checkpoint after publication. Reuse only identical,
        // still-live evidence. Unrelated history cleanup is retried after publication.
        internal bool AlreadyPublished(string id, string path, byte[] bytes)
        {
            if (!File.Exists(path))
                return false;
            if (!Matches(path, bytes.Length, Digest(bytes, bytes.Length), bytes.Length))
                throw new InvalidDataException("Published report differs from its terminal checkpoint.");
            try
            {
                if (ReadRetired().Contains(id))
                    throw new InvalidDataException("Published report was retired.");
            }
            catch (IOException)
            {
                // The exact report exists. Let deferred post-publication cleanup retry
                // a busy retirement ledger instead of turning success into failure.
            }
            return true;
        }

        internal string[] Visible(string[] files)
        {
            if (files.Length <= ReportLimit)
                return files;
            // A crash or file lock can interrupt Trim between retirement and deletion.
            // Do not repair on a read or guess which unverified file to hide.
            var retired = ReadRetired();
            var current = files.Where(file => !retired.Contains(Path.GetFileNameWithoutExtension(file))).ToArray();
            if (files.Length != ReportLimit + 1 || current.Length < ReportLimit)
                throw new InvalidDataException("Unverified report history overflow.");
            // Before retirement commits, validate all 21 entries through the normal
            // reader. The caller still returns only its newest 20 completed rows.
            return current;
        }

        internal static void AfterPublication(Action cleanup, bool deferCleanupError)
        {
            try
            {
                cleanup();
            }
            catch (Exception ex) when (deferCleanupError)
            {
                // The committed file is authoritative. Trim runs again before the next write.
                UnityEngine.Debug.LogWarning("Play scenario report committed. Cleanup will retry on the next save. " + ex.Message);
            }
        }

        internal void Trim(string[] files, string currentId, Action<string> delete)
        {
            if (files.Length <= ReportLimit)
                return;
            var retired = ReadRetired();
            if (retired.Contains(currentId))
                throw new InvalidOperationException("Cannot replace a report pending retirement.");
            string oldest = files
                .Where(file => Path.GetFileNameWithoutExtension(file) != currentId)
                .OrderByDescending(file => retired.Contains(Path.GetFileNameWithoutExtension(file)))
                .ThenBy(File.GetLastWriteTimeUtc)
                .ThenByDescending(file => file, StringComparer.Ordinal)
                .First();
            Retire(Path.GetFileNameWithoutExtension(oldest));
            delete(oldest);
        }
    }
}

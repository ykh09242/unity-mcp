using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Services
{
    /// <summary>Immutable, byte-bounded project-local test evidence. Never stores Unity adaptors.</summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal sealed class TestJobResultStore
    {
        internal const long JobLimit = 32 * 1024 * 1024;
        private const int MaxShards = 100;
        private static readonly HashSet<string> ExportNames = new(StringComparer.Ordinal)
        {
            "export.json",
            "export.junit",
            "export.v2.json",
            "export.v2.junit",
            "export.v3.junit",
            "export.v4.junit",
        };

        // Owner, manifest and digest plus one receipt for each allowed export.
        private static int MaxGenerationFiles => 3 + MaxShards + 2 * ExportNames.Count;

        private static bool IsExportFile(string name) =>
            ExportNames.Contains(name.EndsWith(".sha", StringComparison.Ordinal) ? name.Substring(0, name.Length - 4) : name);

        private const long StoreLimit = 128 * 1024 * 1024;
        private const int ShardLimit = 1024 * 1024;
        private static readonly UTF8Encoding Utf8 = new(false, true);
        private readonly string root;
        private readonly string session;
        private readonly object gate = new();
        internal readonly ConditionalWeakTable<JObject, TestJobResultExport.BlockIndex> ExportIndexes = new();
        internal long ExportHashBytes { get; set; }
        internal long ShardReadBytes { get; private set; }
        public long MaximumReadBytes { get; private set; }
        public long MaximumExportTemporaryBytes { get; private set; }

        internal void ObserveExportTemporaryBytes(long bytes) => MaximumExportTemporaryBytes = Math.Max(MaximumExportTemporaryBytes, bytes);

        internal Func<long> Clock { get; set; } = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        public TestJobResultStore(string projectRoot, string sessionId)
        {
            ValidateId(sessionId);
            root = Path.GetFullPath(projectRoot);
            session = sessionId;
            WindowsPathBudget(root);
            SafePathUtility.ResolveWithinRoot(Path.GetPathRoot(root), root);
            Checked(root);
            Cleanup(null, 0, null);
        }

        private string latestGeneration;

        // A partial, callback and merged capture can all belong to one job.
        // Release the older copies only after the new descriptor is durable.
        internal void ConfirmPublished(IEnumerable<JObject> published)
        {
            lock (gate)
            {
                if (latestGeneration == null)
                    return;
                var current = published.FirstOrDefault(x => (string)x?["generation"] == latestGeneration && (string)x["session"] == session);
                if (current == null)
                    return;
                string id = (string)current["job_id"];
                string keep = latestGeneration;
                latestGeneration = null;
                if (!ValidDescriptor(current, id))
                    return;
                string path = DirectoryFor(id, keep);
                if (
                    !OwnedFiles(path, out _, out _, verifyContents: true)
                    || Hash(ReadBytes(Checked(Path.Combine(path, "manifest.json")), 32768)) != (string)current["sha256"]
                )
                    return;
                foreach (var dir in Directory.EnumerateDirectories(Checked("Library/MCPForUnity/TestJobResults")).Take(512))
                {
                    if (Path.GetFileName(dir) == keep || !OwnedFiles(dir, out _, out _))
                        continue;
                    var owner = Owner(dir);
                    if ((string)owner["session"] == session && (string)owner["job_id"] == id)
                        DeleteOwned(dir);
                }
            }
        }

        internal object Gate => gate;

        internal string CheckPath(string path) => Checked(path);

        internal string ExportPath(string id, JObject descriptor, string format) =>
            Checked(Path.Combine(DirectoryFor(id, (string)descriptor["generation"]), "export." + format));

        internal const int HashBytes = 64;

        internal long RemainingExportBudget(string id, JObject descriptor)
        {
            string directory = DirectoryFor(id, (string)descriptor["generation"]);
            if (!OwnedFiles(directory, out var files, out _))
                throw new InvalidDataException("corrupt");
            long bytes = files.Sum(file => new FileInfo(Checked(file)).Length);
            if (bytes + HashBytes > JobLimit)
                throw new InvalidDataException("quota_exceeded");
            Cleanup(id, bytes, (string)descriptor["generation"]);
            return JobLimit - bytes - HashBytes;
        }

        internal void ValidateExportBudget(string id, JObject descriptor, long incoming)
        {
            string directory = DirectoryFor(id, (string)descriptor["generation"]);
            if (!OwnedFiles(directory, out var files, out _))
                throw new InvalidDataException("corrupt");
            // OwnedFiles already includes the staged export. Reserve its receipt once.
            long bytes = files.Sum(file => new FileInfo(Checked(file)).Length) + HashBytes;
            if (bytes > JobLimit || incoming > JobLimit)
                throw new InvalidDataException("quota_exceeded");
            Cleanup(id, bytes, (string)descriptor["generation"]);
        }

        private static void WindowsPathBudget(string fullPath)
        {
            // Portable Unity/Mono compatibility policy, not a claim about every Windows filesystem.
            if (Path.DirectorySeparatorChar == '\\' && fullPath.Length >= 260)
                throw new InvalidDataException("path_limit_exceeded");
        }

        private string Checked(string path)
        {
            WindowsPathBudget(Path.GetFullPath(Path.Combine(root, path)));
            return SafePathUtility.ResolveWithinRoot(root, path);
        }

        internal string DirectoryFor(string id, string generation)
        {
            ValidateId(id);
            ValidateId(generation);
            return Checked($"Library/MCPForUnity/TestJobResults/{generation}");
        }

        private static void ValidateId(string value)
        {
            if (value == null || !Regex.IsMatch(value, "\\A[a-f0-9]{32}\\z"))
                throw new ArgumentException("Invalid test artifact identity.");
        }

        internal static bool ValidDescriptor(JToken token, string jobId)
        {
            try
            {
                if (token is not JObject value || Utf8.GetByteCount(value.ToString(Formatting.None)) > 2048)
                    return false;
                ValidateId((string)value["session"]);
                ValidateId((string)value["generation"]);
                if ((string)value["job_id"] != jobId)
                    return false;
                ValidateId(jobId);
                if (!Regex.IsMatch((string)value["sha256"] ?? "", "\\A[a-f0-9]{64}\\z"))
                    return false;
                foreach (string key in new[] { "completed_unix_ms", "count", "truncated_result_count" })
                    if (value[key]?.Type != JTokenType.Integer || (long)value[key] < 0)
                        return false;
                if ((long)value["count"] > 10000 || (long)value["truncated_result_count"] > (long)value["count"])
                    return false;
                if (value["export_revision"] is JToken revision && (revision.Type != JTokenType.Integer || (long)revision != 2))
                    return false;
                if (value["exports"] != null)
                {
                    if (value["exports"] is not JObject exports || exports.Count > 2)
                        return false;
                    foreach (var entry in exports.Properties())
                        if (
                            (entry.Name != "json" && entry.Name != "junit")
                            || entry.Value is not JObject evidence
                            || evidence["revision"] is JToken exportVersion
                                && (
                                    exportVersion.Type != JTokenType.Integer
                                    || (long)exportVersion != 2 && (entry.Name != "junit" || (long)exportVersion != 3 && (long)exportVersion != 4)
                                )
                            || !Regex.IsMatch((string)evidence["sha256"] ?? "", "\\A[a-f0-9]{64}\\z")
                            || (string)evidence["source_sha256"] != (string)value["sha256"]
                            || evidence["total_bytes"]?.Type != JTokenType.Integer
                            || (long)evidence["total_bytes"] < 0
                            || (long)evidence["total_bytes"] > JobLimit
                        )
                            return false;
                }
                return true;
            }
            catch (Exception error) when (error is ArgumentException || error is InvalidCastException || error is OverflowException)
            {
                return false;
            }
        }

        internal static string Hash(byte[] bytes)
        {
            using var hash = SHA256.Create();
            return string.Concat(hash.ComputeHash(bytes).Select(value => value.ToString("x2")));
        }

        internal static string BoundedText(string text, int maximum, out int originalBytes)
        {
            text ??= string.Empty;
            originalBytes = Encoding.UTF8.GetByteCount(text);
            if (originalBytes <= maximum && originalBytes == text.Length)
                return text;

            int length = 0,
                bytes = 0;
            bool repair = false;
            while (length < text.Length)
            {
                char c = text[length];
                bool pair = char.IsSurrogatePair(text, length);
                int size =
                    pair ? 4
                    : c <= 0x7f ? 1
                    : c <= 0x7ff ? 2
                    : 3;
                if (bytes + size > maximum)
                    break;
                repair |= !pair && char.IsSurrogate(c);
                length += pair ? 2 : 1;
                bytes += size;
            }
            string prefix = length == text.Length ? text : text.Substring(0, length);
            // Preserve replacement of unpaired surrogates before strict JSONL encoding.
            return repair ? Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(prefix)) : prefix;
        }

        internal static JObject Row(TestRunTestResult result, out byte[] line)
        {
            var row = JObject.FromObject(result.ToSerializable(), JsonSerializer.Create());
            var truncated = (JArray)row["truncated_fields"];
            var original = (JObject)row["original_field_bytes"];
            foreach (string key in new[] { "name", "fullName", "state", "message", "stackTrace", "output" })
            {
                int cap =
                    key == "state" ? 128
                    : key == "name" || key == "fullName" ? 2048
                    : 12000;
                string source = (string)row[key];
                string bounded = BoundedText(source, cap, out int bytes);
                if (source != null)
                    row[key] = bounded;
                if (bytes > cap)
                {
                    truncated.Add(key);
                    original[key] = bytes;
                }
            }
            if ((double.IsNaN(result.DurationSeconds) || double.IsInfinity(result.DurationSeconds)) || result.DurationSeconds < 0)
            {
                row["durationSeconds"] = 0;
                truncated.Add("durationSeconds");
            }
            // A control character may take six UTF-8 bytes on the wire. Bound the actual
            // JSON before publishing the row and preserve the original, unescaped sizes.
            string json;
            while (Utf8.GetByteCount(json = row.ToString(Formatting.None)) + 1 > 65536)
            {
                string largest = null;
                int size = 0;
                foreach (string key in new[] { "message", "stackTrace", "output", "name", "fullName" })
                {
                    string value = (string)row[key];
                    if (string.IsNullOrEmpty(value))
                        continue;
                    int candidate = Utf8.GetByteCount(row[key].ToString(Formatting.None));
                    if (candidate > size)
                    {
                        size = candidate;
                        largest = key;
                    }
                }
                if (largest == null)
                    throw new InvalidDataException("quota_exceeded");
                string source = (string)row[largest];
                int length = Utf8.GetByteCount(source);
                row[largest] = BoundedText(source, length / 2, out _);
                if (original[largest] == null)
                {
                    original[largest] = length;
                    truncated.Add(largest);
                }
            }
            line = Utf8.GetBytes(json + "\n");
            return row;
        }

        public JObject Save(string jobId, string mode, TestRunResult result, long completed) =>
            SaveCapture(jobId, mode, result.Summary, result.Results, completed);

        internal JObject SaveCapture(string jobId, string mode, TestRunSummary summary, IEnumerable<TestRunTestResult> rows, long completed)
        {
            lock (gate)
            {
                ValidateId(jobId);
                string generation = Guid.NewGuid().ToString("N");
                string directory = DirectoryFor(jobId, generation);
                if (Directory.Exists(Checked(directory)))
                    throw new IOException("Artifact generation already exists.");
                Directory.CreateDirectory(Checked(directory));
                Checked(directory);
                var shards = new JArray();
                var states = new JObject
                {
                    ["passed"] = 0,
                    ["failed"] = 0,
                    ["skipped"] = 0,
                    ["error"] = 0,
                };
                var buffer = new MemoryStream();
                int truncatedCount = 0;
                int count = 0,
                    shardCount = 0,
                    failures = 0,
                    shardFailures = 0;
                byte[] ownerBytes = Utf8.GetBytes(
                    new JObject
                    {
                        ["version"] = 1,
                        ["session"] = session,
                        ["job_id"] = jobId,
                        ["generation"] = generation,
                    }.ToString(Formatting.None)
                );
                long bytes = ownerBytes.Length;
                void Flush()
                {
                    if (shardCount == 0)
                        return;
                    if (shards.Count >= MaxShards)
                        throw new InvalidDataException("quota_exceeded");
                    byte[] content = buffer.ToArray();
                    string name = shards.Count.ToString("D4") + ".jsonl";
                    WriteNew(Checked(Path.Combine(directory, name)), content);
                    shards.Add(
                        new JObject
                        {
                            ["name"] = name,
                            ["count"] = shardCount,
                            ["failed"] = shardFailures,
                            ["bytes"] = content.Length,
                            ["sha256"] = Hash(content),
                        }
                    );
                    buffer.SetLength(0);
                    shardCount = shardFailures = 0;
                }
                try
                {
                    WriteNew(Checked(Path.Combine(directory, ".owner.json")), ownerBytes);
                    foreach (var result in rows)
                    {
                        if (++count > 10000)
                            throw new InvalidDataException("quota_exceeded");
                        JObject row = Row(result, out byte[] line);
                        if (((JArray)row["truncated_fields"]).Count > 0)
                            truncatedCount++;
                        string state = ((string)row["state"] ?? "").ToLowerInvariant();
                        string category =
                            state == "passed" ? "passed"
                            : state == "failed" ? "failed"
                            : state == "skipped" || state == "ignored" || state == "inconclusive" ? "skipped"
                            : "error";
                        states[category] = (int)states[category] + 1;
                        if (line.Length > 65536 || bytes + line.Length > JobLimit)
                            throw new InvalidDataException("quota_exceeded");
                        if (shardCount == 100 || buffer.Length + line.Length > ShardLimit)
                            Flush();
                        buffer.Write(line, 0, line.Length);
                        bytes += line.Length;
                        shardCount++;
                        if (!string.Equals((string)row["state"], "Passed", StringComparison.OrdinalIgnoreCase))
                        {
                            shardFailures++;
                            failures++;
                        }
                    }
                    Flush();
                    var manifest = new JObject
                    {
                        ["version"] = 1,
                        ["session"] = session,
                        ["job_id"] = jobId,
                        ["generation"] = generation,
                        ["mode"] = mode,
                        ["completed_unix_ms"] = completed,
                        ["summary"] = JObject.FromObject(summary.ToSerializable(), JsonSerializer.Create()),
                        ["truncated_result_count"] = truncatedCount,
                        ["state_counts"] = states,
                        ["count"] = count,
                        ["failed_count"] = failures,
                        ["shards"] = shards,
                    };
                    byte[] encoded = Utf8.GetBytes(manifest.ToString(Formatting.None));
                    const int receiptBytes = HashBytes;
                    if (encoded.Length > 32768 || bytes + encoded.Length + receiptBytes > JobLimit)
                        throw new InvalidDataException("quota_exceeded");
                    Cleanup(jobId, bytes + encoded.Length + receiptBytes, generation);
                    PublishWithReceipt(
                        Checked(Path.Combine(directory, "manifest.json")),
                        Checked(Path.Combine(directory, ".manifest.sha")),
                        Hash(encoded),
                        () => WriteNew(Checked(Path.Combine(directory, "manifest.json")), encoded)
                    );
                    latestGeneration = generation;
                    return new JObject
                    {
                        ["session"] = session,
                        ["job_id"] = jobId,
                        ["generation"] = generation,
                        ["sha256"] = Hash(encoded),
                        ["completed_unix_ms"] = completed,
                        ["count"] = count,
                        ["truncated_result_count"] = truncatedCount,
                        ["status"] = TestJobManager.ClassifySummary(summary).ToString().ToLowerInvariant(),
                        ["finished_unix_ms"] = completed,
                    };
                }
                catch
                {
                    if (Directory.Exists(Checked(directory)))
                        RollBackUnpublished(directory, ownerBytes, shards);
                    throw;
                }
                finally
                {
                    buffer.Dispose();
                }
            }
        }

        internal void PublishWithReceipt(string path, string receipt, string hash, Action publish)
        {
            var digest = Utf8.GetBytes(hash);
            WriteNew(Checked(receipt), digest);
            try
            {
                publish();
            }
            catch
            {
                try
                {
                    if (!File.Exists(Checked(path)) && ReadBytes(Checked(receipt), HashBytes).SequenceEqual(digest))
                        File.Delete(Checked(receipt));
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) { }
                throw;
            }
        }

        internal void WriteNew(string path, byte[] content)
        {
            string temporary = Checked(Path.Combine(Path.GetDirectoryName(path), "." + Guid.NewGuid().ToString("N") + ".tmp"));
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(content, 0, content.Length);
                    file.Flush();
                }
                File.Move(Checked(temporary), Checked(path));
            }
            finally
            {
                if (File.Exists(Checked(temporary)))
                    File.Delete(Checked(temporary));
            }
        }

        private FileStream OpenRead(string path)
        {
            try
            {
                return new FileStream(Checked(path), FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            catch (DirectoryNotFoundException error)
            {
                throw new FileNotFoundException("missing", error);
            }
        }

        internal byte[] ReadBytes(string path, int limit)
        {
            Checked(path);
            using var file = OpenRead(path);
            if (file.Length > limit)
                throw new InvalidDataException("corrupt");
            using var output = new MemoryStream();
            byte[] buffer = new byte[8192];
            int read;
            while ((read = file.Read(buffer, 0, Math.Min(buffer.Length, limit + 1 - (int)output.Length))) > 0)
            {
                if (output.Length + read > limit)
                    throw new InvalidDataException("corrupt");
                output.Write(buffer, 0, read);
            }
            MaximumReadBytes = Math.Max(MaximumReadBytes, output.Length);
            return output.ToArray();
        }

        private static JObject Parse(string text)
        {
            using var reader = new JsonTextReader(new StringReader(text)) { DateParseHandling = DateParseHandling.None, MaxDepth = 32 };
            var value = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            if (reader.Read())
                throw new InvalidDataException("corrupt");
            return value;
        }

        internal JObject Manifest(string jobId, JObject descriptor)
        {
            if ((string)descriptor?["session"] != session || (string)descriptor?["job_id"] != jobId)
                throw new ArgumentException("Test result descriptor belongs to another job or session.");
            if (!ValidDescriptor(descriptor, jobId))
                throw new InvalidDataException("corrupt");
            string generation = (string)descriptor?["generation"];
            JObject owner = Owner(DirectoryFor(jobId, generation));
            if ((string)owner["session"] != session || (string)owner["job_id"] != jobId)
                throw new InvalidDataException("corrupt");
            byte[] bytes = ReadBytes(Checked(Path.Combine(DirectoryFor(jobId, generation), "manifest.json")), 32768);
            if (Hash(bytes) != (string)descriptor["sha256"])
                throw new InvalidDataException("corrupt");
            JObject value = Parse(Utf8.GetString(bytes));
            ValidateManifest(value, session, jobId, generation);
            if (Clock() - (long)value["completed_unix_ms"] > 86400000)
                throw new FileNotFoundException("evicted");
            return value;
        }

        private static void ValidateManifest(JObject value, string session, string jobId, string generation)
        {
            if (
                (int?)value["version"] != 1
                || (string)value["session"] != session
                || (string)value["job_id"] != jobId
                || (string)value["generation"] != generation
                || value["shards"] is not JArray shards
                || shards.Count > MaxShards
                || (int?)value["count"] < 0
                || (int?)value["count"] > 10000
            )
                throw new InvalidDataException("corrupt");
            int total = 0,
                failed = 0,
                index = 0;
            if (value["count"]?.Type != JTokenType.Integer || value["failed_count"]?.Type != JTokenType.Integer)
                throw new InvalidDataException("corrupt");
            foreach (JToken token in shards)
            {
                if (
                    token is not JObject shard
                    || (string)shard["name"] != (index++).ToString("D4") + ".jsonl"
                    || shard["count"]?.Type != JTokenType.Integer
                    || (int)shard["count"] < 1
                    || (int)shard["count"] > 100
                    || shard["failed"]?.Type != JTokenType.Integer
                    || (int)shard["failed"] < 0
                    || (int)shard["failed"] > (int)shard["count"]
                    || shard["bytes"]?.Type != JTokenType.Integer
                    || (int)shard["bytes"] < 1
                    || (int)shard["bytes"] > ShardLimit
                    || !Regex.IsMatch((string)shard["sha256"] ?? "", "\\A[a-f0-9]{64}\\z")
                )
                    throw new InvalidDataException("corrupt");
                total += (int)shard["count"];
                failed += (int)shard["failed"];
            }
            if (total != (int)value["count"] || failed != (int)value["failed_count"])
                throw new InvalidDataException("corrupt");
        }

        internal IEnumerable<JObject> Rows(string jobId, JObject descriptor)
        {
            JObject manifest = Manifest(jobId, descriptor);
            foreach (JObject shard in manifest["shards"])
            foreach (JObject row in ReadShard(jobId, descriptor, shard))
                yield return row;
        }

        private List<JObject> ReadShard(string id, JObject descriptor, JObject shard)
        {
            string name = (string)shard["name"];
            if (name == null || !Regex.IsMatch(name, "\\A[0-9]{4}\\.jsonl\\z"))
                throw new InvalidDataException("corrupt");
            byte[] bytes = ReadBytes(Checked(Path.Combine(DirectoryFor(id, (string)descriptor["generation"]), name)), ShardLimit);
            ShardReadBytes += bytes.Length;
            if (bytes.Length != (int)shard["bytes"] || Hash(bytes) != (string)shard["sha256"])
                throw new InvalidDataException("corrupt");
            var rows = new List<JObject>();
            using var reader = new StringReader(Utf8.GetString(bytes));
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                if (rows.Count >= 100 || Utf8.GetByteCount(line) > 65536)
                    throw new InvalidDataException("corrupt");
                JObject row = Parse(line);
                if (
                    row["name"]?.Type != JTokenType.String
                    || row["fullName"]?.Type != JTokenType.String
                    || row["state"]?.Type != JTokenType.String
                    || row["durationSeconds"] == null
                    || row["durationSeconds"].Type != JTokenType.Float && row["durationSeconds"].Type != JTokenType.Integer
                    || double.IsNaN((double)row["durationSeconds"])
                    || double.IsInfinity((double)row["durationSeconds"])
                    || (double)row["durationSeconds"] < 0
                )
                    throw new InvalidDataException("corrupt");
                rows.Add(row);
            }
            if (rows.Count != (int)shard["count"])
                throw new InvalidDataException("corrupt");

            return rows;
        }

        public JObject ReadPage(string jobId, JObject descriptor, int pageSize, string cursor, bool failedOnly)
        {
            lock (gate)
            {
                if (pageSize < 1 || pageSize > 100)
                    throw new ArgumentException("page_size must be 1..100.");
                JObject manifest = Manifest(jobId, descriptor);
                string identity = jobId + ":" + (string)descriptor["generation"] + ":" + (failedOnly ? "f" : "a") + ":";
                int offset = 0;
                if (
                    cursor != null
                    && (
                        !cursor.StartsWith(identity, StringComparison.Ordinal)
                        || !int.TryParse(cursor.Substring(identity.Length), out offset)
                        || offset < 0
                        || offset > (int)manifest["count"]
                    )
                )
                    throw new ArgumentException("Invalid or stale test result cursor.");
                int position = 0,
                    emittedBytes = 0;
                var items = new JArray();
                bool more = false;
                foreach (JObject shard in manifest["shards"])
                {
                    int count = (int)shard["count"];
                    if (position + count <= offset || failedOnly && (int)shard["failed"] == 0)
                    {
                        position += count;
                        continue;
                    }
                    foreach (JObject row in ReadShard(jobId, descriptor, shard))
                    {
                        int index = position++;
                        if (index < offset || failedOnly && string.Equals((string)row["state"], "Passed", StringComparison.OrdinalIgnoreCase))
                            continue;
                        int size = Utf8.GetByteCount(row.ToString(Formatting.None));
                        if (items.Count >= pageSize || emittedBytes + size > 500000)
                        {
                            more = true;
                            offset = index;
                            break;
                        }
                        items.Add(row);
                        emittedBytes += size;
                        offset = index + 1;
                    }
                    if (more)
                        break;
                }
                return new JObject
                {
                    ["items"] = items,
                    ["total_count"] = manifest[failedOnly ? "failed_count" : "count"],
                    ["has_more"] = more,
                    ["next_cursor"] = more ? identity + offset : null,
                    ["generation"] = descriptor["generation"],
                };
            }
        }

        internal IReadOnlyList<TestRunTestResult> Results(string id, JObject descriptor) => new StoredResults(this, id, descriptor);

        private sealed class StoredResults : IReadOnlyList<TestRunTestResult>
        {
            private readonly TestJobResultStore owner;
            private readonly string id;
            private readonly JObject descriptor;

            public StoredResults(TestJobResultStore owner, string id, JObject descriptor)
            {
                this.owner = owner;
                this.id = id;
                this.descriptor = descriptor;
            }

            public int Count => (int)descriptor["count"];
            public TestRunTestResult this[int index] => this.Skip(index).First();

            public IEnumerator<TestRunTestResult> GetEnumerator()
            {
                foreach (JObject row in owner.Rows(id, descriptor))
                    yield return new TestRunTestResult(
                        (string)row["name"],
                        (string)row["fullName"],
                        (string)row["state"],
                        (double)row["durationSeconds"],
                        (string)row["message"],
                        (string)row["stackTrace"],
                        (string)row["output"],
                        (string)row["testId"],
                        (string)row["reloadIdentity"],
                        (int?)row["identityGeneration"] ?? 0,
                        row["truncated_fields"]?.HasValues == true ? row["truncated_fields"].ToObject<string[]>(JsonSerializer.Create()) : null,
                        row["original_field_bytes"]?.HasValues == true
                            ? row["original_field_bytes"].ToObject<Dictionary<string, int>>(JsonSerializer.Create())
                            : null
                    );
            }

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        private JObject Owner(string directory)
        {
            JObject value = Parse(Utf8.GetString(ReadBytes(Checked(Path.Combine(directory, ".owner.json")), 512)));
            if (
                value.Count != 4
                || value["version"]?.Type != JTokenType.Integer
                || (int?)value["version"] != 1
                || (string)value["generation"] != Path.GetFileName(directory)
            )
                throw new InvalidDataException("corrupt");
            ValidateId((string)value["session"]);
            ValidateId((string)value["job_id"]);
            ValidateId((string)value["generation"]);
            return value;
        }

        // Before commit, only remove the exact files written by this SaveCapture.
        // A later process has no such evidence for a manifest-less directory.
        private void RollBackUnpublished(string directory, byte[] owner, JArray shards)
        {
            try
            {
                if (File.Exists(Checked(Path.Combine(directory, "manifest.json"))) || File.Exists(Checked(Path.Combine(directory, ".manifest.sha"))))
                    return;
                var files = new List<string>();
                string marker = Checked(Path.Combine(directory, ".owner.json"));
                if (!ReadBytes(marker, 512).SequenceEqual(owner))
                    return;
                foreach (JObject shard in shards)
                {
                    var path = Checked(Path.Combine(directory, (string)shard["name"]));
                    if (Hash(ReadBytes(path, ShardLimit)) != (string)shard["sha256"])
                        return;
                    files.Add(path);
                }
                if (Directory.EnumerateFileSystemEntries(Checked(directory)).Count() != files.Count + 1)
                    return;
                foreach (string path in files)
                    File.Delete(Checked(path));
                File.Delete(Checked(marker));
                Directory.Delete(Checked(directory));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) { }
        }

        private bool VerifiedExport(string path)
        {
            using var source = OpenRead(path);
            if (source.Length > JobLimit)
                return false;
            using var hash = SHA256.Create();
            return string.Concat(hash.ComputeHash(source).Select(x => x.ToString("x2"))) == Utf8.GetString(ReadBytes(path + ".sha", 64));
        }

        // A whole generation is preflighted before mutation. Unknown/unmarked/link-bearing
        // directories are never adopted merely because their names resemble our identifiers.
        private bool OwnedFiles(string directory, out List<string> files, out long completed, bool verifyContents = false)
        {
            files = new List<string>();
            completed = 0;
            try
            {
                Checked(directory);
                JObject owner = Owner(directory);
                var allowed = new HashSet<string>(StringComparer.Ordinal) { ".owner.json", "manifest.json", ".manifest.sha" };
                string manifestPath = Checked(Path.Combine(directory, "manifest.json"));
                if (!File.Exists(manifestPath))
                    return false;
                {
                    byte[] bytes = ReadBytes(manifestPath, 32768);
                    if (verifyContents && Hash(bytes) != Utf8.GetString(ReadBytes(Checked(Path.Combine(directory, ".manifest.sha")), 64)))
                        return false;
                    JObject manifest = Parse(Utf8.GetString(bytes));
                    var descriptor = new JObject
                    {
                        ["session"] = owner["session"],
                        ["job_id"] = owner["job_id"],
                        ["generation"] = owner["generation"],
                        ["sha256"] = Hash(bytes),
                        ["completed_unix_ms"] = manifest["completed_unix_ms"],
                        ["count"] = manifest["count"],
                        ["truncated_result_count"] = manifest["truncated_result_count"],
                    };
                    if (!ValidDescriptor(descriptor, (string)owner["job_id"]))
                        return false;
                    ValidateManifest(manifest, (string)owner["session"], (string)owner["job_id"], (string)owner["generation"]);
                    int index = 0;
                    foreach (JToken shard in (JArray)manifest["shards"])
                    {
                        string name = (index++).ToString("D4") + ".jsonl";
                        if ((string)shard["name"] != name)
                            return false;
                        // Verify only the eviction candidate, before deleting any member of the generation.
                        if (verifyContents)
                        {
                            var content = ReadBytes(Checked(Path.Combine(directory, name)), ShardLimit);
                            if (content.Length != (int)shard["bytes"] || Hash(content) != (string)shard["sha256"])
                                return false;
                        }
                        allowed.Add(name);
                    }
                    completed = (long)manifest["completed_unix_ms"];
                }
                foreach (string entry in Directory.EnumerateFileSystemEntries(Checked(directory)))
                {
                    if (files.Count >= MaxGenerationFiles)
                        return false;
                    string safe = Checked(entry);
                    if ((File.GetAttributes(safe) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                        return false;
                    string name = Path.GetFileName(safe);
                    if (name.StartsWith("export.", StringComparison.Ordinal))
                    {
                        bool receipt = name.EndsWith(".sha", StringComparison.Ordinal);
                        string export = receipt ? name.Substring(0, name.Length - 4) : name;
                        if (!IsExportFile(name))
                            return false;
                        if (verifyContents && (receipt ? !File.Exists(Checked(Path.Combine(directory, export))) : !VerifiedExport(safe)))
                            return false;
                    }
                    else if (!allowed.Contains(name) && (verifyContents || !Regex.IsMatch(name, @"\A\.[a-f0-9]{32}\.tmp\z")))
                        return false;
                    files.Add(safe);
                }
                return true;
            }
            catch (Exception error)
                when (error is IOException
                    || error is InvalidDataException
                    || error is JsonException
                    || error is ArgumentException
                    || error is UnauthorizedAccessException
                    || error is InvalidCastException
                    || error is OverflowException
                )
            {
                return false;
            }
        }

        private const string RetirementFile = ".retiring.json";

        private string RetirementHash(string path, FileShare share = FileShare.None)
        {
            using var file = new FileStream(Checked(path), FileMode.Open, FileAccess.Read, share);
            if (file.Length > JobLimit)
                throw new InvalidDataException("Result file exceeds retention limit.");
            using var hash = SHA256.Create();
            return string.Concat(hash.ComputeHash(file).Select(x => x.ToString("x2")));
        }

        // Once retirement starts, a crash can leave any subset of the original generation.
        // Only resume deletion of the exact verified bytes. Never adopt later additions.
        private bool DeleteOwned(string directory)
        {
            try
            {
                string marker = Checked(Path.Combine(directory, RetirementFile));
                JObject pending;
                if (!File.Exists(marker))
                {
                    if (!OwnedFiles(directory, out var files, out _, verifyContents: true))
                        return false;
                    pending = new JObject();
                    foreach (var file in files)
                        pending[Path.GetFileName(file)] = RetirementHash(file, FileShare.Read);
                    WriteNew(marker, Utf8.GetBytes(new JObject { ["owner"] = Owner(directory), ["files"] = pending }.ToString(Formatting.None)));
                }
                else
                {
                    var record = Parse(Utf8.GetString(ReadBytes(marker, 32768)));
                    if (
                        record["owner"] is not JObject identity
                        || (string)identity["generation"] != Path.GetFileName(directory)
                        || record["files"] is not JObject recorded
                        || recorded.Count > MaxGenerationFiles
                        || recorded["manifest.json"] == null
                        || recorded[".owner.json"] == null
                        || recorded[".manifest.sha"] == null
                    )
                        return false;
                    pending = recorded;
                    if (File.Exists(Checked(Path.Combine(directory, ".owner.json"))) && !JToken.DeepEquals(Owner(directory), identity))
                        return false;
                }
                var remaining = new List<string>();
                foreach (var file in Directory.EnumerateFileSystemEntries(Checked(directory)))
                {
                    string name = Path.GetFileName(file);
                    if (name == RetirementFile)
                        continue;
                    if (
                        remaining.Count >= MaxGenerationFiles
                        || pending[name]?.Type != JTokenType.String
                        || (!IsExportFile(name) && !Regex.IsMatch(name, @"\A(?:\.owner\.json|manifest\.json|\.manifest\.sha|[0-9]{4}\.jsonl)\z"))
                        || RetirementHash(file) != (string)pending[name]
                    )
                        return false;
                    remaining.Add(file);
                }
                foreach (string file in remaining.OrderBy(x => Path.GetFileName(x) == ".owner.json"))
                    File.Delete(Checked(file));
                File.Delete(marker);
                Directory.Delete(Checked(directory));
                return true;
            }
            catch (Exception error)
                when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException or InvalidCastException)
            {
                return false;
            }
        }

        private void Cleanup(string protectedId, long incoming, string protectedGeneration)
        {
            string basePath = Checked("Library/MCPForUnity/TestJobResults");
            if (!Directory.Exists(basePath))
                return;
            var entries = new List<(string Path, long Time, long Bytes, string Job)>();
            long deferredBytes = 0;
            int visited = 0;
            foreach (string generation in Directory.EnumerateDirectories(Checked(basePath)))
            {
                if (++visited > 512)
                    throw new InvalidDataException("quota_exceeded");
                if (!Regex.IsMatch(Path.GetFileName(generation), "\\A[a-f0-9]{32}\\z") || Path.GetFileName(generation) == protectedGeneration)
                    continue;
                if (File.Exists(Checked(Path.Combine(generation, RetirementFile))))
                {
                    if (!DeleteOwned(generation))
                    {
                        int count = 0;
                        foreach (var member in Directory.EnumerateFileSystemEntries(Checked(generation)))
                        {
                            if (++count > MaxGenerationFiles + 1)
                                throw new InvalidDataException("quota_exceeded");
                            deferredBytes = checked(deferredBytes + new FileInfo(Checked(member)).Length);
                        }
                    }
                    continue;
                }
                if (!OwnedFiles(generation, out var files, out long completed))
                    continue;
                var owner = Owner(generation);
                entries.Add(
                    (generation, completed, files.Sum(file => new FileInfo(Checked(file)).Length), (string)owner["session"] + "/" + (string)owner["job_id"])
                );
            }
            long total = checked(entries.Sum(e => e.Bytes) + incoming + deferredBytes);
            var protectedJob = protectedGeneration == null ? null : session + "/" + protectedId;
            var jobs = entries.GroupBy(e => e.Job).ToDictionary(g => g.Key, g => g.Max(e => e.Time));
            if (protectedJob != null)
                jobs[protectedJob] = long.MaxValue;
            var evict = jobs.OrderByDescending(e => e.Value).ThenByDescending(e => e.Key, StringComparer.Ordinal).Skip(10).Select(e => e.Key).ToHashSet();
            foreach (var entry in entries.OrderBy(e => e.Time).ThenBy(e => e.Path, StringComparer.Ordinal))
            {
                if (Clock() - entry.Time <= 86400000 && total <= StoreLimit && !evict.Contains(entry.Job))
                    continue;
                if (entry.Job == protectedJob && Clock() - entry.Time <= 86400000)
                    continue;
                if (!DeleteOwned(entry.Path))
                {
                    // Do not evict a younger, still-visible job to compensate for this conflict.
                    UnityEngine.Debug.LogWarning("Preserved a test result generation whose contents could not be verified.");
                    if (total > StoreLimit)
                        throw new InvalidDataException("quota_exceeded");
                    continue;
                }
                total -= entry.Bytes;
            }
            if (total > StoreLimit)
                throw new InvalidDataException("quota_exceeded");
        }
    }
}

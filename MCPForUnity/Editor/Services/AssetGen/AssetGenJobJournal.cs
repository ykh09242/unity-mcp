using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Services.AssetGen
{
    /// <summary>Durable continuation evidence; never stores provider credentials or opaque responses.</summary>
    internal sealed class AssetGenJobJournal : IDisposable
    {
        internal sealed class BusyCheckpointException : IOException
        {
            internal BusyCheckpointException(Exception inner)
                : base("A checkpoint is temporarily unreadable.", inner) { }
        }

        private const int EnvelopeBytes = AssetGenJobCheckpoint.MaxRecordBytes + 4096;
        private readonly string root;
        private readonly string owner;
        private readonly string instance;
        private readonly Func<DateTimeOffset> utc;
        private ExclusiveFileLease lease;
        private bool loaded;
        private string indexHash;
        private string[] ids = Array.Empty<string>();
        private readonly Dictionary<string, string> hashes = new(StringComparer.Ordinal);

        // Retirements share the index commit. Interrupted file deletion is retried only
        // for the exact owned terminal envelope, including across an Editor restart.
        private Dictionary<string, string> retired = new(StringComparer.OrdinalIgnoreCase);

        // Deletion can finish before SessionState catches up with this index.
        private HashSet<string> publishedRetirements = new(StringComparer.OrdinalIgnoreCase);

        internal bool WasRetired(string id) => publishedRetirements.Contains(id);

        private readonly Dictionary<string, string> fingerprints = new(StringComparer.Ordinal);
        private readonly Dictionary<string, PublicationAttempt> pendingPublications = new(StringComparer.Ordinal);
        internal Action<string> AfterPublicationForTests;

        private sealed class PublicationAttempt
        {
            internal string ExpectedHash;
            internal string PublishedHash;
            internal string PreimageHash;
            internal string Stage;
            internal string Backup;
            internal PublicationAttempt Previous;

            internal PublicationAttempt WithoutPrevious() =>
                new PublicationAttempt
                {
                    ExpectedHash = ExpectedHash,
                    PublishedHash = PublishedHash,
                    PreimageHash = PreimageHash,
                    Stage = Stage,
                    Backup = Backup,
                };
        }

        internal AssetGenJobJournal(string root, string owner, string instance, Func<DateTimeOffset> utc)
        {
            this.root = Path.GetFullPath(root);
            if (!AssetGenJobCheckpoint.Hex(owner, 64) || !AssetGenJobCheckpoint.Hex(instance, 32))
                throw new IOException("Invalid journal ownership.");
            this.owner = owner;
            this.instance = instance;
            this.utc = utc;
        }

        private string PathFor(string name) => SafePathUtility.ResolveWithinRoot(root, name);

        private static string Hash(string text) => AtomicAssetFile.Digest(Encoding.UTF8.GetBytes(text));

        private static bool Terminal(int state) =>
            state == (int)AssetGenJobState.Done || state == (int)AssetGenJobState.Failed || state == (int)AssetGenJobState.Canceled;

        private static string Fingerprint(JObject job) =>
            ((string)job["_resume_v1"]?["Revision"] ?? "") + "/" + (int)job["State"] + "/" + (string)job["RecoveryCode"];

        private static string ReadText(string path, int maximum)
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (input.Length > maximum)
                throw new InvalidDataException("Journal metadata exceeds its schema bound.");
            using var reader = new StreamReader(input, new UTF8Encoding(false, true));
            return reader.ReadToEnd();
        }

        private JObject Parse(string text)
        {
            using var source = new StringReader(text);
            using var reader = new JsonTextReader(source) { MaxDepth = AssetGenJobCheckpoint.MaxDepth + 2, DateParseHandling = DateParseHandling.None };
            var value = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            if (reader.Read() || value["schema"]?.Type != JTokenType.Integer || (int)value["schema"] != 1 || (string)value["owner"] != owner)
                throw new IOException("Journal identity or schema is unverified.");
            return value;
        }

        private bool Initialize(bool create)
        {
            if (loaded)
            {
                lease.Verify();
                return true;
            }
            if (!Directory.Exists(root) && !create)
                return false;
            if (create)
                Directory.CreateDirectory(root);
            lease ??= ExclusiveFileLease.Acquire(PathFor("owner.lock"));
            try
            {
                string path = PathFor("index.json");
                if (File.Exists(path))
                {
                    string text = ReadText(path, AssetGenJobCheckpoint.MaxIndexBytes);
                    var index = Parse(text);
                    if (
                        index["ids"] is not JArray values
                        || values.Count > AssetGenJobCheckpoint.MaxActive + AssetGenJobManager.MaxTerminalJobs
                        || values.Any(v => v.Type != JTokenType.String || !AssetGenJobCheckpoint.Hex((string)v, 32))
                    )
                        throw new IOException("Journal index is unverified.");
                    ids = values.Values<string>().ToArray();
                    if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
                        throw new IOException("Duplicate journal identity.");
                    if (index.TryGetValue("retired", out JToken pending))
                    {
                        if (pending is not JObject entries || entries.Count > AssetGenJobManager.MaxTerminalJobs)
                            throw new IOException("Invalid journal retirements.");
                        foreach (var entry in entries.Properties())
                        {
                            if (
                                !AssetGenJobCheckpoint.Hex(entry.Name, 32)
                                || entry.Value.Type != JTokenType.String
                                || !AssetGenJobCheckpoint.Hex((string)entry.Value, 64)
                                || ids.Contains(entry.Name, StringComparer.OrdinalIgnoreCase)
                                || retired.ContainsKey(entry.Name)
                            )
                                throw new IOException("Invalid journal retirement identity.");
                            retired.Add(entry.Name, (string)entry.Value);
                        }
                    }
                    // Displacement suppresses stale SessionState even without a
                    // deletion receipt for missing or unverifiable evidence.
                    if (index.TryGetValue("displaced", out var displaced))
                    {
                        if (
                            displaced is not JArray removed
                            || removed.Count > AssetGenJobManager.MaxTerminalJobs + AssetGenJobCheckpoint.MaxActive
                            || removed.Any(x =>
                                x.Type != JTokenType.String
                                || !AssetGenJobCheckpoint.Hex((string)x, 32)
                                || ids.Contains((string)x, StringComparer.OrdinalIgnoreCase)
                            )
                        )
                            throw new IOException("Invalid displaced journal identity.");
                        publishedRetirements.UnionWith(removed.Values<string>());
                    }
                    publishedRetirements.UnionWith(retired.Keys);
                    indexHash = Hash(text);
                }
                else if (Directory.EnumerateFiles(root, "*.json").Any(p => AssetGenJobCheckpoint.Hex(Path.GetFileNameWithoutExtension(p), 32)))
                    throw new IOException("Journal index is missing; retained work must be inspected before new admission.");
                loaded = true;
                RetryRetirements();
                return true;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal List<JObject> Read(double now)
        {
            if (!Initialize(false) || indexHash == null)
                return null; // Same-process legacy SessionState can still migrate.
            var records = new List<JObject>(ids.Length);
            foreach (string id in ids)
            {
                bool reading = true;
                try
                {
                    string text = ReadText(PathFor(id + ".json"), EnvelopeBytes);
                    reading = false;
                    var envelope = Parse(text);
                    if (
                        envelope["job"] is not JObject job
                        || (string)job["JobId"] != id
                        || job["State"]?.Type != JTokenType.Integer
                        || !Enum.IsDefined(typeof(AssetGenJobState), (int)job["State"])
                    )
                        throw new IOException("Journal job identity is unverified.");
                    hashes[id] = Hash(text);
                    fingerprints[id] = Fingerprint(job);
                    if (!Terminal((int)job["State"]))
                    {
                        if (
                            !AssetGenJobCheckpoint.Hex((string)envelope["instance"], 32)
                            || envelope["monotonic"]?.Type is not (JTokenType.Float or JTokenType.Integer)
                            || envelope["utc"]?.Type is not (JTokenType.Float or JTokenType.Integer)
                        )
                            throw new IOException("Missing execution clock evidence.");
                        double observed = (double)envelope["monotonic"],
                            savedUtc = (double)envelope["utc"];
                        if (!AssetGenJobCheckpoint.Finite(observed) || observed < 0 || !AssetGenJobCheckpoint.Finite(savedUtc) || savedUtc < 0)
                            throw new IOException("Invalid execution clock evidence.");
                        var cp = AssetGenJobCheckpoint.Read(job, id, observed) ?? throw new IOException("Missing continuation checkpoint.");
                        if ((string)envelope["instance"] != instance)
                        {
                            double elapsed = utc().ToUnixTimeMilliseconds() / 1000d - savedUtc;
                            if (elapsed < 0)
                            {
                                records.Add(Failure(id, "checkpoint_clock_uncertain"));
                                continue;
                            }
                            double remaining = Math.Max(0, cp.Deadline - observed - elapsed);
                            cp.StartedAt = now;
                            cp.Deadline = now + remaining;
                            if (cp.ReadNotBefore > 0)
                                cp.ReadNotBefore = now + Math.Max(0, cp.ReadNotBefore - observed - elapsed);
                            AssetGenJobCheckpoint.WriteResume(job, cp);
                        }
                        if (!cp.Validate(id, now))
                            throw new IOException("Execution clock could not be reconciled.");
                    }
                    records.Add(job);
                }
                // Read contention cannot turn an active job into evictable terminal history.
                catch (Exception ex) when (reading && (ex is UnauthorizedAccessException || (ex is IOException && ex is not FileNotFoundException)))
                {
                    throw new BusyCheckpointException(ex);
                }
                catch (Exception ex)
                    when (ex is IOException
                        || ex is InvalidDataException
                        || ex is UnauthorizedAccessException
                        || ex is JsonException
                        || ex is ArgumentException
                        || ex is InvalidCastException
                        || ex is FormatException
                        || ex is OverflowException
                        || ex is InvalidOperationException
                    )
                {
                    hashes.Remove(id);
                    fingerprints.Remove(id);
                    records.Add(Failure(id, "checkpoint_invalid"));
                }
            }
            return records;
        }

        private static JObject Failure(string id, string code) =>
            new JObject
            {
                ["JobId"] = id,
                ["State"] = (int)AssetGenJobState.Failed,
                ["RecoveryState"] = "unavailable",
                ["RecoveryCode"] = code,
                ["Error"] = AssetGenJobCheckpoint.ErrorSummary(code),
            };

        internal void Save(JObject job, IEnumerable<string> order, double now, bool required)
        {
            string id = (string)job["JobId"];
            if (!AssetGenJobCheckpoint.Hex(id, 32))
                throw new IOException("Invalid journal job identity.");
            Initialize(true);
            lease.Verify();
            string fingerprint = Fingerprint(job);
            if (!required && fingerprints.TryGetValue(id, out string previous) && previous == fingerprint)
                return;
            string[] next = order.Where(value => AssetGenJobCheckpoint.Hex(value, 32)).ToArray();
            if (
                next.Length > AssetGenJobCheckpoint.MaxActive + AssetGenJobManager.MaxTerminalJobs
                || !next.Contains(id)
                || next.Any(value => !AssetGenJobCheckpoint.Hex(value, 32))
                || next.Distinct(StringComparer.Ordinal).Count() != next.Length
            )
                throw new IOException("Invalid journal index.");
            bool saved = false;
            void SaveRecord()
            {
                var envelope = new JObject
                {
                    ["schema"] = 1,
                    ["owner"] = owner,
                    ["instance"] = instance,
                    ["monotonic"] = now,
                    ["utc"] = utc().ToUnixTimeMilliseconds() / 1000d,
                    ["job"] = job,
                };
                hashes.TryGetValue(id, out string expected);
                hashes[id] = Publish(id + ".json", envelope.ToString(Formatting.None), expected, EnvelopeBytes);
                saved = true;
            }

            if (indexHash == null || !ids.SequenceEqual(next))
            {
                if (!pendingPublications.ContainsKey("index.json"))
                    RetryRetirements();
                var pending = new Dictionary<string, string>(retired, StringComparer.OrdinalIgnoreCase);
                foreach (var current in next)
                    pending.Remove(current);
                var removed = ids.Except(next, StringComparer.OrdinalIgnoreCase).ToArray();
                foreach (var old in removed)
                    if (hashes.TryGetValue(old, out var digest))
                        pending[old] = digest;
                if (pending.Count > AssetGenJobManager.MaxTerminalJobs)
                    throw new IOException("Journal retirement backlog is full. Release locked reports before adding jobs.");
                var index = new JObject
                {
                    ["schema"] = 1,
                    ["owner"] = owner,
                    ["ids"] = new JArray(next),
                    ["displaced"] = new JArray(removed),
                    ["retired"] = JObject.FromObject(pending, JsonSerializer.Create()),
                };
                // Existing jobs are already discoverable. Persist a transition before it
                // can displace an older receipt, even when cancellation must be retried.
                if (ids.Contains(id) && removed.Length > 0)
                {
                    // An interruption after the record write must also retain this job
                    // on restoration. Reorder first, without dropping any older receipt.
                    if (ids.Last() != id || pendingPublications.ContainsKey("index.json"))
                    {
                        var staged = ids.Where(value => value != id).Concat(new[] { id }).ToArray();
                        var provisional = new JObject
                        {
                            ["schema"] = 1,
                            ["owner"] = owner,
                            ["ids"] = new JArray(staged),
                            ["displaced"] = new JArray(publishedRetirements.Where(old => !staged.Contains(old, StringComparer.OrdinalIgnoreCase))),
                            ["retired"] = JObject.FromObject(retired, JsonSerializer.Create()),
                        };
                        indexHash = Publish("index.json", provisional.ToString(Formatting.None), indexHash, AssetGenJobCheckpoint.MaxIndexBytes);
                        ids = staged;
                    }
                    else if (Hash(ReadText(PathFor("index.json"), AssetGenJobCheckpoint.MaxIndexBytes)) != indexHash)
                        throw new IOException("Journal index changed outside this owner.");
                    SaveRecord();
                }
                // Index first for new jobs: interrupted admission remains discoverable as missing evidence.
                // No provider or import side effect is admitted until the job write also completes.
                indexHash = Publish("index.json", index.ToString(Formatting.None), indexHash, AssetGenJobCheckpoint.MaxIndexBytes);
                ids = next;
                retired = pending;
                publishedRetirements = new HashSet<string>(pending.Keys, StringComparer.OrdinalIgnoreCase);
                publishedRetirements.UnionWith(removed);
                foreach (string old in removed)
                {
                    hashes.Remove(old);
                    fingerprints.Remove(old);
                    pendingPublications.Remove(old + ".json");
                }
                RetryRetirements();
            }
            else if (Hash(ReadText(PathFor("index.json"), AssetGenJobCheckpoint.MaxIndexBytes)) != indexHash)
                throw new IOException("Journal index changed outside this owner.");
            if (!saved)
                SaveRecord();
            fingerprints[id] = fingerprint;
        }

        internal void ReserveRetirement(int required)
        {
            if (!Initialize(false))
                return;
            if (retired.Count + required <= AssetGenJobManager.MaxTerminalJobs)
                return;
            RetryRetirements();
            if (retired.Count + required > AssetGenJobManager.MaxTerminalJobs)
                throw new IOException("Release locked journal records before starting additional generation jobs.");
        }

        private void RetryRetirements()
        {
            if (retired.Count == 0)
                return;
            lease.Verify();
            if (Hash(ReadText(PathFor("index.json"), AssetGenJobCheckpoint.MaxIndexBytes)) != indexHash)
                throw new IOException("Journal index changed outside this owner.");
            foreach (var item in retired.ToArray())
            {
                string id = item.Key;
                try
                {
                    string path = PathFor(id + ".json");
                    using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    if (input.Length > EnvelopeBytes)
                        continue;
                    using var reader = new BinaryReader(input);
                    byte[] bytes = reader.ReadBytes((int)input.Length);
                    if (bytes.Length != input.Length || AtomicAssetFile.Digest(bytes) != item.Value)
                        continue;
                    var envelope = Parse(new UTF8Encoding(false, true).GetString(bytes));
                    if (
                        envelope["job"] is not JObject job
                        || (string)job["JobId"] != id
                        || job["State"]?.Type != JTokenType.Integer
                        || !Terminal((int)job["State"])
                    )
                        continue;
                    File.Delete(path);
                    retired.Remove(id);
                }
                catch (FileNotFoundException)
                {
                    retired.Remove(id);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or OverflowException or ArgumentException)
                {
                    // Keep the record for later verification. Never remove a different envelope.
                }
            }
        }

        private string Publish(string name, string text, string expected, int maximum)
        {
            if (Encoding.UTF8.GetByteCount(text) > maximum)
                throw new IOException("Journal metadata exceeds its schema bound.");
            lease.Verify();
            string path = PathFor(name);
            string previous = File.Exists(path) ? ReadText(path, maximum) : null;
            string previousHash = previous == null ? null : Hash(previous);
            PublicationAttempt verifiedPrevious = null;
            if (previousHash != expected)
            {
                // Only this instance's exact interrupted publication can replace its original
                // preimage. Never adopt a same-owner replacement or refresh unrelated hashes.
                pendingPublications.TryGetValue(name, out var pending);
                verifiedPrevious =
                    MatchesPublication(pending, expected, previousHash, maximum) ? pending
                    : MatchesPublication(pending?.Previous, expected, previousHash, maximum) ? pending.Previous
                    : null;
                if (verifiedPrevious == null)
                    throw new IOException("Journal evidence changed outside this owner.");
            }
            string stage = PathFor(".journal-" + Guid.NewGuid().ToString("N") + ".tmp"),
                backup = stage + ".bak";
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            bool confirmed = false;
            try
            {
                AtomicFilePublication.StageNew(stage, stream => stream.Write(bytes, 0, bytes.Length));
                pendingPublications[name] = new PublicationAttempt
                {
                    ExpectedHash = expected,
                    PublishedHash = Hash(text),
                    PreimageHash = previousHash,
                    Stage = stage,
                    Backup = backup,
                    // Replacement can fail before touching the verified candidate still on disk.
                    // Keep that proof too, flattened to at most two attempts per journal file.
                    Previous = verifiedPrevious?.WithoutPrevious(),
                };
                if (previous == null)
                    AtomicFilePublication.Create(stage, path);
                else
                {
                    AtomicFilePublication.Replace(stage, path, backup);
                    if (ReadText(backup, maximum) != previous)
                        throw new IOException("Journal preimage changed during publication.");
                }
                AfterPublicationForTests?.Invoke(name);
                if (ReadText(path, maximum) != text)
                    throw new IOException("Journal publication is unverified.");
                confirmed = true;
                pendingPublications.Remove(name);
                return Hash(text);
            }
            finally
            {
                if (confirmed)
                {
                    try
                    {
                        File.Delete(stage);
                        File.Delete(backup);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                else
                {
                    // Failed before exchange: the target still has its preimage and no backup
                    // exists. Preserve uncertain writes, displaced preimages and replaced stages.
                    try
                    {
                        if (
                            !File.Exists(backup)
                            && File.Exists(stage)
                            && (previous == null ? !File.Exists(path) : File.Exists(path) && ReadText(path, maximum) == previous)
                            && new FileInfo(stage).Length == bytes.Length
                            && ReadText(stage, maximum) == text
                        )
                            File.Delete(stage);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
                }
            }
        }

        private static bool MatchesPublication(PublicationAttempt pending, string expected, string actual, int maximum) =>
            pending != null && pending.ExpectedHash == expected && pending.PublishedHash == actual && VerifiedPreimage(pending, maximum);

        private static bool VerifiedPreimage(PublicationAttempt pending, int maximum)
        {
            if (pending.PreimageHash == null)
                return true; // Atomic create had no existing target to displace.
            // Unix replacement may exchange files before renaming the displaced preimage to backup.
            string path = File.Exists(pending.Backup) ? pending.Backup : pending.Stage;
            return File.Exists(path) && Hash(ReadText(path, maximum)) == pending.PreimageHash;
        }

        public void Dispose()
        {
            lease?.Dispose();
            lease = null;
            loaded = false;
            ids = Array.Empty<string>();
            indexHash = null;
            hashes.Clear();
            fingerprints.Clear();
            retired.Clear();
            publishedRetirements.Clear();
            pendingPublications.Clear();
        }
    }
}

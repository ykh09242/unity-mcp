using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using MCPForUnity.Editor.Services.AssetGen;
using MCPForUnity.Editor.Tools;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;

namespace MCPForUnity.Editor.Services.Transport
{
    /// <summary>Bounded declarative checkpoints. Restoring a journal never schedules work.</summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal sealed class CommandResumeJournal
    {
        internal const string Capability = "command_resume_v1";
        internal const string OriginCapability = "command_resume_origin_v1";
        internal const string ClockCapability = "command_resume_clock_v1";
        internal const int MaxEntries = 128;
        internal const int MaxSnapshotBytes = 2 * 1024 * 1024;
        internal const int MaxResultBytes = 8192;

        // V1 normalized the entries array at depth 64. Its containing snapshot adds one
        // object, and the entries array and entry object consume two levels above a result.
        private const int MaxEntriesDepth = 64;
        private const int MaxSnapshotDepth = MaxEntriesDepth + 1;
        private const int MaxResultDepth = MaxEntriesDepth - 2;
        private readonly object gate = new();
        private readonly Action<string> write;
        private readonly Func<long> clock;
        private readonly Func<string, JObject, bool> continuationPolicy;
        private readonly string domain = Guid.NewGuid().ToString("N");
        private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Ticket> active = new(StringComparer.Ordinal);
        private bool unavailable;
        private bool snapshotTrusted;
        private string failureReason;
        private int persistedBytes;
        internal string SessionId { get; private set; } = Guid.NewGuid().ToString("N");

        internal sealed class Ticket
        {
            internal string Id;
            internal JObject Request;
            internal CommandResumeJournal Owner;
            internal Action Cancel;
            internal Func<bool> Revalidate;
        }

        internal sealed class Admission
        {
            internal Ticket Ticket;
            internal string State;
            internal JToken Payload;
            internal JObject Receipt;
            internal bool NotStarted;
            internal string RefusalReason;

            internal TransportCommandResponse Response(JObject arbitration)
            {
                var response = TransportCommandResponse.FromObject(
                    Payload
                        ?? new JObject
                        {
                            ["status"] = "error",
                            ["code"] = State == "unknown" ? "command_outcome_unknown" : "command_resume_" + State,
                            ["error"] =
                                State == "unavailable"
                                    ? "Command continuation or completed result is unavailable; do not replay"
                                    : "Command continuation state: " + State,
                        }
                );
                if (State == "queued" || State == "executing")
                    response.WithAdmission(arbitration, true, new NativeAdmissionBlocker("operation_busy", true));
                else if (NotStarted)
                    response.WithAdmission(arbitration, true, new NativeAdmissionBlocker(RefusalReason, false));
                else
                    response.WithAdmission(arbitration);
                return response.WithResume(Receipt);
            }
        }

        private sealed class Entry
        {
            public string id;
            public string fingerprint;
            public long deadline;
            public string phase;
            public string domain;
            public string origin_generation;
            public bool volatile_targets;
            public bool completed_uncached;
            public bool not_started;
            public string refusal_reason;
            public JToken result;

            [JsonIgnore]
            public string encoded;
        }

        internal CommandResumeJournal(Func<string> read, Action<string> write, Func<long> clock, Func<string, JObject, bool> continuationPolicy = null)
        {
            this.write = write;
            this.clock = clock;
            this.continuationPolicy = continuationPolicy ?? ((_, __) => true);
            string readStage = "storage_read_failed";
            try
            {
                string text = read();
                if (string.IsNullOrEmpty(text))
                {
                    snapshotTrusted = true;
                    Persist();
                    return;
                }
                readStage = "snapshot_invalid";
                if (Encoding.UTF8.GetByteCount(text) > MaxSnapshotBytes)
                    throw new JsonException("Journal limit");
                using var input = new JsonTextReader(new StringReader(text)) { DateParseHandling = DateParseHandling.None, MaxDepth = MaxSnapshotDepth };
                var snapshot = JObject.Load(input);
                if (input.Read())
                    throw new JsonException("Trailing journal content");
                if (
                    (int?)snapshot["version"] != 1
                    || !IsIdentity((string)snapshot["session"])
                    || !(snapshot["entries"] is JArray rows)
                    || rows.Count > MaxEntries
                )
                    throw new JsonException("Invalid journal");
                if ((string)snapshot["digest"] != Digest((string)snapshot["session"], rows.ToString(Formatting.None)))
                    throw new JsonException("Checkpoint integrity changed");
                SessionId = (string)snapshot["session"];
                foreach (var row in rows)
                {
                    var entry = row.ToObject<Entry>();
                    if (
                        entry == null
                        || !IsIdentity(entry.id)
                        || entry.fingerprint?.Length != 64
                        || entry.deadline <= 0
                        || !new[] { "queued", "executing", "completed", "canceled", "unavailable" }.Contains(entry.phase)
                        || !IsIdentity(entry.domain)
                        || entries.ContainsKey(entry.id)
                    )
                        throw new JsonException("Invalid checkpoint");
                    // The authenticated rows are already in the v1 representation.
                    // Persist invalidates this cache before every phase change.
                    if (row["result_json"] != null)
                    {
                        if (row["result_json"].Type != JTokenType.String || row["result"] != null)
                            throw new JsonException("Invalid retained result");
                        var raw = new JRaw((string)row["result_json"]);
                        if (RetainedResult(raw) == null)
                            throw new JsonException("Invalid retained result");
                        entry.result = raw;
                    }
                    entry.encoded = row.ToString(Formatting.None);
                    entries.Add(entry.id, entry);
                }
                snapshotTrusted = true;
                persistedBytes = Encoding.UTF8.GetByteCount(text);
            }
            catch (Exception)
            {
                unavailable = true;
                failureReason = readStage;
            }
        }

        internal static bool IsIdentity(string value) => value != null && value.Length == 32 && value.All(c => c >= '0' && c <= '9' || c >= 'a' && c <= 'f');

        private bool Persist(Entry changed = null)
        {
            string writeStage = "snapshot_serialization_failed";
            try
            {
                // Invalidate before encoding. Recovery must never publish an earlier phase.
                if (changed != null)
                    changed.encoded = null;
                var encoded = new StringBuilder();
                encoded.Append('[');
                foreach (var item in entries.Values)
                {
                    if (encoded.Length > 1)
                        encoded.Append(',');
                    if (item.encoded == null)
                    {
                        var row = JObject.FromObject(item);
                        if (item.result is JRaw raw)
                        {
                            // Keep exact numeric text out of the double-normalized
                            // checkpoint graph used to verify the version-one digest.
                            row.Remove("result");
                            row["result_json"] = (string)raw.Value;
                        }
                        item.encoded = row.ToString(Formatting.None);
                    }
                    encoded.Append(item.encoded);
                }
                string rows = encoded.Append(']').ToString();
                string digest = Digest(SessionId, rows);
                // SessionId and digest are fixed-length lowercase hex.
                string text = "{\"version\":1,\"session\":\"" + SessionId + "\",\"entries\":" + rows + ",\"digest\":\"" + digest + "\"}";
                int bytes = Encoding.UTF8.GetByteCount(text);
                if (bytes > MaxSnapshotBytes)
                {
                    writeStage = "snapshot_size_limit";
                    throw new JsonException("Journal limit");
                }
                writeStage = "persistence_write_failed";
                write(text);
                persistedBytes = bytes;
                return true;
            }
            catch (Exception)
            {
                unavailable = true;
                failureReason = writeStage;
                return false;
            }
        }

        // Retry only a complete, already validated in-memory snapshot. Never reload,
        // prune, clear, release an owner or schedule a continuation during recovery.
        internal bool TryRecoverPersistence()
        {
            lock (gate)
            {
                if (!snapshotTrusted)
                    return false;
                if (!unavailable)
                    return true;
                if (!Persist())
                    return false;
                unavailable = false;
                failureReason = null;
                return true;
            }
        }

        internal JObject CaptureHealth()
        {
            lock (gate)
                return new JObject
                {
                    ["state"] = unavailable ? "unavailable" : "available",
                    ["reason"] = failureReason,
                    ["recovery_allowed"] = unavailable && snapshotTrusted,
                    ["recovery_action"] = unavailable ? (snapshotTrusted ? "retry_persistence" : "inspect_storage_without_reset") : null,
                    ["capacity"] = CapacityDiagnostics(includeDelay: false),
                };
        }

        internal Admission Admit(JObject request, string name, JObject parameters) =>
            Admit(request, new PreparedCommand(name, parameters, CancellationToken.None));

        internal Admission Admit(JObject request, PreparedCommand command)
        {
            string name = command.Name;
            JObject parameters = command.Parameters;
            lock (gate)
            {
                if (
                    request == null
                    || request.Count != (request.Property("origin_generation") == null ? 5 : 6)
                    || request.Property("origin_generation") != null
                        && (request["origin_generation"]?.Type != JTokenType.String || !IsIdentity((string)request["origin_generation"]))
                    || request["version"]?.Type != JTokenType.Integer
                    || request["version"].ToString(Formatting.None) != "1"
                    || request["invocation_id"]?.Type != JTokenType.String
                    || request["editor_session_id"]?.Type != JTokenType.String
                    || request["action"]?.Type != JTokenType.String
                    || request["deadline_unix_ms"]?.Type != JTokenType.Integer
                    || !long.TryParse(request["deadline_unix_ms"].ToString(Formatting.None), out long parsedDeadline)
                )
                    return Reply(null, "unavailable");
                string id = request?.Value<string>("invocation_id");
                string session = request?.Value<string>("editor_session_id");
                string action = request?.Value<string>("action");
                long? deadline = parsedDeadline;
                string origin = (string)request["origin_generation"];
                if (
                    unavailable
                    || !IsIdentity(id)
                    || session != SessionId
                    || !deadline.HasValue
                    || deadline <= 0
                    || string.IsNullOrWhiteSpace(name)
                    || !new[] { "new", "status", "resume", "cancel" }.Contains(action)
                )
                    return Reply(request, "unavailable");
                if (clock() >= deadline)
                    return Reply(request, "expired");
                if (entries.TryGetValue(id, out Entry entry))
                {
                    if (entry.fingerprint != command.Fingerprint || entry.deadline != deadline || entry.origin_generation != origin)
                        return Reply(request, "unavailable");
                }
                else
                {
                    if (action != "new" && action != "cancel")
                        return Reply(request, "unknown");
                    // Only expired entries may be removed: no live duplicate fence is evicted.
                    foreach (
                        string expired in entries
                            .Where(pair => pair.Value.deadline <= clock() && !active.ContainsKey(pair.Key))
                            .Select(pair => pair.Key)
                            .ToArray()
                    )
                        entries.Remove(expired);
                    if (entries.Count >= MaxEntries)
                    {
                        const string reason = "command_resume_capacity";
                        var refusal = Reply(
                            request,
                            "unavailable",
                            new JObject
                            {
                                ["status"] = "error",
                                ["code"] = reason,
                                ["error"] = "The Editor command resume journal is full. Retry after older command records expire.",
                                ["capacity"] = CapacityDiagnostics(),
                            }
                        );
                        refusal.NotStarted = true;
                        refusal.RefusalReason = reason;
                        return refusal;
                    }
                    entry = new Entry
                    {
                        id = id,
                        fingerprint = command.Fingerprint,
                        deadline = deadline.Value,
                        phase = "queued",
                        domain = domain,
                        origin_generation = origin,
                        volatile_targets = command.VolatileTargets || !continuationPolicy(name, parameters),
                    };
                    entries.Add(id, entry);
                    if (!Persist(entry))
                        return Reply(request, "unavailable");
                }
                if (action == "cancel")
                {
                    if (entry.phase != "completed" && entry.phase != "unavailable")
                    {
                        entry.phase = "canceled";
                        bool persisted = Persist(entry);
                        if (active.TryGetValue(id, out Ticket owner))
                            owner.Cancel?.Invoke();
                        if (!persisted)
                            return Reply(request, "unavailable");
                    }
                    return Reply(request, entry.phase, entry.result, entry);
                }
                if (entry.phase == "executing")
                    return Reply(request, entry.domain == domain && active.ContainsKey(id) ? "executing" : "unknown");
                if (entry.phase != "queued")
                    return Reply(request, entry.phase, entry.result, entry);
                if (action == "status" || active.ContainsKey(id))
                    return Reply(request, "queued");
                if (
                    (entry.domain != domain || entry.origin_generation != null)
                    && (entry.volatile_targets || command.VolatileTargets || !continuationPolicy(name, parameters))
                )
                    return Reply(request, "unavailable");
                var ticket = new Ticket
                {
                    Id = id,
                    Request = (JObject)request.DeepClone(),
                    Owner = this,
                    Revalidate = entry.domain == domain && entry.origin_generation == null ? null : () => continuationPolicy(name, parameters),
                };
                active.Add(id, ticket);
                var accepted = Reply(request, "queued");
                accepted.Ticket = ticket;
                return accepted;
            }
        }

        // Caller holds gate. An active owner must release before its record can be
        // reclaimed, even after the original deadline; never promise that release time.
        private JObject CapacityDiagnostics(bool includeDelay = true)
        {
            long now = clock();
            long? earliest = entries.Values.Where(entry => !active.ContainsKey(entry.id)).Select(entry => (long?)entry.deadline).Min();
            int reclaimable = entries.Values.Count(entry => entry.deadline <= now && !active.ContainsKey(entry.id));
            var capacity = new JObject
            {
                ["limit"] = MaxEntries,
                ["occupied"] = entries.Count,
                ["active"] = active.Count,
                ["terminal"] = entries.Values.Count(entry => entry.phase == "completed" || entry.phase == "canceled" || entry.phase == "unavailable"),
                ["unexpired"] = entries.Values.Count(entry => entry.deadline > now),
                ["expired_active"] = entries.Values.Count(entry => entry.deadline <= now && active.ContainsKey(entry.id)),
                ["reclaimable"] = reclaimable,
                ["available"] = MaxEntries - entries.Count + reclaimable,
                ["last_persisted_bytes"] = persistedBytes,
                ["snapshot_byte_limit"] = MaxSnapshotBytes,
                ["recovery_action"] =
                    entries.Count - reclaimable < MaxEntries ? "none"
                    : earliest.HasValue ? "wait_for_expiry"
                    : "wait_for_owner_settlement",
                ["earliest_reclaim_unix_ms"] = earliest,
            };
            if (includeDelay)
                capacity["retry_after_ms"] = earliest.HasValue ? Math.Max(0, earliest.Value - now) : (long?)null;
            return capacity;
        }

        internal bool TryStart(Ticket ticket)
        {
            lock (gate)
            {
                if (unavailable || !Owns(ticket) || !entries.TryGetValue(ticket.Id, out Entry entry) || entry.phase != "queued" || clock() >= entry.deadline)
                    return false;
                if (ticket.Revalidate != null && !ticket.Revalidate())
                {
                    entry.phase = "unavailable";
                    Persist(entry);
                    return false;
                }
                entry.phase = "executing";
                entry.domain = domain;
                return Persist(entry);
            }
        }

        private static JToken RetainedResult(JToken result)
        {
            if (result == null)
                return null;
            try
            {
                string text = BoundedResponseJson.Serialize(result, MaxResultBytes);
                // Expand JRaw and normalize number spellings before storing or hashing.
                using var input = new JsonTextReader(new StringReader(text)) { DateParseHandling = DateParseHandling.None, MaxDepth = MaxResultDepth };
                JToken retained = JToken.ReadFrom(input);
                if (input.Read())
                    return null;
                // The compact form can grow (for example, raw 1e9 becomes 1000000000.0).
                var normalized = BoundedResponseJson.Serialize(retained, MaxResultBytes);
                // JsonTextReader uses double for fractional numbers. Only retain
                // alternate text for validated results whose decimals would change.
                if (text != normalized && HasDecimal(result))
                    return new JRaw(text);
                return retained;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static bool HasDecimal(JToken token) => token is JValue leaf ? leaf.Value is decimal : token.Children().Any(HasDecimal);

        private static JToken RetainedCancellation(JToken result)
        {
            var full = RetainedResult(result);
            if (full != null || result is not JObject envelope || envelope["result"] is not JObject response)
                return full;
            // A canceled batch may contain a large successful read before the
            // final published mutation. Retain recovery facts, never a replay.
            var rows = (response["data"] as JObject)?["results"] as JArray;
            var last = rows?.Last as JObject;
            var receipt = rows == null ? response : last?["result"] as JObject;
            if (
                receipt?["code"]?.Type != JTokenType.String
                || (string)receipt["code"] != "model_import_canceled_after_publication"
                || receipt["data"] is not JObject data
                || !JToken.DeepEquals(data["retry_safe"], new JValue(false))
            )
                return null;
            var facts = new JObject { ["details_omitted"] = true };
            foreach (
                string field in new[]
                {
                    "retry_safe",
                    "source_saved",
                    "execution_status",
                    "asset_path",
                    "asset_guid",
                    "published_asset_path",
                    "bundle_root",
                    "model_import_stage",
                    "recovery_action",
                    "placed",
                    "controller_path",
                    "prefab_path",
                    "export_path",
                }
            )
                if (data[field] is JValue value)
                    facts[field] = value;
            var compact = new JObject
            {
                ["success"] = false,
                ["code"] = receipt["code"],
                ["error"] = receipt["code"],
                ["data"] = facts,
            };
            if (rows != null)
                compact = new JObject
                {
                    ["success"] = false,
                    ["data"] = new JObject
                    {
                        ["results"] = new JArray(
                            new JObject
                            {
                                ["tool"] = last["tool"] as JValue,
                                ["callSucceeded"] = false,
                                ["result"] = compact,
                            }
                        ),
                        ["priorResultsOmitted"] = rows.Count - 1,
                        ["executionStatus"] = "partial",
                        ["rollbackPerformed"] = false,
                        ["attemptedCount"] = (response["data"] as JObject)?["attemptedCount"] as JValue,
                        ["notRunCount"] = (response["data"] as JObject)?["notRunCount"] as JValue,
                    },
                };
            return RetainedResult(new JObject { ["status"] = envelope["status"] as JValue, ["result"] = compact });
        }

        internal Admission Complete(Ticket ticket, JToken result, bool notStarted = false, string refusalReason = null)
        {
            lock (gate)
            {
                if (unavailable || !Owns(ticket) || !entries.TryGetValue(ticket.Id, out Entry entry))
                    return Reply(ticket?.Request, "unavailable");
                if (entry.phase == "canceled")
                {
                    // Cancellation fences replay, not facts from work that has now actually settled.
                    // Keep ownership until the transport's normal Release; bound the late receipt
                    // exactly like any other terminal result without changing the canceled state.
                    entry.result = RetainedCancellation(result);
                    if (!Persist(entry))
                        return Reply(ticket.Request, "unavailable");
                }
                if (entry.phase != "canceled")
                {
                    entry.not_started = notStarted;
                    entry.refusal_reason = notStarted ? refusalReason : null;
                    entry.result = RetainedResult(result);
                    if (entry.result == null)
                    {
                        entry.phase = "unavailable";
                        entry.completed_uncached = true;
                        entry.result = new JObject
                        {
                            ["status"] = "error",
                            ["code"] = "completed_result_not_retained",
                            ["error"] =
                                "Command execution completed, but its result could not be retained in the continuation cache. Do not replay the command.",
                        };
                    }
                    else
                        entry.phase = "completed";
                    if (!Persist(entry))
                        return Reply(ticket.Request, "unavailable");
                }
                // A durable terminal fence permits the original large response once. Only later
                // observations report that no replayable result was retained.
                return Reply(ticket.Request, entry.completed_uncached ? "completed" : entry.phase, entry.completed_uncached ? null : entry.result, entry);
            }
        }

        internal void Release(Ticket ticket)
        {
            lock (gate)
                if (Owns(ticket))
                    active.Remove(ticket.Id);
        }

        internal Admission Inspect(Ticket ticket)
        {
            lock (gate)
            {
                if (unavailable || ticket == null || !entries.TryGetValue(ticket.Id, out Entry entry))
                    return Reply(ticket?.Request, "unavailable");
                return Reply(ticket.Request, clock() >= entry.deadline ? "expired" : entry.phase, entry.result, entry);
            }
        }

        internal void BindCancellation(Ticket ticket, Action cancel)
        {
            lock (gate)
            {
                if (!Owns(ticket))
                    return;
                ticket.Cancel = cancel;
                if (entries[ticket.Id].phase == "canceled")
                    cancel();
            }
        }

        private bool Owns(Ticket ticket) =>
            ticket != null && ticket.Owner == this && active.TryGetValue(ticket.Id, out Ticket current) && ReferenceEquals(current, ticket);

        private Admission Reply(JObject request, string state, JToken payload = null, Entry metadata = null)
        {
            if (unavailable && payload == null)
                payload = new JObject
                {
                    ["status"] = "error",
                    ["code"] = "command_resume_unavailable",
                    ["error"] = "Command resume storage is unavailable. Inspect command_resume health; do not replay or reset the journal.",
                    ["command_resume_health"] = CaptureHealth(),
                };
            return new Admission
            {
                State = state,
                Payload = payload?.DeepClone(),
                NotStarted = metadata?.not_started ?? false,
                RefusalReason = metadata?.refusal_reason,
                Receipt = new JObject
                {
                    ["version"] = 1,
                    ["invocation_id"] = request?["invocation_id"]?.Type == JTokenType.String ? request.Value<string>("invocation_id") : null,
                    ["editor_session_id"] = SessionId,
                    ["state"] = state,
                },
            };
        }

        internal sealed class PreparedCommand
        {
            internal readonly string Name;
            internal readonly JObject Parameters;
            internal readonly string Fingerprint;
            internal readonly bool VolatileTargets;

            internal PreparedCommand(string name, JObject parameters, CancellationToken cancellation)
            {
                cancellation.ThrowIfCancellationRequested();
                Name = name;
                Parameters = parameters ?? new JObject();
                using var sha = SHA256.Create();
                using var output = new FingerprintStream(sha, cancellation);
                using (var text = new StreamWriter(output, new UTF8Encoding(false), 4096, leaveOpen: true))
                using (var json = new JsonTextWriter(text) { AutoCompleteOnClose = false })
                {
                    text.Write(name);
                    text.Write('\n');
                    WriteCanonical(json, Parameters, cancellation);
                }
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                Fingerprint = BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
                VolatileTargets = HasVolatileTargets(Parameters, name, cancellation: cancellation);
            }

            private static void WriteCanonical(JsonTextWriter json, JToken token, CancellationToken cancellation)
            {
                cancellation.ThrowIfCancellationRequested();
                if (token is JObject obj)
                {
                    json.WriteStartObject();
                    foreach (var property in obj.Properties().OrderBy(p => p.Name, StringComparer.Ordinal))
                    {
                        json.WritePropertyName(property.Name);
                        WriteCanonical(json, property.Value, cancellation);
                    }
                    json.WriteEndObject();
                }
                else if (token is JArray array)
                {
                    json.WriteStartArray();
                    foreach (var item in array)
                        WriteCanonical(json, item, cancellation);
                    json.WriteEndArray();
                }
                else
                    token.WriteTo(json);
            }
        }

        // StreamWriter preserves UTF-8 encoder state across chunk boundaries. Hash the
        // chunks directly, including replacement fallback, just like Encoding.UTF8.GetBytes.
        private sealed class FingerprintStream : Stream
        {
            private readonly SHA256 sha;
            private readonly CancellationToken cancellation;

            internal FingerprintStream(SHA256 sha, CancellationToken cancellation)
            {
                this.sha = sha;
                this.cancellation = cancellation;
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                cancellation.ThrowIfCancellationRequested();
                sha.TransformBlock(buffer, offset, count, null, 0);
            }

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush() { }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();
        }

        // Keep the v1 UTF-8 preimage exactly, without a second full journal
        // string and byte array at each queued, executing and terminal write.
        private static string Digest(string session, string rows)
        {
            using var hash = new ArtifactDigest();
            byte[] prefix = Encoding.UTF8.GetBytes(session + "\n");
            hash.Append(prefix, prefix.Length);
            const int chunk = 4096;
            byte[] buffer = new byte[Encoding.UTF8.GetMaxByteCount(Math.Min(rows.Length, chunk))];
            int start = 0;
            while (start < rows.Length)
            {
                int length = Math.Min(rows.Length - start, chunk);
                if (start + length < rows.Length && char.IsHighSurrogate(rows[start + length - 1]))
                    length--;
                hash.Append(buffer, Encoding.UTF8.GetBytes(rows, start, length, buffer, 0));
                start += length;
            }
            return hash.FinishHex();
        }

        // These are scene selectors in the GameObject, Camera, Scene, Physics and
        // ObjectResolver handlers. Ordinary numeric settings are not selectors.
        private static readonly HashSet<string> NumericSceneSelectors = new(StringComparer.Ordinal)
        {
            "target",
            "referenceobject",
            "lookattarget",
            "parent",
            "find",
            "follow",
            "lookat",
            "camera",
            "viewtarget",
            "sceneviewtarget",
            "othertarget",
            "connectedbody",
        };

        private static bool IsCanvasCameraId(JToken value) =>
            value.Type == JTokenType.Integer
            || value.Type == JTokenType.String
                && int.TryParse((string)value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out _);

        private static bool IsNumericSelector(JToken value) =>
            value is JValue scalar
            && (value.Type == JTokenType.Integer || value.Type == JTokenType.String || value.Type == JTokenType.Float)
            && long.TryParse(
                scalar.ToString(System.Globalization.CultureInfo.InvariantCulture),
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out _
            );

        // Refuse process-local identity continuations; never recapture or reinterpret a target.
        private static bool HasVolatileTargets(JToken value, string commandName = null, bool componentValues = false, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            if (componentValues && IsNumericSelector(value))
                return true;
            if (value?.Type == JTokenType.String && value.Value<string>().StartsWith("mcp-oh-", StringComparison.Ordinal))
                return true;
            if (value is JObject obj)
            {
                // Batch wrappers retain each child's actual command/action semantics.
                if (
                    obj["tool"]?.Type == JTokenType.String
                    && obj["params"] is JObject child
                    && HasVolatileTargets(child, obj.Value<string>("tool"), cancellation: cancellation)
                )
                    return true;
                string action = obj["action"]?.Type == JTokenType.String ? obj.Value<string>("action").ToLowerInvariant() : null;
                bool gameObject = commandName == "manage_gameobject" || commandName?.StartsWith("gameobject_", StringComparison.Ordinal) == true;
                bool nameAlias =
                    obj["target"] == null
                    && (
                        gameObject && action != "create"
                        || commandName == "manage_prefabs" && action == "create_from_gameobject"
                        || (commandName == "manage_graphics" || commandName == "manage_render_environment") && action == "skybox_set_sun"
                    );
                bool componentCommand = commandName == "manage_components" || commandName == "manage_components_selected";
                bool assetAssignment = (commandName == "manage_asset" || commandName == "asset_edit") && action == "modify";
                foreach (var property in obj.Properties())
                {
                    string key = property.Name.Replace("_", "").ToLowerInvariant();
                    if (
                        key.Contains("instanceid")
                        || key == "entityid"
                        || key.Contains("scenehandle")
                        || key == "objectid"
                        || key == "handle"
                        || key == "objecthandle"
                        || NumericSceneSelectors.Contains(key) && IsNumericSelector(property.Value)
                        // ManageUGUI.Resolve treats integer strings outside Int32 as object names.
                        || key == "worldcamera" && IsCanvasCameraId(property.Value)
                        || key == "targets" && property.Value is JArray targets && targets.Any(IsNumericSelector)
                        || key == "name" && nameAlias && IsNumericSelector(property.Value)
                        || key == "id" && commandName?.StartsWith("get_gameobject", StringComparison.Ordinal) == true && IsNumericSelector(property.Value)
                    )
                        return true;
                    bool assignment =
                        componentValues
                        || key == "componentproperties"
                        || key == "componentstoadd"
                        || componentCommand && (key == "properties" || key == "value")
                        || assetAssignment && key == "properties";
                    bool encodedContainer =
                        (key == "componentproperties" || key == "componentstoadd" || key == "properties") && property.Value.Type == JTokenType.String;
                    if (encodedContainer)
                    {
                        try
                        {
                            string text = property.Value.Value<string>();
                            if (text.Length > MaxSnapshotBytes)
                                return true;
                            using var reader = new JsonTextReader(new StringReader(text)) { DateParseHandling = DateParseHandling.None, MaxDepth = 64 };
                            var parsed = JToken.Load(reader);
                            if (
                                !(parsed is JObject) && !(parsed is JArray)
                                || reader.Read()
                                || HasVolatileTargets(parsed, componentValues: assignment, cancellation: cancellation)
                            )
                                return true;
                        }
                        catch (JsonException)
                        {
                            return true;
                        }
                    }
                    else if (HasVolatileTargets(property.Value, componentValues: assignment, cancellation: cancellation))
                        return true;
                }
            }
            else if (value is JArray array)
                return array.Any(item => HasVolatileTargets(item, componentValues: componentValues, cancellation: cancellation));
            return false;
        }
    }

#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    [InitializeOnLoad]
    internal static class CommandResumeState
    {
        private const string Key = "MCPForUnity.CommandResume.v1";
        internal static readonly CommandResumeJournal Journal;
        internal static string SessionId => Journal.SessionId;

        static CommandResumeState()
        {
            Journal = new CommandResumeJournal(
                () => SessionState.GetString(Key, null),
                value => SessionState.SetString(Key, value),
                () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                CanContinue
            );
        }

        [MenuItem(MCPForUnity.Editor.Constants.ProductInfo.MenuRoot + "/Recovery/Retry Command Resume Persistence")]
        private static void RetryPersistenceFromMenu()
        {
            Journal.TryRecoverPersistence();
            UnityEngine.Debug.Log("[Unity MCP] Command resume persistence health: " + Journal.CaptureHealth().ToString(Formatting.None));
        }

        private static bool CanContinue(string name, JObject parameters)
        {
            string reason = ToolOperationPolicy.Resolve(name, parameters, name == "ping" || CommandRegistry.IsTrustedBuiltInHandler(name)).Reason;
            if (reason == "untrusted_handler" || reason == "arbitrary_execution")
                return false;
            if (reason == "batch_envelope")
            {
                if (!(parameters["commands"] is JArray commands))
                    return false;
                foreach (var item in commands)
                    if (
                        !(item is JObject child)
                        || child["tool"]?.Type != JTokenType.String
                        || !CanContinue((string)child["tool"], child["params"] as JObject ?? new JObject())
                    )
                        return false;
            }
            return true;
        }
    }
}

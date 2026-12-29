using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services.Transport;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using static MCPForUnity.Editor.Tools.Addressables.AddressablesState;

namespace MCPForUnity.Editor.Tools.Addressables
{
    // The Editor owns the store. Only detached data crosses to the encoder. Nothing survives domain reload.
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal static class AddressablesSnapshots
    {
        private const int StoreLimit = 80 * 1024 * 1024;
        private const int SnapshotLimit = 64 * 1024 * 1024;
        private const int MaxSnapshots = 4;
        private const int MaxPerOwner = 2;
        private const int LifetimeMinutes = 30;
        private const int PageBudget = 252 * 1024;
        private const int BlockSize = 65536;
        private static readonly List<Snapshot> Active = new List<Snapshot>(MaxSnapshots);
        private static volatile bool opening;
        private static long nextSweep;

        internal static bool IsAction(string action) => action == "open_snapshot" || action == "read_snapshot" || action == "close_snapshot";

        private static string Hex(JToken token, string name, int length)
        {
            string value = Text(token, name, length);
            if (value.Length != length || value.Any(c => !(c >= '0' && c <= '9' || c >= 'a' && c <= 'f')))
                Fail("invalid_addressables_request", "Invalid " + name + ".");
            return value;
        }

        internal static async Task<object> HandleAsync(JObject request, string action, bool background, CancellationToken cancellation)
        {
            string owner = Hex(request["snapshot_owner"], "snapshot_owner", 64);
            string path = AddressablesState.Path(request["settings_path"]);
            string expected = (string)request["expected_revision"];
            int size = Integer(request["page_size"], 50, 100);
            if (Integer(request["page_number"], 1, 1000000) != 1 || (action == "close_snapshot" && size != 50))
                Fail("invalid_addressables_request", "Snapshot pages use snapshot_offset. Close takes no page options.");
            Expire(Stopwatch.GetTimestamp());
            if (action == "open_snapshot")
            {
                if (opening || Active.Count >= MaxSnapshots || Active.Count(s => s.Owner == owner) >= MaxPerOwner)
                    Fail("addressables_snapshot_capacity", "Close an existing snapshot or wait for expiry.");
                string section = (string)request["section"] ?? "entries";
                string group = request.Property("group_guid") == null ? null : Hex(request["group_guid"], "group_guid", 32);
                opening = true;
                try
                {
                    var entries = new List<CapturedEntry>();
                    var state = CollectSnapshot(request, entries, cancellation);
                    string project = Application.dataPath;
                    int available = StoreLimit - Active.Sum(s => s.RetainedBytes);
                    var captured = DateTime.UtcNow;
                    long deadline = Stopwatch.GetTimestamp() + LifetimeMinutes * 60L * Stopwatch.Frequency;

                    Snapshot Encode()
                    {
                        state.FinishCapture(entries, true, cancellation);
                        if (expected != null && expected != state.Revision)
                            Fail("stale_addressables_revision", "Settings changed. Restart inspection.");
                        if (group != null)
                        {
                            if (!state.Document["groups"].Any(g => (string)g["guid"] == group))
                                Fail("addressables_group_not_found", "Exact existing group is required.");
                            entries.RemoveAll(entry => entry.Group != group);
                        }
                        var rows = section == "entries" ? default : state.Select(request, state.Rows(request));
                        return new Snapshot(
                            state,
                            section == "entries" ? entries : null,
                            rows,
                            owner,
                            path,
                            section,
                            group,
                            available,
                            project,
                            captured,
                            deadline,
                            cancellation
                        );
                    }

                    if (!background || entries.Count < 256)
                        return Publish(Encode(), size, cancellation);
                    var snapshot = await Task.Run(Encode, cancellation).ConfigureAwait(false);
                    // Dispatch even without a Unity synchronization context. Cancellation is checked
                    // inside publication so the callback cannot race a cancelled wait.
                    return await TransportCommandDispatcher
                        .RunOnMainThreadAsync(() => Publish(snapshot, size, cancellation), CancellationToken.None)
                        .ConfigureAwait(false);
                }
                finally
                {
                    opening = false;
                }
            }

            string id = Hex(request["snapshot_id"], "snapshot_id", 32);
            if (expected == null)
                Fail("invalid_addressables_request", "Snapshot reads and release require the captured expected_revision.");
            var item = Active.Find(s => s.Id == id && s.Owner == owner && s.Path == path && s.Project == Application.dataPath);
            if (item == null)
                throw Unavailable();
            if (item.Revision != expected)
                Fail("stale_addressables_revision", "The expected revision does not match this snapshot.");
            if (action == "close_snapshot")
            {
                Remove(item);
                return new SuccessResponse("Addressables snapshot released", new { snapshot_id = id, released = true });
            }
            if (
                request["snapshot_offset"]?.Type != JTokenType.Integer
                || !int.TryParse(request["snapshot_offset"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out int offset)
                || offset > item.Count
            )
                throw new AddressablesException("invalid_addressables_request", "Supply a snapshot_offset between zero and the captured row count.");
            if (AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets) != item.SettingsGuid)
            {
                Remove(item);
                throw Unavailable();
            }
            return item.Read(offset, size);
        }

        private static object Publish(Snapshot snapshot, int size, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            var now = Stopwatch.GetTimestamp();
            Expire(now);
            if (
                now >= snapshot.Deadline
                || snapshot.Project != Application.dataPath
                || AssetDatabase.AssetPathToGUID(snapshot.Path, AssetPathToGUIDOptions.OnlyExistingAssets) != snapshot.SettingsGuid
            )
                throw Unavailable();
            var response = snapshot.Read(0, size);
            cancellation.ThrowIfCancellationRequested();
            Active.Add(snapshot);
            if (Active.Count == 1)
                EditorApplication.update += Sweep;
            return response;
        }

        private static AddressablesException Unavailable() =>
            new AddressablesException("addressables_snapshot_unavailable", "Snapshot unavailable for this owner and settings. Open a new snapshot.");

        private static void Remove(Snapshot item)
        {
            Active.Remove(item);
            if (Active.Count == 0)
                EditorApplication.update -= Sweep;
        }

        private static void Sweep()
        {
            long now = Stopwatch.GetTimestamp();
            if (now < nextSweep)
                return;
            nextSweep = now + Stopwatch.Frequency;
            Expire(now);
        }

        internal static void Expire(long now)
        {
            for (int i = Active.Count - 1; i >= 0; i--)
                if (now >= Active[i].Deadline)
                    Remove(Active[i]);
        }

        // The retained payload has no Unity objects, live JTokens, unselected sections or decoded page cache.
        private sealed class Snapshot
        {
            internal readonly string Owner,
                Path,
                Revision,
                SettingsGuid;
            internal readonly string Id = Guid.NewGuid().ToString("N");
            internal readonly string Project;
            internal readonly long Deadline;
            internal int RetainedBytes { get; private set; }
            internal int Count => offsets.Length - 1;
            private readonly DateTime captured;
            private readonly string version,
                target,
                section,
                group,
                identity;
            private readonly int[] offsets;
            private readonly List<byte[]> blocks = new List<byte[]>();

            internal Snapshot(
                AddressablesState state,
                List<CapturedEntry> entries,
                RowSelection rows,
                string owner,
                string path,
                string section,
                string group,
                int available,
                string project,
                DateTime captured,
                long deadline,
                CancellationToken cancellation
            )
            {
                Project = project;
                this.captured = captured;
                Deadline = deadline;
                int count = entries?.Count ?? rows.Count;
                Owner = owner;
                Path = path;
                Revision = state.Revision;
                version = state.Version;
                target = (string)state.Document["build_target"];
                SettingsGuid = (string)state.Document["settings"]["guid"];
                identity = state.Document["settings"].ToString(Formatting.None);
                this.section = section;
                this.group = group;
                // Account for offsets, block headers/list capacity and fixed metadata as well as encoded bytes.
                RetainedBytes = 8192 + (count + 1) * sizeof(int);
                if (RetainedBytes > available)
                    Fail("addressables_snapshot_capacity", "Insufficient snapshot storage. Close another snapshot.");
                offsets = new int[count + 1];
                using var buffer = new MemoryStream();
                using var text = new StreamWriter(buffer, new UTF8Encoding(false, true), 4096, true);
                using var json = new JsonTextWriter(text);
                // Each range starts with '[' or ','. A page can replace that single byte without parsing previous rows.
                json.WriteStartArray();
                for (int i = 0; i < count; i++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (entries == null)
                        rows[i].WriteTo(json);
                    else
                        entries[i].WriteTo(json);
                    json.Flush();
                    int length = (int)buffer.Length;
                    if (length + 1 > PageBudget)
                        Fail("addressables_budget_exceeded", "An individual snapshot row exceeds the page budget.");
                    if (offsets[i] + length > SnapshotLimit)
                        Fail("addressables_snapshot_capacity", "Snapshot exceeds 64 MiB. Select a smaller group.");
                    Append(buffer.GetBuffer(), length, offsets[i], available);
                    offsets[i + 1] = offsets[i] + length;
                    buffer.SetLength(0);
                }
                json.WriteEndArray();
            }

            private void Append(byte[] bytes, int length, int position, int available)
            {
                for (int copied = 0; copied < length; )
                {
                    int at = position % BlockSize;
                    if (at == 0)
                    {
                        if (RetainedBytes + BlockSize + 64 > available)
                            Fail("addressables_snapshot_capacity", "Insufficient snapshot storage. Close another snapshot.");
                        blocks.Add(new byte[BlockSize]);
                        RetainedBytes += BlockSize + 64;
                    }
                    int count = Math.Min(length - copied, BlockSize - at);
                    Buffer.BlockCopy(bytes, copied, blocks[position / BlockSize], at, count);
                    copied += count;
                    position += count;
                }
            }

            private JArray Decode(int start, int end)
            {
                if (start == end)
                    return new JArray();
                var page = new byte[end - start + 1];
                for (int pos = start; pos < end; )
                {
                    int at = pos % BlockSize;
                    int count = Math.Min(end - pos, BlockSize - at);
                    Buffer.BlockCopy(blocks[pos / BlockSize], at, page, pos - start, count);
                    pos += count;
                }
                page[0] = (byte)'[';
                page[page.Length - 1] = (byte)']';
                using var stream = new MemoryStream(page, false);
                using var text = new StreamReader(stream, Encoding.UTF8);
                using var json = new JsonTextReader(text) { DateParseHandling = DateParseHandling.None };
                return JArray.Load(json);
            }

            internal object Read(int start, int size)
            {
                int end = start;
                while (end < Count && end < start + size && offsets[end + 1] - offsets[start] + 1 <= PageBudget)
                    end++;
                var data = new JObject
                {
                    ["snapshot_id"] = Id,
                    ["frozen"] = true,
                    ["captured_at"] = captured.ToString("O", CultureInfo.InvariantCulture),
                    ["expires_at"] = captured.AddMinutes(LifetimeMinutes).ToString("O", CultureInfo.InvariantCulture),
                    ["retained_bytes"] = RetainedBytes,
                    ["section"] = section,
                    ["group_guid"] = group,
                    ["revision"] = Revision,
                    ["package_version"] = version,
                    ["build_target"] = target,
                    ["settings_identity"] = JObject.Parse(identity),
                    ["total"] = Count,
                    ["snapshot_offset"] = start,
                    ["items"] = Decode(offsets[start], offsets[end]),
                    ["has_more"] = end < Count,
                    ["next_offset"] = end < Count ? new JValue(end) : JValue.CreateNull(),
                    ["content_build_started"] = false,
                };
                return Bounded(new SuccessResponse("Frozen Addressables inspection", data));
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using MCPForUnity.Runtime.PlayScenarios;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using UnityEditor;

namespace MCPForUnity.Editor.Services.PlayScenarios
{
    /// <summary>Publishes the mutable header after its frozen definition and completed result blocks.</summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal sealed class PlayScenarioSessionCheckpoint
    {
        private const string Pointer = "_frozen_definition";
        private static readonly HashSet<string> Writers = new HashSet<string>(StringComparer.Ordinal);
        private readonly string key;
        private readonly string member;
        private readonly int? maximumBytes;
        private readonly JsonSerializer serializer;
        private readonly Action<string, string> setString;
        private WeakReference frozen;
        private WeakReference owner;
        private string identity;
        private string committed;
        private int committedBlocks;
        private int frozenBytes;
        internal Action BeforePointerWrite;

        internal PlayScenarioSessionCheckpoint(string key, Type type, string member, int? maximumBytes = null, Action<string, string> setString = null)
        {
            this.key = key;
            this.member = member;
            this.maximumBytes = maximumBytes;
            this.setString = setString ?? SessionState.SetString;
            serializer = JsonSerializer.Create(
                new JsonSerializerSettings { ContractResolver = new MutableResolver(type, member), DateParseHandling = DateParseHandling.None }
            );
        }

        private sealed class MutableResolver : DefaultContractResolver
        {
            private readonly Type type;
            private readonly string member;

            internal MutableResolver(Type type, string member)
            {
                this.type = type;
                this.member = member;
            }

            protected override JsonProperty CreateProperty(MemberInfo info, MemberSerialization serialization)
            {
                JsonProperty property = base.CreateProperty(info, serialization);
                if (info.DeclaringType == type && (property.PropertyName == member || (type == typeof(PlayScenarioRun) && property.PropertyName == "steps")))
                    property.Ignored = true;
                return property;
            }
        }

        internal void Write(object state, object definition)
        {
            // SessionState is owned by the Editor thread. A serializer or Editor callback can still reenter it.
            lock (Writers)
                if (!Writers.Add(key))
                    throw new InvalidOperationException("Scenario checkpoint publication is already in progress.");
            try
            {
                WriteCore(state, definition);
            }
            finally
            {
                lock (Writers)
                    Writers.Remove(key);
            }
        }

        private void WriteCore(object state, object definition)
        {
            var run = state as PlayScenarioRun;
            string activeIdentity = identity;
            if (run != null)
            {
                string current = SessionState.GetString(key, "");
                if (committed != null && current != committed)
                    throw new InvalidOperationException("The scenario checkpoint has been replaced by another writer.");
                // A fresh writer must choose the inactive slot even when it has not performed a restore.
                if (activeIdentity == null && current.Length != 0)
                    activeIdentity = (string)Parse(current)[Pointer];
            }
            bool changed = frozen?.Target != definition || identity == null || (run != null && owner?.Target != run);
            string next = changed
                ? (activeIdentity?.StartsWith("0:", StringComparison.Ordinal) == true ? "1:" : "0:") + Guid.NewGuid().ToString("N")
                : identity;
            string inputs = changed
                ? new JObject { ["id"] = next, ["value"] = JToken.FromObject(definition, JsonSerializer.Create()) }.ToString(Formatting.None)
                : null;
            JObject mutable = JObject.FromObject(state, serializer);
            if (run?.RemainingDetailBytes != null)
                mutable["_remaining_detail_bytes"] = run.RemainingDetailBytes.Value;
            int blocks = run == null ? 0 : PlayScenarioCheckpointSteps.Write(key, next, mutable, run, changed ? 0 : committedBlocks, serializer, setString);
            mutable[Pointer] = next;
            string json = mutable.ToString(Formatting.None);
            int bytes = inputs == null ? frozenBytes : Encoding.UTF8.GetByteCount(inputs);
            if (maximumBytes.HasValue && (long)bytes + Encoding.UTF8.GetByteCount(json) > maximumBytes.Value)
                throw new InvalidOperationException("Suite session snapshot exceeds its 40 MiB limit.");
            string slot = key + ".definition." + next[0];
            string previousSlot = changed ? SessionState.GetString(slot, "") : null;
            try
            {
                if (changed)
                    setString(slot, inputs);
                BeforePointerWrite?.Invoke();
                // The prior pointer continues to resolve until this commit succeeds.
                setString(key, json);
            }
            catch
            {
                if (changed)
                {
                    if (previousSlot.Length == 0)
                        SessionState.EraseString(slot);
                    else
                        SessionState.SetString(slot, previousSlot);
                }
                throw;
            }
            if (changed)
            {
                // Keep the previous slot until the next replacement.  The pointer write
                // is the commit point, so no fallible storage operation follows it.
                identity = next;
                frozenBytes = bytes;
                frozen = new WeakReference(definition);
                owner = run == null ? null : new WeakReference(run);
            }
            committedBlocks = blocks;
            committed = run == null ? null : json;
        }

        internal JObject Read(string saved)
        {
            JObject value = Parse(saved);
            if (value[Pointer] == null)
            {
                identity = null;
                frozen = null;
                committed = member == "scenario" ? saved : null;
                return value;
            }
            string pointer = value[Pointer].Type == JTokenType.String ? (string)value[Pointer] : null;
            if (
                pointer == null
                || pointer.Length != 34
                || (pointer[0] != '0' && pointer[0] != '1')
                || pointer[1] != ':'
                || !Guid.TryParseExact(pointer.Substring(2), "N", out _)
            )
                throw new InvalidDataException("Invalid frozen checkpoint identity.");
            string inputs = SessionState.GetString(key + ".definition." + pointer[0], "");
            if (maximumBytes.HasValue && (long)Encoding.UTF8.GetByteCount(inputs) + Encoding.UTF8.GetByteCount(saved) > maximumBytes.Value)
                throw new InvalidDataException("Suite session snapshot exceeds its limit.");
            JObject definition = Parse(inputs);
            if ((string)definition["id"] != pointer || definition["value"] == null || value[member] != null)
                throw new InvalidDataException("Frozen checkpoint identity does not match its state.");
            if (member == "scenario")
                PlayScenarioCheckpointSteps.Restore(key, pointer, value, definition["value"], JsonSerializer.Create());
            value[member] = definition["value"];
            value.Remove(Pointer);
            identity = pointer;
            frozen = null;
            committed = member == "scenario" ? saved : null;
            return value;
        }

        internal static void RestoreDetailBudget(JObject checkpoint, PlayScenarioRun run)
        {
            if (run.Status != "running")
                return;
            if (checkpoint.Property("_remaining_detail_bytes") != null)
            {
                run.RemainingDetailBytes = PlayScenarioDefinition.Integer(
                    checkpoint,
                    "_remaining_detail_bytes",
                    0,
                    PlayScenarioDefinition.MaximumReportBytes,
                    0
                );
                return;
            }
            // Older checkpoints did not track successful detail. Charge each completed row once.
            run.RemainingDetailBytes = Math.Max(0, PlayScenarioReportBudget.DetailAllowance(run.Scenario, run.RepeatCount));
            foreach (var step in run.Steps)
                if (step.Status == "passed")
                    PlayScenarioReportBudget.RetainPassedDetail(run, step);
        }

        internal void Forget()
        {
            frozen = null;
            owner = null;
            identity = null;
            committed = null;
            committedBlocks = 0;
        }

        internal static JObject Parse(string json)
        {
            using var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None, MaxDepth = 48 };
            JObject value = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            if (reader.Read())
                throw new InvalidDataException("Checkpoint has trailing JSON content.");
            return value;
        }
    }
}

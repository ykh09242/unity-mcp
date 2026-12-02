using System;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;

namespace MCPForUnity.Editor.Services.PlayScenarios
{
    /// <summary>Only rows before the engine cursor are immutable. Pending rows after its current row come from the frozen definition.</summary>
    internal static class PlayScenarioCheckpointSteps
    {
        private const int BlockSize = 16;
        private const string Blocks = "_step_blocks";
        private const string Tail = "_step_tail";

        private static int End(int cursor, int total, bool running) => running ? Math.Min(cursor + 1, total) : total;

        internal static int Write(
            string key,
            string identity,
            JObject header,
            PlayScenarioRun state,
            int committedBlocks,
            JsonSerializer serializer,
            Action<string, string> setString
        )
        {
            int total = state.Steps.Count;
            if (state.Cursor < 0 || state.Cursor > total || total > PlayScenarioDefinition.MaximumStepResults)
                throw new InvalidDataException("Invalid scenario checkpoint cursor.");
            bool running = state.Status == "running";
            int blocks = (running ? state.Cursor : total) / BlockSize;
            if (blocks < committedBlocks)
                throw new InvalidOperationException("Scenario checkpoint cursor moved behind a committed block.");

            JArray Rows(int from, int end)
            {
                var rows = new JArray();
                for (int index = from; index < end; index++)
                    rows.Add(JObject.FromObject(state.Steps[index], serializer));
                return rows;
            }

            // Uncommitted blocks are invisible until the header publishes their count. A retry may replace them.
            for (int block = committedBlocks; block < blocks; block++)
            {
                var page = new JObject
                {
                    ["id"] = identity,
                    ["block"] = block,
                    ["rows"] = Rows(block * BlockSize, (block + 1) * BlockSize),
                };
                setString(BlockKey(key, identity, block), page.ToString(Formatting.None));
            }
            header[Blocks] = blocks;
            header[Tail] = Rows(blocks * BlockSize, End(state.Cursor, total, running));
            return blocks;
        }

        internal static void Restore(string key, string identity, JObject header, JToken frozenDefinition, JsonSerializer serializer)
        {
            if (header[Blocks] == null && header[Tail] == null && header["steps"] is JArray)
                return; // Earlier checkpoints embedded the complete ledger.
            if (
                header[Blocks]?.Type != JTokenType.Integer
                || !(header[Tail] is JArray tail)
                || header["steps"] != null
                || header["cursor"]?.Type != JTokenType.Integer
                || header["repeat_count"]?.Type != JTokenType.Integer
                || header["status"]?.Type != JTokenType.String
            )
                throw new InvalidDataException("Incomplete scenario checkpoint ledger.");
            int repeats = (int)header["repeat_count"];
            var definition = frozenDefinition.ToObject<PlayScenarioDefinition>(serializer);
            int perIteration = definition.SetupSteps.Count + definition.Steps.Count + definition.CleanupSteps.Count;
            if (
                repeats < 1
                || repeats > PlayScenarioDefinition.MaximumRepeats
                || perIteration < 1
                || (long)perIteration * repeats > PlayScenarioDefinition.MaximumStepResults
            )
                throw new InvalidDataException("Invalid scenario checkpoint ledger size.");
            int total = perIteration * repeats;
            int cursor = (int)header["cursor"];
            int blocks = (int)header[Blocks];
            bool running = (string)header["status"] == "running";
            if (
                cursor < 0
                || cursor > total
                || blocks != (running ? cursor : total) / BlockSize
                || tail.Count != End(cursor, total, running) - blocks * BlockSize
            )
                throw new InvalidDataException("Scenario checkpoint ledger does not match its cursor.");

            var rows = new JArray();
            for (int block = 0; block < blocks; block++)
            {
                JObject page = PlayScenarioSessionCheckpoint.Parse(SessionState.GetString(BlockKey(key, identity, block), ""));
                if (
                    (string)page["id"] != identity
                    || page["block"]?.Type != JTokenType.Integer
                    || (int)page["block"] != block
                    || !(page["rows"] is JArray batch)
                    || batch.Count != BlockSize
                )
                    throw new InvalidDataException("Scenario checkpoint block does not match its committed identity.");
                foreach (JToken row in batch)
                    rows.Add(row);
            }
            foreach (JToken row in tail)
                rows.Add(row);
            if (rows.Count < total)
            {
                var pending = PlayScenarioEngine.CreatePendingSteps(definition, repeats);
                for (int index = rows.Count; index < total; index++)
                    rows.Add(JObject.FromObject(pending[index], serializer));
            }
            header.Remove(Blocks);
            header.Remove(Tail);
            header["steps"] = rows;
        }

        // Two bounded sets of keys alternate with their frozen-definition slots.
        private static string BlockKey(string key, string identity, int block) => key + ".steps." + identity[0] + "." + block;
    }
}

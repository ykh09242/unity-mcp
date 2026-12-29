using System;
using System.IO;
using System.Linq;
using System.Text;
using MCPForUnity.Editor.Services.PlayScenarios;
using Newtonsoft.Json;

namespace MCPForUnity.Runtime.PlayScenarios
{
    internal static class PlayScenarioReportBudget
    {
        internal static PlayScenarioRun CreateRun(
            PlayScenarioDefinition definition,
            string jobId,
            int repeats,
            int timeoutSeconds,
            long now,
            bool player = true
        )
        {
            int allowance = DetailAllowance(definition, repeats);
            if (allowance < 0)
                throw new ArgumentException(
                    $"The requested repetitions cannot reserve a complete {(player ? "Player" : "Editor")} report within 16 MiB. Reduce repeat_count or split the scenario."
                );
            var run = PlayScenarioEngine.Create(definition, jobId, repeats, timeoutSeconds, now);
            run.ExecutionEnvironment = player ? "player" : "editor";
            run.RemainingDetailBytes = allowance;
            return run;
        }

        internal static int DetailAllowance(PlayScenarioDefinition definition, int repeats)
        {
            // Independent of repetitions: log tail (50), timeline (128), structured failures
            // (primary + 16 cleanup), failure text on up to 33 steps, soak/loader envelopes.
            const int fixedReserve = 5 * 1024 * 1024;
            long reserved =
                fixedReserve
                + Encoding.UTF8.GetByteCount(Newtonsoft.Json.Linq.JObject.FromObject(definition, JsonSerializer.Create()).ToString(Formatting.None));
            int iterationBytes = 256; // Complete timestamps, index and outcome.
            if (definition.Metrics.Enabled)
                iterationBytes += 14 * 1024; // Includes a 2048-character JSON-escaped error.
            if (definition.Resources?.Enabled == true)
            {
                // Up to 32 descriptions survive a check. A failure stops further iterations.
                int allowed = Math.Min(32, definition.Resources.MaxHandles + definition.Resources.MaxSubscriptions + definition.Resources.MaxScriptableObjects);
                const int resourceBytes = 5 * 1024; // Bounded strings (768 UTF-16 units), scalar fields and keys.
                iterationBytes += 512 + allowed * resourceBytes;
                reserved += 32 * resourceBytes + 14 * 1024;
            }
            foreach (var step in definition.SetupSteps.Concat(definition.Steps).Concat(definition.CleanupSteps))
            {
                // Includes all keys, numeric counters/timestamps and the longest status. Size
                // the authored identity with the same UTF-8 JSON escaping as final publication.
                iterationBytes += 384 + JsonBytes(step.Name) + JsonBytes(step.Action);
                if (step.Performance != null)
                    iterationBytes += 512;
                if (step.Screenshot != null)
                    iterationBytes += 640;
                if (step.Action == "wait_events" || step.Action == "mark_events")
                    iterationBytes += 1056; // CheckSize bounds the serialized proof itself to 1024.
            }
            reserved += (long)iterationBytes * repeats;
            return (int)Math.Max(-1, PlayScenarioDefinition.MaximumReportBytes - reserved);
        }

        internal static void RetainPassedDetail(PlayScenarioRun run, PlayScenarioStepResult result)
        {
            if (!run.RemainingDetailBytes.HasValue || result.Detail == null)
                return;
            int remaining = run.RemainingDetailBytes.Value;
            if (result.Detail.Length <= remaining)
            {
                int bytes = JsonBytes(result.Detail);
                if (bytes <= remaining)
                {
                    run.RemainingDetailBytes = remaining - bytes;
                    return;
                }
            }
            result.Detail = null;
            run.OmittedPassedStepDetails++;
        }

        private static int JsonBytes(string value) => Encoding.UTF8.GetByteCount(JsonConvert.ToString(value));
    }

    /// <summary>Explicit regular files only. Final output never replaces existing evidence.</summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    public static class PlayScenarioPlayerFiles
    {
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        public static string CheckedAbsolute(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
                throw new ArgumentException("An absolute Player file path is required.");
            string full = Path.GetFullPath(path);
            for (string current = full; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
                if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Player paths cannot traverse symbolic links or reparse points.");
            return full;
        }

        internal static string WriteCheckpoint(string directory, int iteration, PlayScenarioStepResult step, byte[] png, ref long checkpointBytes)
        {
            PlayScenarioDefinition.ValidateName(step.Screenshot.Name);
            if (step.Stage != "setup" && step.Stage != "main" && step.Stage != "cleanup")
                throw new ArgumentException("Unknown checkpoint stage.");
            string filename = "checkpoint-" + iteration + "-" + step.Iteration + "-" + step.Stage + "-" + step.StepIndex + "-" + step.Screenshot.Name + ".png";
            string path = CheckedAbsolute(Path.Combine(directory, filename));
            if (
                png == null
                || png.Length == 0
                || png.Length > PlayScenarioScreenshotOptions.MaximumPngBytes
                || checkpointBytes + png.Length > PlayScenarioScreenshotOptions.MaximumRunPngBytes
            )
                throw new IOException("Checkpoint PNG exceeds the 320-MiB image or 8-GiB session artifact budget.");
            WriteNew(path, stream => stream.Write(png, 0, png.Length));
            checkpointBytes += png.Length;
            return filename;
        }

        public static string Read(string path, int limit)
        {
            path = CheckedAbsolute(path);
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (stream.Length <= 0 || stream.Length > limit)
                    throw new IOException("Player file exceeds its bounded size.");
                using (var reader = new StreamReader(stream, Utf8, false))
                    return reader.ReadToEnd();
            }
        }

        public static bool IsWithin(string root, string path)
        {
            root = DirectoryPath(root);
            path = DirectoryPath(path);
            var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string prefix = root.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal) ? root : root + Path.DirectorySeparatorChar;
            return string.Equals(root, path, comparison) || path.StartsWith(prefix, comparison);
        }

        public static bool CanWriteRunDirectory(string buildRoot, string directory, int schemaVersion) => schemaVersion == 1 || !IsWithin(buildRoot, directory);

        private static string DirectoryPath(string path)
        {
            string full = CheckedAbsolute(path);
            return full.Length > Path.GetPathRoot(full).Length ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
        }

        /// <summary>Replaces only a previously created diagnostic file, without a delete/rename gap.</summary>
        public static void ReplaceExisting(string path, string json, int limit)
        {
            path = CheckedAbsolute(path);
            byte[] bytes = Encode(json, limit);
            string temporary = CheckedAbsolute(path + ".tmp");
            if (!File.Exists(path) || File.Exists(temporary))
                throw new IOException("Player diagnostic ownership is unavailable or stale.");
            bool created = false;
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                for (int retry = 0; ; retry++)
                {
                    CheckedAbsolute(path);
                    CheckedAbsolute(temporary);
                    try
                    {
                        File.Replace(temporary, path, null);
                        break;
                    }
                    catch (IOException conflict) when (retry < 5 && ((conflict.HResult & 0xffff) == 32 || (conflict.HResult & 0xffff) == 33))
                    {
                        // Existing Windows diagnostic readers may briefly omit FileShare.Delete.
                        // Preserve the old snapshot through a bounded 62 ms retry window.
                        System.Threading.Thread.Sleep(2 << retry);
                    }
                }
            }
            catch
            {
                RemoveTemporary(temporary, created);
                throw;
            }
        }

        public static void WriteNew(string path, string json, int limit)
        {
            byte[] bytes = Encode(json, limit);
            WriteNew(path, stream => stream.Write(bytes, 0, bytes.Length));
        }

        internal static void WriteNew(string path, Action<FileStream> write)
        {
            path = CheckedAbsolute(path);
            string temporary = CheckedAbsolute(path + ".tmp");
            if (File.Exists(path) || File.Exists(temporary))
                throw new IOException("Player output already exists; use a fresh run directory.");
            bool created = false;
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    write(stream);
                    stream.Flush(true);
                }
                File.Move(temporary, path);
            }
            catch
            {
                RemoveTemporary(temporary, created);
                throw;
            }
        }

        private static byte[] Encode(string json, int limit)
        {
            int length = Utf8.GetByteCount(json);
            if (length == 0 || length > limit)
                throw new IOException("Player output exceeds its bounded size.");
            return Utf8.GetBytes(json);
        }

        private static void RemoveTemporary(string temporary, bool created)
        {
            if (!created)
                return;
            try
            {
                File.Delete(temporary);
            }
            catch
            {
                // Cleanup must not replace the original write or publication exception.
            }
        }
    }
}

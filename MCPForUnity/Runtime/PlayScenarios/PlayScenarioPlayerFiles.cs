using System;
using System.IO;
using System.Text;
using MCPForUnity.Editor.Services.PlayScenarios;

namespace MCPForUnity.Runtime.PlayScenarios
{
    /// <summary>Explicit regular files only. Final output never replaces existing evidence.</summary>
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
                CheckedAbsolute(path);
                File.Replace(temporary, path, null);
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

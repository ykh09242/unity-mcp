using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Services.AssetGen;

namespace MCPForUnity.Editor.Services.SourceFreshness
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal static class SourceSnapshotCollector
    {
        internal static Task<SourceSnapshot> CaptureAsync(SourceScope scope, CancellationToken cancellation) =>
            Task.Run(() => Capture(scope, cancellation), cancellation);

        private static SourceSnapshot Capture(SourceScope scope, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            var reasons = new HashSet<string>(scope.Reasons, StringComparer.Ordinal);
            string sourceDigest = null;
            int fileCount = 0;
            long size = 0;
            // A metadata-limited scope has no compiler input list. A file scan cannot complete it.
            if (!reasons.Contains("metadata_limit"))
            {
                var first = Sample(scope, cancellation, reasons, out size);
                // Two content scans also check membership. File timestamps alone are not evidence.
                var second = Sample(scope, cancellation, reasons, out _);
                if (
                    first.Count != second.Count
                    || first.Any(pair => !second.TryGetValue(pair.Key, out byte[] hash) || !pair.Value.AsSpan().SequenceEqual(hash))
                )
                    reasons.Add("inputs_changed_during_scan");
                sourceDigest = DigestInputs(first, cancellation);
                fileCount = first.Count;
            }
            return new SourceSnapshot(
                SourceSnapshot.Hash(scope.ProjectRoot.Replace('\\', '/')),
                scope.SessionId,
                sourceDigest ?? SourceSnapshot.Hash(string.Empty),
                SourceSnapshot.Hash(scope.Context),
                reasons.Count == 0,
                reasons.OrderBy(r => r).ToArray(),
                fileCount,
                size,
                unityVersion: scope.UnityVersion
            );
        }

        // Keep the exact v1 manifest bytes (ordinal name, NUL, lower-case
        // digest, LF between records). Sort only the first pass and avoid a
        // project-sized joined string and its UTF-8 copy.
        private static string DigestInputs(Dictionary<string, byte[]> files, CancellationToken cancellation)
        {
            const string hex = "0123456789abcdef";
            var names = files.Keys.ToArray();
            Array.Sort(names, StringComparer.Ordinal);
            using var digest = new ArtifactDigest();
            byte[] buffer = new byte[65536];
            int offset = 0;
            for (int i = 0; i < names.Length; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                string name = names[i];
                byte[] hash = files[name];
                int capacity = Encoding.UTF8.GetMaxByteCount(name.Length) + 2 + hash.Length * 2;
                if (capacity > buffer.Length - offset)
                {
                    digest.Append(buffer, offset);
                    offset = 0;
                    if (capacity > buffer.Length)
                        buffer = new byte[capacity];
                }
                if (i != 0)
                    buffer[offset++] = (byte)'\n';
                offset += Encoding.UTF8.GetBytes(name, 0, name.Length, buffer, offset);
                buffer[offset++] = 0;
                foreach (byte b in hash)
                {
                    buffer[offset++] = (byte)hex[b >> 4];
                    buffer[offset++] = (byte)hex[b & 15];
                }
            }
            digest.Append(buffer, offset);
            return digest.FinishHex();
        }

        private static Dictionary<string, byte[]> Sample(SourceScope scope, CancellationToken cancellation, HashSet<string> reasons, out long bytes)
        {
            var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var content = new Dictionary<string, byte[]>(Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var directories = new HashSet<string>(content.Comparer);
            var buffer = new byte[65536];

            bool CheckDirectory(string path)
            {
                if (path == null || directories.Contains(path))
                    return true;
                if (!CheckDirectory(Path.GetDirectoryName(path)) || (scope.FileSystem.Attributes(path) & FileAttributes.ReparsePoint) != 0)
                    return false;
                directories.Add(path);
                return true;
            }

            long total = 0;
            int entries = 0;
            bool limit = false;
            bool Excluded(string name, string absolute, bool compilerInput)
            {
                bool Blocked(string value)
                {
                    for (
                        int index = value.IndexOf(".env", StringComparison.OrdinalIgnoreCase);
                        index >= 0;
                        index = value.IndexOf(".env", index + 4, StringComparison.OrdinalIgnoreCase)
                    )
                        if (index == 0 || value[index - 1] == '/' || value[index - 1] == '\\')
                            return true;
                    return false;
                }
                if (!Blocked(name) && !Blocked(absolute))
                    return false;
                if (compilerInput)
                    reasons.Add("excluded_compilation_input");
                return true;
            }
            void Add(string name, string path, bool compilerInput = false, bool discovered = false)
            {
                cancellation.ThrowIfCancellationRequested();
                if (limit)
                    return;
                string absolute = discovered ? path : Path.GetFullPath(path);
                if ((!discovered && Excluded(name, absolute, compilerInput)) || files.ContainsKey(name))
                    return;
                bool possibleNative = !compilerInput && path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
                bool FileBudgetExceeded()
                {
                    if (files.Count < scope.MaxFiles)
                        return false;
                    limit = true;
                    reasons.Add("input_limit");
                    return true;
                }
                if (!possibleNative && FileBudgetExceeded())
                    return;
                try
                {
                    if (content.TryGetValue(absolute, out byte[] existing))
                    {
                        if (!FileBudgetExceeded())
                            files[name] = existing;
                        return;
                    }
                    // Refuse links, including linked ancestors of explicitly supplied references.
                    if (!CheckDirectory(Path.GetDirectoryName(absolute)) || (scope.FileSystem.Attributes(absolute) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("Linked compiler input");
                    using var input = scope.FileSystem.Open(path);
                    // Explicit compiler inputs are always hashed, regardless of extension or header.
                    if (possibleNative && (NativePlugin(input, buffer) || FileBudgetExceeded()))
                        return;
                    using var hash = new ArtifactDigest();
                    while (true)
                    {
                        long remaining = scope.MaxBytes - total;
                        // Probe for EOF at the boundary without counting or hashing another byte.
                        int read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, Math.Max(1, remaining)));
                        cancellation.ThrowIfCancellationRequested();
                        if (read == 0)
                            break;
                        if (remaining <= 0)
                        {
                            limit = true;
                            reasons.Add("input_limit");
                            return;
                        }
                        total += read;
                        hash.Append(buffer, read);
                    }
                    content[absolute] = files[name] = hash.Finish();
                }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is System.Security.SecurityException)
                {
                    reasons.Add("unreadable_or_linked_input");
                }
            }
            void Walk(string name, string path, bool discovered = false)
            {
                cancellation.ThrowIfCancellationRequested();
                if (limit || (!discovered && (Excluded(name, Path.GetFullPath(path), false) || !scope.FileSystem.DirectoryExists(path))))
                    return;
                try
                {
                    if (!CheckDirectory(discovered ? path : Path.GetFullPath(path)))
                    {
                        reasons.Add("linked_input_root");
                        return;
                    }
                    foreach (var (child, directory) in scope.FileSystem.Children(path))
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (++entries > scope.MaxFiles * 4L || limit)
                        {
                            reasons.Add("input_limit");
                            limit = true;
                            return;
                        }
                        string leaf = Path.GetFileName(child);
                        string relative = name + "/" + leaf;
                        if (Excluded(relative, child, false))
                            continue;
                        if (directory ?? scope.FileSystem.DirectoryExists(child))
                        {
                            if (!leaf.StartsWith(".", StringComparison.Ordinal) && !leaf.EndsWith("~", StringComparison.Ordinal))
                                Walk(relative, child, discovered: true);
                        }
                        else if (Relevant(relative))
                            Add(relative, child, discovered: true);
                    }
                }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is System.Security.SecurityException)
                {
                    reasons.Add("input_enumeration_failed");
                }
            }
            foreach (var root in scope.Roots.OrderBy(p => p.Key, StringComparer.Ordinal))
                Walk(root.Key, root.Value);
            foreach (string name in new[] { ".editorconfig", ".globalconfig", "csc.rsp" })
            {
                string path = Path.Combine(scope.ProjectRoot, name);
                if (!Excluded(name, path, false) && scope.FileSystem.FileExists(path))
                    Add(name, path, discovered: true);
            }
            foreach (var input in scope.Inputs.OrderBy(p => p.Key, StringComparer.Ordinal))
                Add(input.Key, input.Value, true);
            bytes = total;
            return files;
        }

        // A discovery-only PE DLL without a CLI directory cannot be a managed reference.
        // Fall back to the full content digest for short, unknown or ambiguous headers.
        private static bool NativePlugin(Stream input, byte[] buffer)
        {
            if (!input.CanSeek || input.Length < 512)
                return false;
            try
            {
                if (input.Read(buffer, 0, 64) != 64 || BitConverter.ToUInt16(buffer, 0) != 0x5a4d)
                    return false;
                int pe = BitConverter.ToInt32(buffer, 60);
                if (pe < 64 || pe > input.Length - 264)
                    return false;
                input.Position = pe;
                if (
                    input.Read(buffer, 0, 264) != 264
                    || BitConverter.ToUInt32(buffer, 0) != 0x4550
                    || BitConverter.ToUInt16(buffer, 6) == 0
                    || (BitConverter.ToUInt16(buffer, 22) & 0x2000) == 0
                )
                    return false;
                int magic = BitConverter.ToUInt16(buffer, 24);
                int directory =
                    magic == 0x10b ? 96
                    : magic == 0x20b ? 112
                    : 0;
                return directory != 0
                    && BitConverter.ToUInt16(buffer, 20) >= directory + 128
                    && BitConverter.ToUInt32(buffer, 24 + directory - 4) == 16
                    && BitConverter.ToUInt64(buffer, 24 + directory + 14 * 8) == 0;
            }
            finally
            {
                input.Position = 0;
            }
        }

        // Unity's supported plug-in file/bundle types, plus C# assembly/compiler inputs.
        private static readonly HashSet<string> CompilationAssetExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".cs",
            ".dll",
            ".asmdef",
            ".asmref",
            ".rsp",
            ".a",
            ".aar",
            ".bc",
            ".c",
            ".cc",
            ".cpp",
            ".def",
            ".dylib",
            ".h",
            ".jar",
            ".jslib",
            ".jspre",
            ".m",
            ".mm",
            ".prx",
            ".rpl",
            ".lib",
            ".wasm",
            ".so",
            ".sprx",
            ".suprx",
            ".swift",
            ".winmd",
            ".xcframework",
            ".xex",
            ".xib",
            ".androidlib",
            ".bundle",
            ".framework",
            ".plugin",
        };

        internal static bool IsCompilationExtension(string extension) => CompilationAssetExtensions.Contains(extension);

        private static bool Relevant(string path)
        {
            string name = Path.GetFileName(path);
            if (name.StartsWith(".env", StringComparison.OrdinalIgnoreCase))
                return false;
            string extension = Path.GetExtension(path).ToLowerInvariant();
            if (extension == ".meta")
            {
                string owner = path.Substring(0, path.Length - extension.Length);
                string ownerExtension = Path.GetExtension(owner);
                return IsCompilationExtension(ownerExtension) || (!ownerExtension.Equals(".meta", StringComparison.OrdinalIgnoreCase) && Relevant(owner));
            }
            return extension == ".cs"
                || extension == ".asmdef"
                || extension == ".asmref"
                || extension == ".rsp"
                || extension == ".dll"
                || extension == ".ruleset"
                || extension == ".globalconfig"
                || name == ".editorconfig"
                || name == "manifest.json"
                || name == "packages-lock.json"
                || name == "package.json"
                || (path.StartsWith("ProjectSettings/", StringComparison.Ordinal) && (extension == ".asset" || extension == ".txt"));
        }
    }
}

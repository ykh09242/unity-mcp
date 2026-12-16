#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Services.ScriptQuality
{
    internal static class AnalysisHostInstallation
    {
        private const string Schema = "unity-mcp/script-analysis-install@1";
        internal static readonly string[] SourceFiles =
        {
            "ScriptDiagnosticsHost.csproj",
            "packages.lock.json",
            "Program.cs",
            "Protocol.cs",
            "WireProtocol.cs",
            "AnalyzerRunner.cs",
            "AnalyzerConfiguration.cs",
            "LoaderBindingCollector.cs",
            "AssemblyInfo.cs",
            "THIRD-PARTY-NOTICES.md",
        };

        private const string NugetConfiguration =
            "<configuration><packageSources><clear/><add key=\"nuget.org\" value=\"https://api.nuget.org/v3/index.json\" /></packageSources></configuration>";

        private static string SdkConfiguration(string sdk) =>
            new JObject
            {
                ["sdk"] = new JObject { ["version"] = sdk, ["rollForward"] = "disable" },
            }.ToString();

        internal static void RequireUnlinked(string path)
        {
            for (
                FileSystemInfo? item = new FileInfo(Path.GetFullPath(path));
                item != null;
                item = item is FileInfo file ? file.Directory : ((DirectoryInfo)item).Parent
            )
            {
                // Walk canonical paths: Unity Mono's Parent repeats the extended drive root.
                try
                {
                    if ((File.GetAttributes(IoPath(item.FullName)) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("linked_host_path");
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
        }

        internal static string SourceSignature(string source)
        {
            RequireUnlinked(source);
            var entries = new StringBuilder();
            foreach (string name in SourceFiles.OrderBy(name => name, StringComparer.Ordinal))
            {
                string path = Path.Combine(source, name);
                RequireUnlinked(path);
                if (new FileInfo(IoPath(path)).Length > 2 * 1024 * 1024)
                    throw new IOException("host_source_limit");
                entries.Append(name).Append('\n').Append(Hash(path)).Append('\n');
            }
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(entries.ToString()))).Replace("-", "").ToLowerInvariant();
        }

        internal static JObject? Inspect(string root, out string? reason, string? expectedSource = null)
        {
            reason = "analyzer_unavailable";
            try
            {
                RequireUnlinked(root);
                string path = Path.Combine(root, "current.json");
                if (!File.Exists(path))
                    return null;
                RequireUnlinked(path);
                if (new FileInfo(path).Length > 128 * 1024)
                    throw new IOException("installation_manifest_limit");
                var manifest = JObject.Parse(File.ReadAllText(path));
                string? id = (string?)manifest["directory"];
                if ((string?)manifest["schema"] != Schema || id == null || id.Length != 32 || !id.All(Uri.IsHexDigit))
                    throw new IOException("unowned_host_manifest");
                string host = Path.Combine(root, id, "publish", "ScriptDiagnosticsHost.dll");
                RequireUnlinked(host);
                if (!File.Exists(host))
                    throw new IOException("host_files_missing");
                if (expectedSource != null && (string?)manifest["source_signature"] != expectedSource)
                    throw new IOException("analysis_host_update_required");
                reason = null;
                return manifest;
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is JsonException)
            {
                reason = error.Message;
                return null;
            }
        }

        internal static string ResolveVerifiedHost(string root, string? expectedSource = null)
        {
            JObject manifest = Inspect(root, out string? reason, expectedSource) ?? throw new IOException(reason);
            // Inspect verifies the directory before returning the manifest.
            string directory = ((string?)manifest["directory"])!;
            string publish = Path.GetFullPath(Path.Combine(root, directory, "publish"));
            var hashes = manifest["hashes"] as JObject ?? throw new IOException("host_integrity_unavailable");
            if (hashes.Count == 0 || hashes.Count > 512)
                throw new IOException("host_integrity_limit");
            long bytes = 0;
            foreach (var entry in hashes.Properties())
            {
                string path = Path.GetFullPath(Path.Combine(publish, entry.Name));
                if (!path.StartsWith(publish + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("invalid_host_manifest_path");
                RequireUnlinked(path);
                bytes += new FileInfo(IoPath(path)).Length;
                if (bytes > 128L * 1024 * 1024 || Hash(path) != (string?)entry.Value)
                    throw new IOException("host_integrity_changed");
            }
            var actual = Directory
                .GetFiles(publish, "*", SearchOption.AllDirectories)
                .Select(path => Relative(publish, path))
                .OrderBy(p => p, StringComparer.Ordinal);
            if (!actual.SequenceEqual(hashes.Properties().Select(p => p.Name).OrderBy(p => p, StringComparer.Ordinal)))
                throw new IOException("host_inventory_changed");
            return Path.Combine(publish, "ScriptDiagnosticsHost.dll");
        }

        internal static async Task<JObject> InstallAsync(string source, string root, AnalysisHostProcess owner, CancellationToken cancellation)
        {
            RequireUnlinked(source);
            RequireUnlinked(root);
            string sourceSignature = SourceSignature(source);
            string pointer = Path.Combine(root, "current.json");
            string? expected = File.Exists(pointer) ? Hash(pointer) : null;
            JObject? previous = expected == null ? null : Inspect(root, out _);
            if (expected != null && previous == null)
                throw new IOException("unowned_host_manifest");
            string id = Guid.NewGuid().ToString("N");
            string stage = Path.Combine(root, id);
            bool committed = false;
            cancellation.ThrowIfCancellationRequested();
            Directory.CreateDirectory(root);
            if (previous != null)
            {
                string oldStage = Path.Combine(root, (string)previous["directory"]!);
                if (SourceFiles.All(name => File.Exists(Path.Combine(oldStage, name))) && SourceSignature(oldStage) == (string?)previous["source_signature"])
                {
                    // Preserve per-file proof in the existing retry plan. A lock can
                    // interrupt retirement after earlier inputs have disappeared.
                    var inputs = new JObject();
                    foreach (string name in SourceFiles)
                        inputs[name] = Hash(Path.Combine(oldStage, name));
                    previous["retired_inputs"] = inputs;
                }
            }
            string plan = Path.Combine(root, ".cleanup-" + id + ".json");
            using (var file = new FileStream(plan, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(file, new UTF8Encoding(false)))
                writer.Write(
                    new JObject
                    {
                        ["schema"] = Schema,
                        ["directory"] = id,
                        ["previous"] = previous,
                    }.ToString(Formatting.None)
                );
            try
            {
                Directory.CreateDirectory(stage);
                // The same atomic switch that publishes the host consumes this file.
                // A canceled build keeps it even when a later build replaces the pointer.
                string pending = Path.Combine(stage, "current.json");
                using (File.Create(pending)) { }
                foreach (string name in SourceFiles)
                {
                    string input = Path.Combine(source, name);
                    RequireUnlinked(input);
                    if (new FileInfo(input).Length > 2 * 1024 * 1024)
                        throw new IOException("host_source_limit");
                    File.Copy(input, Path.Combine(stage, name), false);
                }
                if (SourceSignature(stage) != sourceSignature)
                    throw new IOException("host_source_changed");
                File.WriteAllText(Path.Combine(stage, "NuGet.Config"), NugetConfiguration, new UTF8Encoding(false));
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                deadline.CancelAfter(TimeSpan.FromMinutes(10));
                string sdk = Encoding.UTF8.GetString(await owner.RunAsync("dotnet", new[] { "--version" }, stage, null, false, deadline.Token)).Trim();
                if (!Version.TryParse(sdk, out var version) || version.Major < 10)
                    throw new IOException("dotnet_sdk_10_required");
                // Freeze the selected SDK for this stage; target projects/global imports are never built.
                File.WriteAllText(Path.Combine(stage, "global.json"), SdkConfiguration(sdk));
                await owner.RunAsync(
                    "dotnet",
                    new[]
                    {
                        "publish",
                        Path.Combine(stage, "ScriptDiagnosticsHost.csproj"),
                        "--configuration",
                        "Release",
                        "--output",
                        Path.Combine(stage, "publish"),
                        "--disable-build-servers",
                        "--nologo",
                        "--verbosity",
                        "quiet",
                        "-nodeReuse:false",
                        "-maxcpucount:1",
                        "-p:RestoreLockedMode=true",
                        "-p:UseSharedCompilation=false",
                        "-p:ImportDirectoryBuildProps=false",
                        "-p:ImportDirectoryBuildTargets=false",
                        "-p:ImportDirectoryPackagesProps=false",
                        "-p:RestoreConfigFile=" + Path.Combine(stage, "NuGet.Config"),
                    },
                    stage,
                    null,
                    false,
                    deadline.Token
                );
                string publish = Path.Combine(stage, "publish");
                byte[] capabilities = await owner.RunAsync(
                    "dotnet",
                    new[] { Path.Combine(publish, "ScriptDiagnosticsHost.dll"), "--capabilities" },
                    stage,
                    null,
                    true,
                    deadline.Token
                );
                var result = JObject.Parse(Encoding.UTF8.GetString(capabilities));
                if ((int?)result["protocol"] != 1 || (bool?)result["complete"] != true)
                    throw new IOException("host_protocol_mismatch");
                File.Copy(Path.Combine(stage, "THIRD-PARTY-NOTICES.md"), Path.Combine(publish, "THIRD-PARTY-NOTICES.md"), false);
                var hashes = new JObject();
                foreach (string file in Directory.GetFiles(publish, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal))
                    hashes[Relative(publish, file)] = Hash(file);
                var manifest = new JObject
                {
                    ["schema"] = Schema,
                    ["source_signature"] = sourceSignature,
                    ["directory"] = id,
                    ["sdk"] = sdk,
                    ["runtime"] = result["providers"]?["runtime"],
                    ["verified_at_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    ["providers"] = result["providers"],
                    ["hashes"] = hashes,
                };
                File.WriteAllText(pending, manifest.ToString(Formatting.None), new UTF8Encoding(false));
                deadline.Token.ThrowIfCancellationRequested();
                if (SourceSignature(source) != sourceSignature)
                    throw new IOException("host_source_changed");
                RequireUnlinked(root);
                if ((File.Exists(pointer) ? Hash(pointer) : null) != expected)
                    throw new IOException("host_installation_changed");
                if (expected == null)
                    File.Move(pending, pointer);
                else
                    File.Replace(pending, pointer, null);
                committed = true;
                return manifest;
            }
            finally
            {
                owner.CheckRetirements(() =>
                {
                    FinishCleanup(stage, committed, root, previous, plan);
                });
            }
        }

        // A reload drops in-memory callbacks. Only resume uniquely identified plans
        // after the previous Editor domain's child is confirmed gone.
        internal static bool TryResumeCleanup(string root, AnalysisHostProcess owner)
        {
            // The Editor invokes recovery synchronously between installs. A verified
            // path can already have a reader before RunAsync acquires a process slot.
            if (owner.Occupied != 0 || owner.HasInstallationReaders)
                return false;
            try
            {
                RequireUnlinked(root);
                if (!Directory.Exists(root))
                    return true;
                var current = Inspect(root, out _);
                if (current == null && File.Exists(Path.Combine(root, "current.json")))
                    return true;
                foreach (string plan in Directory.GetFiles(root, ".cleanup-*.json"))
                {
                    try
                    {
                        RequireUnlinked(plan);
                        if (new FileInfo(plan).Length > 256 * 1024)
                            continue;
                        var record = JObject.Parse(File.ReadAllText(plan));
                        string? id = (string?)record["directory"];
                        if (
                            (string?)record["schema"] != Schema
                            || id == null
                            || !Guid.TryParseExact(id, "N", out _)
                            || Path.GetFileName(plan) != ".cleanup-" + id + ".json"
                        )
                            continue;
                        var previous = record["previous"] as JObject;
                        if (previous != null && ((string?)previous["schema"] != Schema || !Guid.TryParseExact((string?)previous["directory"], "N", out _)))
                            continue;
                        string stage = Path.Combine(root, id);
                        string pending = Path.Combine(stage, "current.json");
                        RequireUnlinked(pending);
                        bool published = current != null && ((string?)current["directory"] == id || !File.Exists(pending));
                        FinishCleanup(stage, published, root, previous, plan);
                    }
                    catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is JsonException || e is ArgumentException) { }
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            return true;
        }

        private static void FinishCleanup(string stage, bool committed, string root, JObject? previous, string plan)
        {
            try
            {
                CleanupStage(stage, committed);
                if (committed && previous != null)
                    RetirePrevious(root, previous);
                File.Delete(plan);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is JsonException) { }
        }

        private static void DeleteOwnedFile(string path)
        {
            RequireUnlinked(path);
            if (File.Exists(path))
            {
                var flags = File.GetAttributes(path);
                if ((flags & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(path, flags & ~FileAttributes.ReadOnly);
            }
            File.Delete(path);
        }

        private static void DeleteBuildTree(string directory)
        {
            RequireUnlinked(directory);
            if (!Directory.Exists(directory))
                return;
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
            {
                RequireUnlinked(entry);
                if (Directory.Exists(entry))
                    DeleteBuildTree(entry);
                else
                    DeleteOwnedFile(entry);
            }
            Directory.Delete(directory);
        }

        private static void CleanupStage(string stage, bool committed)
        {
            // Propagate failed deletes to FinishCleanup so it retains the retry plan.
            RequireUnlinked(stage);
            if (!Directory.Exists(stage))
                return;
            foreach (string name in SourceFiles.Concat(new[] { "NuGet.Config", "global.json" }))
            {
                string file = Path.Combine(stage, name);
                RequireUnlinked(file);
                DeleteOwnedFile(file);
            }
            DeleteBuildTree(Path.Combine(stage, "bin"));
            DeleteBuildTree(Path.Combine(stage, "obj"));
            if (!committed)
            {
                DeleteBuildTree(Path.Combine(stage, "publish"));
                string pending = Path.Combine(stage, "current.json");
                RequireUnlinked(pending);
                File.Delete(pending);
                if (!Directory.EnumerateFileSystemEntries(stage).Any())
                    Directory.Delete(stage);
            }
        }

        private static void RetirePrevious(string root, JObject previous)
        {
            string id = (string)previous["directory"]!;
            var current = Inspect(root, out _);
            if (current == null)
                throw new IOException("host_pointer_unavailable");
            if (id == (string?)current["directory"] || !(previous["hashes"] is JObject hashes) || hashes.Count > 512)
                return;
            string stage = Path.Combine(root, id);
            string publish = Path.Combine(stage, "publish");
            RequireUnlinked(publish);
            if (
                previous["retired_inputs"] is JObject inputs
                && inputs.Count == SourceFiles.Length
                && SourceFiles.All(name => inputs[name]?.Type == JTokenType.String)
            )
            {
                DeleteBuildTree(Path.Combine(stage, "bin"));
                DeleteBuildTree(Path.Combine(stage, "obj"));
                foreach (string name in SourceFiles)
                {
                    string path = Path.Combine(stage, name);
                    RequireUnlinked(path);
                    if (File.Exists(path) && new FileInfo(path).Length <= 2 * 1024 * 1024 && Hash(path) == (string?)inputs[name])
                        DeleteOwnedFile(path);
                }
                void RemoveGenerated(string name, string expected)
                {
                    string path = Path.Combine(stage, name);
                    RequireUnlinked(path);
                    if (File.Exists(path) && new FileInfo(path).Length < 4096 && File.ReadAllText(path) == expected)
                        DeleteOwnedFile(path);
                }
                RemoveGenerated("NuGet.Config", NugetConfiguration);
                if (previous["sdk"]?.Type == JTokenType.String)
                    RemoveGenerated("global.json", SdkConfiguration((string)previous["sdk"]!));
            }
            // Enumerate actual entries, never treat manifest names as deletion paths.
            if (Directory.Exists(publish))
                RetirePublishedFiles(publish, publish, hashes);
            if (Directory.Exists(stage) && !Directory.EnumerateFileSystemEntries(stage).Any())
                Directory.Delete(stage);
        }

        private static void RetirePublishedFiles(string root, string directory, JObject hashes)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                RequireUnlinked(entry);
                if (Directory.Exists(entry))
                    RetirePublishedFiles(root, entry, hashes);
                else if (hashes[Relative(root, entry)] is JValue value && value.Type == JTokenType.String && Hash(entry) == (string?)value)
                    DeleteOwnedFile(entry);
            }
            if (!Directory.EnumerateFileSystemEntries(directory).Any())
                Directory.Delete(directory);
        }

        private static string Relative(string root, string path) => path.Substring(root.Length + 1).Replace('\\', '/');

        private static string Hash(string path)
        {
            using var stream = File.OpenRead(IoPath(path));
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        private static string IoPath(string path)
        {
            string full = Path.GetFullPath(path);
            // Unity Mono cannot open the SDK's long satellite-resource paths without this prefix.
            if (Path.DirectorySeparatorChar != '\\' || full.StartsWith(@"\\?\", StringComparison.Ordinal))
                return full;
            return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full.Substring(2) : @"\\?\" + full;
        }
    }
}

using System.Buffers.Binary;
using System.Text.Json;
using MCPForUnity.Editor.Services.ScriptQuality;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityMcp.ScriptDiagnostics;

namespace ScriptDiagnosticsHost.Tests;

public class InstallationTests
{
    [Test]
    public async Task GitPackageShapeInstallsAndInterruptedReplacementPreservesWorkingHost()
    {
        string source = Path.Combine(TestContext.CurrentContext.TestDirectory, "host-source");
        Assert.That(Directory.Exists(source), Is.True, source);
        var temp = Directory.CreateTempSubdirectory("unity-mcp-host-");
        try
        {
            await VerifyInstallation(source, temp.FullName);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static async Task VerifyInstallation(string source, string root)
    {
        string package = Path.Combine(root, "Packages/com.ykh09242.unity-mcp/Editor/ScriptDiagnosticsHost~");
        Directory.CreateDirectory(package);
        foreach (string name in AnalysisHostInstallation.SourceFiles)
            File.Copy(Path.Combine(source, name), Path.Combine(package, name));
        string cache = Path.Combine(root, "Library/MCPForUnity/ScriptDiagnosticsHost");
        using var owner = new AnalysisHostProcess();
        string readOnly = Path.Combine(package, "THIRD-PARTY-NOTICES.md");
        File.SetAttributes(readOnly, File.GetAttributes(readOnly) | FileAttributes.ReadOnly);
        try
        {
            await AnalysisHostInstallation.InstallAsync(package, cache, owner, CancellationToken.None);
            Assert.That(File.GetAttributes(readOnly).HasFlag(FileAttributes.ReadOnly), Is.True);
        }
        finally
        {
            File.SetAttributes(readOnly, FileAttributes.Normal);
        }
        string host = AnalysisHostInstallation.ResolveVerifiedHost(cache);
        Assert.That(File.Exists(host), Is.True);
        string stage = Path.GetDirectoryName(Path.GetDirectoryName(host)!)!;
        Assert.That(Directory.GetFileSystemEntries(stage), Is.EquivalentTo(new[] { Path.Combine(stage, "publish") }));
        byte[] pointer = File.ReadAllBytes(Path.Combine(cache, "current.json"));
        File.WriteAllText(Path.Combine(cache, "unowned.txt"), "preserve");
        using var canceled = new CancellationTokenSource();
        var replacement = AnalysisHostInstallation.InstallAsync(package, cache, owner, canceled.Token);
        Assert.That(owner.ActiveProcessId, Is.GreaterThan(0));
        canceled.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await replacement);
        Assert.That(File.ReadAllBytes(Path.Combine(cache, "current.json")), Is.EqualTo(pointer));
        Assert.That(File.ReadAllText(Path.Combine(cache, "unowned.txt")), Is.EqualTo("preserve"));
        Assert.That(AnalysisHostInstallation.ResolveVerifiedHost(cache), Is.EqualTo(host));
        // Ordinary execution uses the published runtime files without a restore/build.
        var result = await owner.RunAsync("dotnet", [host, "--capabilities"], Path.GetDirectoryName(host)!, null, true, CancellationToken.None);
        Assert.That(System.Text.Encoding.UTF8.GetString(result), Does.Contain("\"protocol\":1"));
        var capabilities = JsonSerializer.Deserialize<AnalysisResult>(result, WireProtocol.Json)!;
        await VerifyInstalledProviders(owner, host, package, capabilities);
        string installedSource = AnalysisHostInstallation.SourceSignature(package);
        Assert.That(AnalysisHostInstallation.ResolveVerifiedHost(cache, installedSource), Is.EqualTo(host));
        Assert.That(Directory.GetDirectories(cache), Has.Length.EqualTo(1));
        string keep = Path.Combine(stage, "keep.txt");
        File.WriteAllText(keep, "user");
        string customConfiguration = Path.Combine(stage, "global.json");
        File.WriteAllText(customConfiguration, "user configuration");
        foreach (string name in AnalysisHostInstallation.SourceFiles)
            File.Copy(Path.Combine(package, name), Path.Combine(stage, name));
        foreach (string folder in new[] { "bin", "obj" })
        {
            string generated = Path.Combine(Directory.CreateDirectory(Path.Combine(stage, folder)).FullName, "fixture");
            File.WriteAllText(generated, "owned");
            File.SetAttributes(generated, FileAttributes.ReadOnly);
        }
        File.SetAttributes(Path.Combine(stage, "Program.cs"), FileAttributes.ReadOnly);
        string aborted = Guid.NewGuid().ToString("N");
        string incomplete = Path.Combine(cache, aborted);
        using (var reader = owner.RetainInstallation())
        {
            await AnalysisHostInstallation.InstallAsync(package, cache, owner, CancellationToken.None);
            Assert.That(File.Exists(host), Is.True);
            Assert.That(Directory.GetFiles(cache, ".cleanup-*.json"), Has.Length.EqualTo(1));
            // A canceled publish and a successful successor can have the same predecessor.
            Directory.CreateDirectory(Path.Combine(incomplete, "publish"));
            File.WriteAllText(Path.Combine(incomplete, "current.json"), "");
            File.WriteAllText(Path.Combine(incomplete, "publish", "partial.dll"), "partial");
            JObject previous = JObject.Parse(System.Text.Encoding.UTF8.GetString(pointer));
            var plan = new JObject
            {
                ["schema"] = previous["schema"],
                ["directory"] = aborted,
                ["previous"] = previous,
            };
            File.WriteAllText(Path.Combine(cache, ".cleanup-" + aborted + ".json"), plan.ToString());
            Assert.That(AnalysisHostInstallation.TryResumeCleanup(cache, owner), Is.False);
            Assert.That(Directory.GetFiles(cache, ".cleanup-*.json"), Has.Length.EqualTo(2));
            Assert.That(File.Exists(host), Is.True);
            var lastUse = await owner.RunAsync("dotnet", [host, "--capabilities"], Path.GetDirectoryName(host)!, null, true, CancellationToken.None);
            Assert.That(lastUse, Is.Not.Empty);
            if (OperatingSystem.IsWindows())
            {
                using (var lockedInput = File.Open(Path.Combine(stage, "Program.cs"), FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    reader.Dispose();
                    Assert.That(AnalysisHostInstallation.TryResumeCleanup(cache, owner), Is.True);
                    Assert.That(File.Exists(Path.Combine(stage, "Program.cs")), Is.True);
                    Assert.That(File.Exists(Path.Combine(stage, AnalysisHostInstallation.SourceFiles[0])), Is.False);
                    Assert.That(Directory.GetFiles(cache, ".cleanup-*.json"), Has.Length.EqualTo(1));
                }
                using var locked = File.Open(host, FileMode.Open, FileAccess.Read, FileShare.Read);
                reader.Dispose();
                Assert.That(AnalysisHostInstallation.TryResumeCleanup(cache, owner), Is.True);
                Assert.That(File.Exists(host), Is.True);
                Assert.That(Directory.GetFiles(cache, ".cleanup-*.json"), Has.Length.EqualTo(1));
            }
        }
        Assert.That(AnalysisHostInstallation.TryResumeCleanup(cache, owner), Is.True);
        Assert.That(Directory.Exists(incomplete), Is.False);
        Assert.That(Directory.GetFiles(cache, ".cleanup-*.json"), Is.Empty);
        Assert.That(File.Exists(host), Is.False);
        Assert.That(File.ReadAllText(keep), Is.EqualTo("user"));
        Assert.That(Directory.EnumerateFileSystemEntries(stage), Is.EquivalentTo(new[] { keep, customConfiguration }));
        pointer = File.ReadAllBytes(Path.Combine(cache, "current.json"));
        Assert.That(File.Exists(AnalysisHostInstallation.ResolveVerifiedHost(cache)), Is.True);
        File.AppendAllText(Path.Combine(package, "Protocol.cs"), "\n// newer shipped host\n");
        string changedSource = AnalysisHostInstallation.SourceSignature(package);
        Assert.That(changedSource, Is.Not.EqualTo(installedSource));
        Assert.That(AnalysisHostInstallation.Inspect(cache, out string? reason, changedSource), Is.Null);
        Assert.That(reason, Is.EqualTo("analysis_host_update_required"));
        Assert.Throws<IOException>(() => AnalysisHostInstallation.ResolveVerifiedHost(cache, changedSource));
        Assert.That(File.ReadAllBytes(Path.Combine(cache, "current.json")), Is.EqualTo(pointer));
    }

    private static async Task VerifyInstalledProviders(AnalysisHostProcess owner, string host, string package, AnalysisResult capabilities)
    {
        // Capabilities are advertised without loading the private analyzers. Exercise the published files too.
        var request = AnalyzerSemanticsTests.Request(
            """
            class C {
                string Read(UnityEngine.Object item) => item?.name;
                string Plain(string item) => item == null ? null : item.ToString();
                int Invalid() => Missing;
            }
            """,
            "dotnet_diagnostic.UNT0008.severity = error\n"
        );
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(request, WireProtocol.Json);
        using var input = new MemoryStream();
        var prefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, payload.Length);
        input.Write(prefix);
        input.Write(payload);
        input.Position = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        byte[] output = await owner.RunAsync("dotnet", [host], Path.GetDirectoryName(host)!, input, true, timeout.Token);
        var result = JsonSerializer.Deserialize<AnalysisResult>(output, WireProtocol.Json)!;
        Assert.That(result.Complete, Is.True, string.Join(", ", result.AnalyzerErrors.Concat(result.CoverageGaps)));
        Assert.That(result.SourceToken, Is.EqualTo(request.SourceToken));
        var graph = JObject.Parse(File.ReadAllText(Path.Combine(package, "packages.lock.json")))["dependencies"]!["net10.0"]!;
        foreach (
            var (id, provider, severity, line) in new[]
            {
                ("UNT0008", "Microsoft.Unity.Analyzers", "error", 2),
                ("IDE0031", "Microsoft.CodeAnalysis.CSharp.CodeStyle", "info", 3),
                ("CS0103", "compiler", "error", 4),
            }
        )
        {
            var row = result.Diagnostics.Single(d => d.Id == id && !d.Suppressed);
            string packageId = provider == "compiler" ? "Microsoft.CodeAnalysis.CSharp" : provider;
            string version = graph[packageId]!["resolved"]!.Value<string>()!;
            Assert.That(row.Provider, Is.EqualTo(provider));
            Assert.That(row.ProviderVersion, Is.EqualTo(version));
            Assert.That(result.Providers[provider], Is.EqualTo(version));
            if (provider != "compiler")
                Assert.That(capabilities.Providers[provider], Is.EqualTo(version));
            Assert.That(row.Severity, Is.EqualTo(severity));
            Assert.That(row.Path, Is.EqualTo("Assets/Changed.cs"));
            Assert.That(row.Line, Is.EqualTo(line));
            Assert.That(row.Column, Is.GreaterThan(0));
        }
    }
}

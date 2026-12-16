using System.Diagnostics;
using MCPForUnity.Editor.Services.ScriptQuality;
using NUnit.Framework;
using UnityMcp.ScriptDiagnostics;

namespace ScriptDiagnosticsHost.Tests;

public class ProcessOwnershipTests
{
    [Test]
    public async Task CancellationReapsTheActualChildBeforeCapacityReturns()
    {
        using var owner = new AnalysisHostProcess();
        using var cancellation = new CancellationTokenSource();
        // The real host waits on stdin and does not cooperate with the parent's token.
        var run = owner.RunAsync(
            "dotnet",
            [typeof(AnalysisRequest).Assembly.Location],
            AppContext.BaseDirectory,
            new BlockingInput(),
            framed: true,
            cancellation.Token,
            jobId: "running"
        );
        for (int i = 0; i < 100 && owner.ActiveProcessId == 0; i++)
            await Task.Delay(20);
        int pid = owner.ActiveProcessId;
        Assert.That(pid, Is.GreaterThan(0));
        Assert.That(owner.HasActiveChild("running"), Is.True);
        Assert.That(owner.HasActiveChild("waiting"), Is.False);
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await run);
        Assert.That(owner.ActiveProcessId, Is.Zero);
        Assert.That(owner.HasActiveChild("running"), Is.False);
        Assert.That(owner.Occupied, Is.Zero);
        Assert.That(Exited(pid), Is.True);
    }

    [Test]
    public async Task LateExitReleasesTheSlotOnce()
    {
        using var owner = new AnalysisHostProcess { ReapOverride = _ => false };
        using var cancellation = new CancellationTokenSource();
        var run = owner.RunAsync(
            "dotnet",
            [typeof(AnalysisRequest).Assembly.Location],
            AppContext.BaseDirectory,
            new BlockingInput(),
            true,
            cancellation.Token,
            jobId: "late"
        );
        int pid = owner.ActiveProcessId;
        Assert.That(pid, Is.GreaterThan(0));
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await run);
        Assert.That(owner.Occupied, Is.EqualTo(1));
        Assert.That(owner.HasActiveChild("late"), Is.True);
        using (Process child = Process.GetProcessById(pid))
            child.Kill();
        for (int i = 0; i < 100 && owner.Occupied != 0; i++)
            await Task.Delay(50);
        Assert.That(owner.Occupied, Is.Zero);
        Assert.That(owner.ActiveProcessId, Is.Zero);
        owner.ReapOverride = null;
        await owner.RunAsync("dotnet", ["--version"], AppContext.BaseDirectory, null, false, CancellationToken.None);
        Assert.That(owner.Occupied, Is.Zero);
    }

    [Test]
    public async Task ShutdownCancelsQueuedJobsAndReapsOwnedHost()
    {
        using var owner = new AnalysisHostProcess();
        var jobs = Enumerable
            .Range(0, 3)
            .Select(_ =>
                owner.RunAsync(
                    "dotnet",
                    [typeof(AnalysisRequest).Assembly.Location],
                    AppContext.BaseDirectory,
                    new BlockingInput(),
                    true,
                    CancellationToken.None
                )
            )
            .ToArray();
        for (int i = 0; i < 100 && owner.ActiveProcessId == 0; i++)
            await Task.Delay(20);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await owner.RunAsync("dotnet", [], AppContext.BaseDirectory, null, false, CancellationToken.None)
        );
        int pid = owner.ActiveProcessId;
        Assert.That(owner.Stop(), Is.True);
        foreach (var job in jobs)
            await Assert.CatchAsync<OperationCanceledException>(async () => await job);
        Assert.That(Exited(pid), Is.True);
        Assert.That(owner.Occupied, Is.Zero);
    }

    [Test]
    public async Task MissingRuntimeDoesNotOccupyCapacity()
    {
        using var owner = new AnalysisHostProcess();
        await Assert.CatchAsync(async () =>
            await owner.RunAsync("missing-unity-analysis-dotnet", [], AppContext.BaseDirectory, null, true, CancellationToken.None)
        );
        Assert.That(owner.Occupied, Is.Zero);
    }

    [NonParallelizable]
    [TestCase(false)]
    [TestCase(true)]
    public async Task UnusableTempDirectoryRefusesLaunchAndReleasesCapacity(bool useFile)
    {
        string key = OperatingSystem.IsWindows() ? "TMP" : "TMPDIR";
        string? previous = Environment.GetEnvironmentVariable(key);
        string invalid = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var owner = new AnalysisHostProcess();
        try
        {
            if (useFile)
                File.WriteAllText(invalid, "owned sentinel");
            Environment.SetEnvironmentVariable(key, invalid);
            // Starting this sentinel executable would fail for a different reason.
            var error = await Assert.ThrowsAsync<IOException>(async () =>
                await owner.RunAsync("missing-unity-analysis-dotnet", [], AppContext.BaseDirectory, null, false, CancellationToken.None)
            );
            Assert.That(error!.Message, Is.EqualTo("analysis_temp_unwritable"));
            Assert.That(owner.ActiveProcessId, Is.Zero);
            Assert.That(owner.Occupied, Is.Zero);
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, previous);
            if (useFile)
                File.Delete(invalid);
        }
    }

    private static bool Exited(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    [Test]
    public async Task HostRefusalKeepsBoundedStderrAndReapsBeforeReturning()
    {
        using var owner = new AnalysisHostProcess();
        var error = await Assert.CatchAsync<IOException>(async () =>
            await owner.RunAsync(
                "dotnet",
                [typeof(AnalysisRequest).Assembly.Location, "--invalid"],
                AppContext.BaseDirectory,
                null,
                true,
                CancellationToken.None
            )
        );
        Assert.That(error?.Message, Does.Contain("unsupported_arguments"));
        Assert.That(owner.ActiveProcessId, Is.Zero);
        Assert.That(owner.Occupied, Is.Zero);
    }

    private sealed class BlockingInput : MemoryStream
    {
        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken) =>
            Task.Delay(Timeout.Infinite, cancellationToken);
    }
}

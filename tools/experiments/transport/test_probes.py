#!/usr/bin/env -S uv run --script
# /// script
# requires-python = ">=3.14"
# dependencies = ["pydantic==2.13.5", "pytest>=9.1.1"]
# ///
# How to run: Server/.venv/Scripts/python.exe -m pytest tools/experiments/transport/test_probes.py -q
"""Owned process cleanup regression; MCP and IPC scenarios live in RunProbes."""

from __future__ import annotations

import shutil
import subprocess
import sys
from pathlib import Path
from typing import Final

import pytest

ROOT: Final = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT))
from tools.experiments.transport.mcp_bench import HERE, Pipe, csharp_command, stop_child  # noqa: E402


def test_csharp_probe_selection_keeps_historical_default(tmp_path: Path) -> None:
    assert csharp_command(tmp_path) == csharp_command(tmp_path, "dotnet")
    for profile in ("dotnet", "current"):
        command = csharp_command(tmp_path, profile)
        assert Path(command[0]) == HERE / profile / "bin/Release/net10.0/TransportProbe.exe"
        assert command[1:] == ["mcp", str(tmp_path)]
        assert (HERE / profile / "packages.lock.json").is_file()
    with pytest.raises(ValueError, match="Unknown transport probe profile"):
        _ = csharp_command(tmp_path, "../dotnet")


def parse_owned_pid(stdout: Pipe) -> int:
    """Parse the subprocess pipe boundary through its byte-stream contract."""
    return int(stdout.readline())


def test_owned_process_cleanup_when_child_waits() -> None:
    # Given: the actual owned Windows interpreter, with no redirector descendant.
    command = [
        str(Path(sys.base_prefix) / "python.exe"),
        "-c",
        "import os,time; print(os.getpid(),flush=True); time.sleep(60)",
    ]
    with subprocess.Popen(command, stdout=subprocess.PIPE) as process:
        assert process.stdout is not None
        actual_pid = parse_owned_pid(process.stdout)
        assert actual_pid == process.pid
        try:
            # When: cleanup terminates the owned process through its held handle.
            stop_child(process)
            _ = process.wait(timeout=5)
            # Then: the actual server process has exited within the bound.
            script = f"if (Get-Process -Id {actual_pid} -ErrorAction SilentlyContinue) {{ exit 1 }} else {{ exit 0 }}"
            result = subprocess.run(
                ["pwsh", "-NoProfile", "-Command", script],
                check=False,
                capture_output=True,
                timeout=5,
            )
            assert result.returncode == 0
        finally:
            stop_child(process)


def test_control_disconnect_includes_data_cancellation(tmp_path: Path) -> None:
    """Run the BCL-only stream probe without the optional MCP benchmark dependencies."""
    dotnet = shutil.which("dotnet")
    if not dotnet:
        pytest.skip("Requires a .NET 10 or newer SDK")
    sdk = subprocess.run([dotnet, "--version"], capture_output=True, text=True, check=False)
    major = sdk.stdout.strip().partition(".")[0]
    if sdk.returncode or not major.isdecimal() or int(major) < 10:
        pytest.skip("Requires a .NET 10 or newer SDK")
    project = tmp_path / "Probe.csproj"
    _ = project.write_text(
        f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net{major}.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <NuGetAudit>false</NuGetAudit>
  </PropertyGroup>
</Project>""",
        encoding="utf-8",
    )
    for name in ("RawBench.cs", "Streams.cs", "SessionBinding.cs"):
        _ = shutil.copyfile(Path(__file__).with_name("dotnet") / name, tmp_path / name)
    _ = (tmp_path / "Program.cs").write_text(
        """
using var session = new CancellationTokenSource();
var eof = new TaskCompletionSource();
var pending = new TaskCompletionSource();
await using var control = new Control(() => { session.Cancel(); eof.SetResult(); });
try
{
    await RawBench.Disconnect(control, eof.Task, pending.Task, session.Token, TimeSpan.FromMilliseconds(100));
    throw new Exception("The data read never settled");
}
catch (TimeoutException) when (session.IsCancellationRequested && eof.Task.IsCompletedSuccessfully && !pending.Task.IsCompleted) { }
finally { pending.TrySetCanceled(); }
sealed class Control(Action close) : MemoryStream
{
    private bool closed;
    public override ValueTask DisposeAsync()
    {
        if (!closed) close();
        closed = true;
        return base.DisposeAsync();
    }
}
""",
        encoding="utf-8",
    )
    _ = subprocess.run([dotnet, "run", "--project", str(project)], timeout=90, check=True)

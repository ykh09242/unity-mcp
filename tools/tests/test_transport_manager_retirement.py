"""Compile the complete manager and locator against controlled external services."""

import json
import os
import re
import shutil
import subprocess
from collections import Counter
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[2]


def test_editor_transport_starts_have_a_reviewed_owner():
    """Classify new dispatch sites before they can bypass recovery or cancellation."""
    editor = ROOT / "MCPForUnity/Editor"
    calls = re.compile(r"\.\s*(StartLocalHttpServer|StartAsync)\s*\(")
    sites = Counter(
        (path.relative_to(editor).as_posix(), name)
        for path in editor.rglob("*.cs")
        for name in calls.findall(path.read_text(encoding="utf-8-sig"))
    )
    assert sites == {
        # The bridge selects the transport, then the manager coalesces in-flight starts.
        ("Services/BridgeControlService.cs", "StartAsync"): 1,
        ("Services/Transport/TransportManager.cs", "StartAsync"): 1,
        # Reload handlers restore existing intent independently for HTTP and stdio.
        ("Services/HttpBridgeReloadHandler.cs", "StartAsync"): 1,
        ("Services/StdioBridgeReloadHandler.cs", "StartAsync"): 1,
        # Local and remote startup, plus the explicit connection button.
        ("Services/HttpAutoStartHandler.cs", "StartAsync"): 2,
        ("Windows/Components/Connection/McpConnectionSection.cs", "StartAsync"): 1,
        ("Services/HttpAutoStartHandler.cs", "StartLocalHttpServer"): 1,
        ("Windows/Components/Connection/McpConnectionSection.cs", "StartLocalHttpServer"): 1,
    }


@pytest.fixture(scope="module")
def manager_harness(tmp_path_factory):
    tmp_path = tmp_path_factory.mktemp("manager-harness")
    dotnet = shutil.which("dotnet")
    if not dotnet:
        pytest.skip("Existing .NET SDK required for the manager ownership regression")
    version, directory = (
        subprocess.check_output([dotnet, "--list-sdks"], text=True).splitlines()[-1].split(" ", 1)
    )
    sdk = Path(directory.strip("[]")) / version
    runtime = max(
        (sdk.parent.parent / "shared/Microsoft.NETCore.App").iterdir(),
        key=lambda path: tuple(map(int, path.name.split("."))),
    )
    pack = max(
        (sdk.parent.parent / "packs/Microsoft.NETCore.App.Ref").iterdir(),
        key=lambda path: tuple(map(int, path.name.split("."))),
    )
    references = pack / "ref" / f"net{pack.name.split('.')[0]}.0"
    # Exercise the production reconnect loop with a synthetic clock and connection
    # boundary. Ordinary lifecycle operations use the real manager and bridge.
    websocket = (
        ROOT / "MCPForUnity/Editor/Services/Transport/Transports/WebSocketTransportClient.cs"
    ).read_text(encoding="utf-8")
    schedule = websocket[
        websocket.index(
            "        private static readonly TimeSpan[] ReconnectSchedule"
        ) : websocket.index("        private static readonly TimeSpan DefaultKeepAliveInterval")
    ]
    worker = websocket[
        websocket.index("        private async Task AttemptReconnectAsync") : websocket.index(
            "        private static Uri BuildWebSocketUri"
        )
    ]
    worker = worker.replace("System.Diagnostics.Stopwatch.StartNew()", "this")
    recovery = tmp_path / "HttpRecoveryHarness.cs"
    harness = (ROOT / "tools/tests/fixtures/transport_disposal/HttpRecoveryHarness.cs").read_text(
        encoding="utf-8"
    )
    recovery.write_text(
        harness.replace("// RECONNECT_MEMBERS", schedule + worker.replace("Task.Delay(", "Delay(")),
        encoding="utf-8",
    )
    source_paths = [
        ROOT / "MCPForUnity/Editor/Services/Transport/TransportManager.cs",
        ROOT / "MCPForUnity/Editor/Services/Transport/TransportState.cs",
        ROOT / "MCPForUnity/Editor/Services/Transport/IMcpTransportClient.cs",
        ROOT / "MCPForUnity/Editor/Services/MCPServiceLocator.cs",
        ROOT / "MCPForUnity/Editor/Services/BridgeControlService.cs",
        ROOT / "MCPForUnity/Editor/Services/IBridgeControlService.cs",
        ROOT / "MCPForUnity/Editor/Services/HttpBridgeReloadHandler.cs",
        ROOT / "MCPForUnity/Editor/Services/HttpAutoStartHandler.cs",
        ROOT / "MCPForUnity/Editor/Services/IServerManagementService.cs",
        recovery,
        ROOT / "tools/tests/fixtures/transport_disposal/ManagerRetirementHarness.cs",
        ROOT / "tools/tests/fixtures/transport_disposal/ConnectionLifecycleHarness.cs",
    ]
    output = tmp_path / "Harness.dll"
    response = tmp_path / "compile.rsp"
    response.write_text(
        "\n".join(
            [
                "/nologo",
                "/nostdlib+",
                "/target:exe",
                "/langversion:latest",
                f'/out:"{output}"',
                *(f'/reference:"{path}"' for path in references.glob("*.dll")),
                *(f'"{path}"' for path in source_paths),
            ]
        ),
        encoding="utf-8",
    )
    compiled = subprocess.run(
        [dotnet, str(sdk / "Roslyn/bincore/csc.dll"), "/noconfig", f"@{response}"],
        check=False,
        capture_output=True,
        text=True,
        timeout=60,
    )
    assert compiled.returncode == 0, compiled.stdout + compiled.stderr
    output.with_suffix(".runtimeconfig.json").write_text(
        json.dumps(
            {
                "runtimeOptions": {
                    "tfm": f"net{runtime.name.split('.')[0]}.0",
                    "framework": {"name": "Microsoft.NETCore.App", "version": runtime.name},
                }
            }
        ),
        encoding="utf-8",
    )
    return [dotnet, str(output)]


@pytest.mark.parametrize(
    "scenario",
    [
        "retirement",
        "replacement",
        "verification",
        "verification-compatibility",
        "resume",
        "resume-owner",
        "resume-current-fault",
        "startup-off",
        "startup-project",
        "startup-project-unavailable",
        "startup-project-late",
        "startup-project-stop",
        "startup-project-remote",
        "startup-project-lan",
        "startup-project-preferences",
        "startup-project-stdio",
        "startup-project-moved",
        "startup-project-other",
        "startup-project-no-identity",
        "startup-project-changed",
        "startup-project-disabled",
        "startup-project-reload",
        "startup-project-batch",
        "startup-project-batch-opt-in",
        "startup-compatible",
        "startup-not-ready",
        "startup-lost-launch-race",
        "startup-stop",
        "startup-expired",
        "startup-occupied-timeout",
        "startup-public-stop",
        "startup-existing-owner",
        "startup-late-owner",
        "resume-existing-owner",
        "reconnect-exhausted",
        "reconnect-late-success",
        "reconnect-cancelled",
    ],
)
def test_manager_and_locator_retire_previous_owners(manager_harness, scenario):
    result = subprocess.run(
        [*manager_harness, scenario],
        env={
            **os.environ,
            "UNITY_MCP_ALLOW_BATCH": "1" if scenario == "startup-project-batch-opt-in" else "",
        },
        check=False,
        capture_output=True,
        text=True,
        timeout=20,
    )
    assert result.returncode == 0, result.stdout + result.stderr
    assert f"PASS manager and locator {scenario}" in result.stdout


def test_unknown_manager_scenario_exits_with_diagnostic(manager_harness):
    result = subprocess.run(
        [*manager_harness, "unknown-scenario"],
        check=False,
        capture_output=True,
        text=True,
        timeout=20,
    )

    assert result.returncode == 1, result.stdout + result.stderr
    assert "System.ArgumentException" in result.stderr
    assert "unknown-scenario" in result.stderr
    assert "at ConnectionLifecycleHarness.RunAsync" in result.stderr
    assert "PASS" not in result.stdout

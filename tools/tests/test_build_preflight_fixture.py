"""Keep standalone source lists in sync with the transport reader used by build inputs."""

import re
from pathlib import Path

FIXTURES = Path(__file__).resolve().parent / "fixtures"


def test_standalone_parameter_and_checkpoint_readers_include_transport_sources():
    readers = {}
    for extension in ("*.ps1", "*.py", "*.csproj", "*.sh"):
        for path in FIXTURES.rglob(extension):
            source = path.read_text(encoding="utf-8-sig")
            if re.search(r"\b(?:ToolParams|BuildQueueCheckpoint|ManageBuild)\.cs\b", source):
                readers[path.relative_to(FIXTURES).as_posix()] = source

    # The stdio fixture supplies its own resume journal because it exercises admission.
    parameter_only = {
        "build_preflight/RunBuildPreflight.ps1",
        "deployment_consent/RunRegression.ps1",
        "tool_scalars/RunToolScalarRegression.ps1",
    }
    assert readers.keys() == parameter_only | {"stdio_command_parsing/run.py"}
    for name, source in readers.items():
        assert "Services/Transport/TransportJson.cs" in source, name
        assert "Models/Command.cs" in source, name
        if name in parameter_only:
            assert "TransportJsonBoundary.cs" in source, name
    assert "ResolveParameterAlias" in readers["build_preflight/RunBuildPreflight.ps1"]

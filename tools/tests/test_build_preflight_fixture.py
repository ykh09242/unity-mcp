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

    # Command.cs needs a resume ticket. ExecuteCode and stdio provide it in their own harnesses.
    journal_sources = {
        "build_preflight/RunBuildPreflight.ps1": "TransportJsonBoundary.cs",
        "deployment_consent/RunRegression.ps1": "TransportJsonBoundary.cs",
        "execute_code/RunExecuteCodeRegression.ps1": "ExecuteCodeRegressionHarness.cs",
        "stdio_command_parsing/run.py": "Boundary.cs",
        "tool_scalars/RunToolScalarRegression.ps1": "TransportJsonBoundary.cs",
    }
    assert readers.keys() == journal_sources.keys()
    for name, source in readers.items():
        assert "Services/Transport/TransportJson.cs" in source, name
        assert "Models/Command.cs" in source, name
        assert re.search(rf"\b{re.escape(journal_sources[name])}\b", source), name
    assert "ResolveParameterAlias" in readers["build_preflight/RunBuildPreflight.ps1"]

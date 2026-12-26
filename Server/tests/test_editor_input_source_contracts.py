"""Keep default date parsing out of string-valued Editor tool inputs and state."""

import re
from collections import Counter
from pathlib import Path

EDITOR = Path(__file__).resolve().parents[2] / "MCPForUnity/Editor"
DEFAULT_PARSE = re.compile(r"\bJ(?:Array|Object|Token)\s*\.\s*Parse\s*\(")


def test_new_default_date_readers_require_classification():
    # Count calls, not files, so another .Parse in one of these readers needs review too.
    # String-valued callers should use TransportJson or set DateParseHandling.None.
    exceptions = {
        # Installed package metadata and a check of the Codex transport kind/helper.
        "Helpers/AssetPathUtility.cs": 1,
        "Helpers/CodexHttpAuth.cs": 1,
        # Shader numbers, colors, vectors and validated asset references.
        "Helpers/MaterialOps.cs": 3,
        "Tools/ManageMaterial.cs": 1,
        "Tools/Blender/BlenderBridgeTool.cs": 1,  # Three numeric position components.
        "Tools/ManageBuild.cs": 4,  # Build option names and .unity paths.
        "Tools/ReadConsole.cs": 1,  # Closed vocabulary of field names.
        # Generated manifests, identities, schemas and cursor fingerprints.
        "Tools/Addressables/AddressablePrefabRecovery.cs": 1,
        "Tools/Addressables/AddressablesLayout.cs": 1,
        "Tools/Addressables/AddressablesSnapshots.cs": 1,
        "Tools/ProjectAuditor/ProjectAuditorApi.cs": 1,
        "Tools/ReferenceGraphJournal.cs": 1,
        "Tools/UnityReflect.cs": 1,
        "Tools/Recording/ManageRecording.cs": 1,  # Terminal job summaries, no user names.
        "Services/PlayScenarios/PlayScenarioBuildJournal.cs": 1,  # Build ID, paths and proofs.
    }
    roots = (
        "Helpers",
        "Tools",
        "Services/Blender",
        "Services/PlayScenarios",
        "Windows/PlayScenarios",
    )
    paths = [path for root in roots for path in (EDITOR / root).rglob("*.cs")]
    paths.append(EDITOR / "Services/ScriptQuality/VerificationProfileStore.cs")
    calls = Counter(
        {
            path.relative_to(EDITOR).as_posix(): len(
                DEFAULT_PARSE.findall(path.read_text(encoding="utf-8-sig"))
            )
            for path in paths
        }
    )
    unexpected = calls - Counter(exceptions)
    assert not unexpected, f"Classify new default date readers before accepting them: {unexpected}"

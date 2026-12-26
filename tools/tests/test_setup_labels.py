"""Editor directions must match the same UXML labels the current window displays."""

from pathlib import Path
from xml.etree import ElementTree


ROOT = Path(__file__).resolve().parents[2]
EDITOR = ROOT / "MCPForUnity/Editor"
SETUP_GUIDES = (
    "MCPForUnity/README.md",
    "docs/development/README-DEV-zh.md",
    "website/docs/contributing/dev-setup.md",
    "website/docs/getting-started/install.md",
    "website/docs/guides/troubleshooting.md",
)
SCENARIO_GUIDES = (
    "docs/play-scenarios.md",
    "docs/verification-report-navigation.md",
    "tools/fixtures/play_scenario_lifecycle/README.md",
)


def label(template, name):
    root = ElementTree.parse(EDITOR / "Windows" / template)
    return root.find(f".//*[@name='{name}']").attrib["text"]


def test_editor_directions_use_current_window_and_toggle_names():
    window = "MCPForUnityEditorWindow.uxml"
    product = label(window, "title")
    generation = label(window, "assetgen-tab")
    constants = (EDITOR / "Constants/ProductInfo.cs").read_text(encoding="utf-8")
    assert f'ProductName = "{product}"' in constants
    assert f'GenerationTab = "{generation}"' in constants
    endpoint = (EDITOR / "Helpers/HttpEndpointUtility.cs").read_text(encoding="utf-8")
    for name in ("allow-lan-http-bind-toggle", "allow-insecure-remote-http-toggle"):
        expected = label("Components/Advanced/McpAdvancedSection.uxml", name)
        assert expected in endpoint
    tools = ROOT / "Server/src/services/tools"
    assert f"Window > {product} > Toggle MCP Window, then {generation} > Blender Bridge" in (
        tools / "blender_bridge.py"
    ).read_text(encoding="utf-8")
    assert f"{generation} tab" in (tools / "generate_audio.py").read_text(encoding="utf-8")
    for path in EDITOR.rglob("*.cs"):
        if "ScriptDiagnosticsHost~" in path.parts:
            continue
        source = path.read_text(encoding="utf-8")
        assert "Window/MCP for Unity" not in source, path
        assert "Window > MCP for Unity" not in source, path
        assert "Generative tab" not in source, path


def test_current_setup_guides_use_editor_labels():
    for relative in SETUP_GUIDES:
        text = _read_guide(relative)
        assert "Server Source Override" not in text, relative
        assert "**Dev Mode" not in text, relative
    for relative in SCENARIO_GUIDES:
        text = _read_guide(relative)
        assert "Window > MCP for Unity" not in text, relative
        assert "Window -> MCP for Unity" not in text, relative


def _read_guide(relative):
    return (ROOT / relative).read_text(encoding="utf-8")

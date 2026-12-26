"""Check public labels and limits against the current command boundaries."""

import inspect
import json
import math
from pathlib import Path
import re
from types import SimpleNamespace
from xml.etree import ElementTree

import click
from click.testing import CliRunner
from pydantic.fields import FieldInfo
import pytest

from cli.commands import asset
from cli.commands.play_scenario import play_scenario
from cli.commands.scenario_recording import register_recording_commands
from cli.utils.play_scenario_report_json import REPORT_LIMIT, QueryComparisonError, read_report
from models.play_scenario_limits import MAX_REPEATS, MAX_SCENARIO_STEPS
from services.tools.blender_bridge import blender_bridge
from services.tools.manage_ui import manage_ui
from services.tools.rendering_limits import MAX_FRAME_PIXELS
from transport.plugin_hub import PluginHub
from transport.response_delivery import MAX_MCP_RESPONSE_BYTES


ROOT = Path(__file__).resolve().parents[2]
SCENARIO_GUIDE = "docs/play-scenarios.md"
SCENARIO_RUNTIME = "MCPForUnity/Runtime/PlayScenarios"
ADVANCED = "MCPForUnity/Editor/Windows/Components/Advanced/McpAdvancedSection"
MIB = 1024 * 1024


def source(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8")


def number_constant(path: str, name: str) -> int:
    declaration = re.search(rf"\b{name}\s*=\s*([0-9*\s]+);", source(path))
    assert declaration is not None, f"Unknown constant expression for {name} in {path}"
    return math.prod(int(part) for part in declaration[1].split("*"))


def cli_option(command: click.Command, name: str) -> click.Option:
    return next(
        option
        for option in command.params
        if isinstance(option, click.Option) and option.name == name
    )


def test_scenario_guide_matches_report_reader_and_cli():
    guide = source(SCENARIO_GUIDE)
    details = cli_option(play_scenario.commands["compare-queries"], "step_details_limit")
    cleanup = cli_option(play_scenario.commands["suite-run"], "cleanup_wait_seconds")
    assert f"from {details.type.min:,} to {details.type.max:,}." in guide
    assert f"no larger than {REPORT_LIMIT // MIB} MiB" in guide
    assert f"wait defaults to {cleanup.default:,} seconds" in guide


def test_scenario_resource_and_scene_limits_match_native_constants():
    guide = source(SCENARIO_GUIDE)
    repeats = number_constant(f"{SCENARIO_RUNTIME}/PlayScenarioDefinition.cs", "MaximumRepeats")
    scenes = number_constant(f"{SCENARIO_RUNTIME}/PlayScenarioSceneScope.cs", "SceneLimit")
    png = number_constant(f"{SCENARIO_RUNTIME}/PlayScenarioStepObservations.cs", "MaximumPngBytes")
    assert repeats == MAX_REPEATS
    assert f"{repeats}\niteration checks per normal run" in guide
    assert f"at most {scenes} SceneManager entries" in guide
    assert f"{png // MIB} MiB file-size ceiling" in guide


def test_query_report_reader_accepts_above_old_ceiling_and_enforces_current_one(tmp_path):
    report = tmp_path / "report.json"
    report.write_bytes(b"{}".ljust(3 * MIB, b" "))
    assert read_report(report, "baseline") == {}
    report.write_bytes(b"{}".ljust(REPORT_LIMIT + 1, b" "))
    with pytest.raises(QueryComparisonError, match=f"within {REPORT_LIMIT // MIB} MiB"):
        read_report(report, "baseline")


def test_recording_defaults_remain_distinct_from_supported_limits():
    recording = click.Group()
    register_recording_commands(recording)
    events = cli_option(recording.commands["start"], "max_events")
    duration = cli_option(recording.commands["start"], "duration_seconds")
    definition = f"{SCENARIO_RUNTIME}/PlayScenarioDefinition.cs"
    setup = number_constant(definition, "MaximumAuxiliarySteps")
    size = number_constant(definition, "MaximumDefinitionBytes")

    guide = source(SCENARIO_GUIDE)
    assert f"snapshots 1-{setup} named unique initial scenes" in guide
    assert (
        f"defaults to {events.default} observed events and accepts up to {events.type.max}" in guide
    )
    assert f"up to {MAX_SCENARIO_STEPS} main steps" in guide
    assert f"authoring data is limited to {size // MIB} MiB" in guide
    workflows = source("docs/play-scenario-workflows.md")
    assert f"`max_events` is 1-{events.type.max} (default {events.default})" in workflows
    assert f"duration 1-{duration.type.max} seconds (default {duration.default})" in workflows


def test_scene_edit_and_suite_definition_limits():
    scene_edits = "MCPForUnity/Editor/Tools/ManageSceneEdits.cs"
    count = number_constant(scene_edits, "MaxEdits")
    serialized_limit = re.search(r"Formatting\.None\)\.Length > ([0-9* ]+)", source(scene_edits))
    assert serialized_limit is not None
    size = math.prod(int(part) for part in serialized_limit[1].split("*"))
    assert f"1-{count:,} edits and at most {size:,} serialized JSON characters" in source(
        "docs/play-scenario-workflows.md"
    )
    suite_store = "MCPForUnity/Editor/Services/PlayScenarios/PlayScenarioSuiteStore.cs"
    suites = number_constant(suite_store, "MaximumDefinitions")
    limit = number_constant(suite_store, "DefinitionLimit")
    assert f"{suites} suites at {limit // 1024} KiB each" in source(
        "docs/development/resource-limits.md"
    )


def test_remote_result_limits_are_documented_at_the_correct_boundaries():
    plugin = PluginHub.MAX_RAW_MESSAGE_BYTES // MIB
    response = MAX_MCP_RESPONSE_BYTES // MIB
    architecture = source("website/docs/architecture/remote-auth.md")
    guide = source("website/docs/guides/remote-server-auth.md")
    assert f"Plugin JSON messages are limited to {plugin} MiB" in architecture
    assert f"HTTP/SSE MCP response has a separate {response} MiB ceiling" in architecture
    assert f"assembled plugin results have a {plugin} MiB ceiling" in guide
    assert f"HTTP/SSE MCP responses have a separate {response} MiB ceiling" in guide


def test_tool_schemas_describe_render_limits_and_action_specific_defaults():
    source_path = "MCPForUnity/Editor/Tools/Blender/BlenderBridgeTool.cs"
    defaults = re.findall(r'GetInt\("max_size", ([0-9]+)\)', source(source_path))
    assert len(defaults) == 2
    screenshot, compare_screenshot = defaults
    blender_size = inspect.signature(blender_bridge).parameters["max_size"].annotation
    assert (
        f"screenshot uses {screenshot} and compare_screenshot uses {compare_screenshot}"
        in FieldInfo.from_annotation(blender_size).description
    )
    render_width = inspect.signature(manage_ui).parameters["width"].annotation
    assert (
        f"at most {MAX_FRAME_PIXELS:,} pixels"
        in FieldInfo.from_annotation(render_width).description
    )


def test_label_cli_help_and_admission_share_the_native_target_limit(monkeypatch):
    maximum = number_constant("MCPForUnity/Editor/Tools/AssetLabels.cs", "MaxTargets")
    commands = CliRunner()
    for verb in ("get", "set", "add", "remove"):
        help_text = commands.invoke(asset.asset, ["labels", verb, "--help"])
        assert help_text.exit_code == 0, help_text.output
        assert f"1-{maximum} rows" in help_text.output
        assert f"{asset._LABELS_JSON_BYTES // 1024} KiB" in " ".join(help_text.output.split())

    sends = []

    def record(command, params, _config):
        sends.append((command, params))
        return {"success": True}

    monkeypatch.setattr(asset, "get_config", lambda: SimpleNamespace(format="json"))
    monkeypatch.setattr(asset, "run_command", record)
    rows = [{"path": f"Assets/{index}.txt"} for index in range(maximum + 1)]
    admitted = commands.invoke(
        asset.asset, ["labels", "get", "--targets-json", json.dumps(rows[:-1])]
    )
    refused = commands.invoke(asset.asset, ["labels", "get", "--targets-json", json.dumps(rows)])
    assert admitted.exit_code == 0, admitted.output
    assert refused.exit_code == 2 and f"1-{maximum} closed target rows" in refused.output
    assert sends == [("manage_asset", {"action": "get_labels", "labelTargets": rows[:-1]})]


def test_log_toggle_and_refresh_mention_the_writer_path():
    path_parts = re.search(
        r'Path\.Combine\(Application\.dataPath, "\.\.", (.+)\)',
        source("MCPForUnity/Editor/Helpers/McpLogRecord.cs"),
    )
    assert path_parts is not None
    filename = re.search(
        r'new OwnedFile\(root, "([^"]+)", maxBytes\)',
        source("MCPForUnity/Editor/Helpers/BufferedLogWriter.cs"),
    )
    assert filename is not None
    path = "/".join([*re.findall(r'"([^"]+)"', path_parts[1]), filename[1]])
    document = ElementTree.fromstring(source(f"{ADVANCED}.uxml"))
    toggle = document.find(".//*[@name='log-record-toggle']")
    assert toggle is not None and path in toggle.get("text", "")
    section = source(f"{ADVANCED}.cs")
    assert f"to {path}." in section
    assert section.count("logRecordToggle.tooltip =") == 1
    assert "label.tooltip = tooltip;" in section


def test_documented_script_preview_limit_matches_native_preparation():
    native = number_constant("MCPForUnity/Editor/Tools/ManageScript.cs", "MaxPreviewTextBytes")
    assert f"combined preview {native // MIB} MiB" in source("docs/development/resource-limits.md")
    for prefix in ("", ".claude/skills/"):
        guide = source(f"{prefix}unity-mcp-skill/references/scripts.md")
        assert f"UTF-8 content is bounded to {native // MIB} MiB" in guide

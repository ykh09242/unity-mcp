"""Follow CLI catalog declarations through their supported read surfaces."""

import hashlib
import json
import shlex

from click.testing import CliRunner
from fastmcp import Client, Context, FastMCP
from fastmcp.resources.template import expand_uri_template
from fastmcp.skills import SkillsClientExtension
import pytest

from cli.main import cli
from services.resource_inventory import register_catalog_observation
from transport.skills_extension import install_skills
from transport.unity_instance_middleware import UnityInstanceMiddleware

from .test_http_command_outcome import command_hub  # pylint: disable=unused-import


@pytest.mark.asyncio
async def test_cli_can_read_an_installed_skill_file_offline(tmp_path, monkeypatch) -> None:
    app = FastMCP("packaged skills comparison")
    assert install_skills(app) is not None
    async with Client(app, extensions=[SkillsClientExtension()]) as client:
        (manifest,) = await client.list_skills()
    entry = next(item for item in manifest.resources if item.uri == manifest.uri)

    monkeypatch.chdir(tmp_path)
    runner = CliRunner()
    catalog = runner.invoke(cli, ["--no-project-context", "tool", "catalog", "--group", "skills"])
    assert catalog.exit_code == 0, (catalog.output, catalog.exception)
    row = next(item for item in json.loads(catalog.stdout)["skills"] if item["uri"] == entry.uri)
    read = runner.invoke(cli, shlex.split(row["read_command"])[1:])

    assert read.exit_code == 0, (read.output, read.exception)
    assert "sha256:" + hashlib.sha256(read.stdout_bytes).hexdigest() == entry.digest


@pytest.mark.asyncio
async def test_cli_resource_template_exposes_native_read_with_effective_project(
    tmp_path, command_hub
) -> None:
    instance = "Shader Project@aaaaaaaaaaaaaaaa"
    root = tmp_path / "Shader Project"
    root.mkdir()
    (root / "Assets").mkdir()
    (root / "ProjectSettings").mkdir()
    (root / "ProjectSettings/ProjectVersion.txt").write_text("m_EditorVersion: 6000.0")
    args = [
        "--no-project-context",
        "--port",
        "18080",
        "--format",
        "json",
        "--instance",
        instance,
        "--expect-project",
        str(root),
        "tool",
        "catalog",
        "--group",
        "resource_templates",
        "--query",
        "Shader Graph",
    ]

    catalog = CliRunner().invoke(cli, args)

    assert catalog.exit_code == 0, (catalog.output, catalog.exception)
    row = next(
        item
        for item in json.loads(catalog.stdout)["resource_templates"]
        if item["name"] == "shader_graph_structure"
    )
    assert row["required_parameters"] == ["encoded_path"]
    assert row["optional_parameters"] == ["page_size", "page_number"]
    assert row["native_read_after_expansion"] == {
        "method": "resources/read",
        "params": {"_meta": {"unity_instance": instance}},
        "set_param": "uri",
    }
    assert row["read_target"]["port"] == 18080
    assert row["read_target"]["expected_project_root"] == str(root.resolve())

    app = FastMCP("cli resource continuation")
    app.add_middleware(UnityInstanceMiddleware())
    await command_hub.registry.register("other-token", "Shader Project", "a" * 16, "6000.0")

    async def selected(
        ctx: Context, encoded_path: str, page_size: int = 50, page_number: int = 1
    ) -> str:
        return f"{await ctx.get_state('unity_instance')}:{encoded_path}:{page_size}:{page_number}"

    register_catalog_observation(app, row["uri_template"], selected)
    call = row["native_read_after_expansion"]
    values = {"encoded_path": "Assets/Water.shadergraph", "page_number": 2}
    uri = expand_uri_template(row["uri_template"], values)
    async with Client(app, cache=False) as client:
        (read,) = await client.read_resource(uri, meta=call["params"]["_meta"])
    assert read.text == f"{instance}:Assets/Water.shadergraph:50:2"


def test_cli_skill_read_refuses_uris_outside_the_manifest() -> None:
    read = CliRunner().invoke(
        cli, ["--no-project-context", "tool", "read-skill", "file:///SKILL.md"]
    )

    assert read.exit_code == 2
    assert "tool catalog --group skills" in read.output


def test_cli_resource_search_table_retains_the_selected_editor_and_weak_match_guidance() -> None:
    instance = "Second Editor@bbbbbbbbbbbbbbbb"
    args = [
        "--no-project-context",
        "--port",
        "18080",
        "--instance",
        instance,
        "tool",
        "search",
        "capabilities",
        "--route-surfaces",
        "resources",
        "--limit",
        "2",
    ]
    runner = CliRunner()

    outputs = {
        fmt: runner.invoke(cli, ["--format", fmt, *args]) for fmt in ("json", "text", "table")
    }

    assert all(result.exit_code == 0 for result in outputs.values())
    receipt = json.loads(outputs["json"].stdout)
    assert receipt["recommended_action"] == "browse_catalog"
    calls = {}
    for group in receipt["route_groups"]:
        for row in (group["representative"], *group["alternatives"]):
            call = row.get("read_call") or row.get("native_read_after_expansion")
            calls[row["kind"]] = call
            assert call["params"]["_meta"] == {"unity_instance": instance}
    assert calls["resource"]["params"]["uri"] == "mcpforunity://capabilities"
    assert calls["resource_template"]["set_param"] == "uri"
    for fmt in ("text", "table"):
        output = outputs[fmt].stdout
        assert all(json.dumps(call) in output for call in calls.values())
        assert "18080" in output
        assert "Weak lexical evidence" in output


@pytest.mark.parametrize("display", ["text", "table"])
def test_terminal_pages_keep_every_long_path_with_zero_instance_ids(display):
    from cli.utils.output import format_search_output, format_output

    paths = ["Assets/" + "directory/" * 12 + str(index) for index in range(45)]
    rows = [{"name": "same", "path": path, "instanceID": 0} for path in paths]
    result = {"success": True, "data": {"items": rows, "next_cursor": None}}
    rendered = format_search_output(result, display, continuation="next_cursor")
    assert all(path in rendered for path in paths)
    counted = format_output(
        {"success": True, "data": [{"message": path} for path in paths]},
        display,
        complete_lists=True,
    )
    assert all(path in counted for path in paths)


def test_complete_table_preserves_long_message_without_padding_every_row_to_its_size():
    from cli.utils.output import format_output

    message = "A" * 100_000
    rows = [{"message": message}] + [{"message": "short"}] * 100
    rendered = format_output({"success": True, "data": rows}, "table", complete_lists=True)
    assert message in rendered and rendered.count("short") == 100
    assert len(rendered) < 120_000


@pytest.mark.parametrize("summary", [{}, [], {"errors": {}}, {"ok": False}])
def test_empty_terminal_page_metadata_cannot_hide_rows(summary):
    from cli.utils.output import format_output

    payload = {
        "success": True,
        "data": {"items": [{"name": "row-visible"}], "next_cursor": None, "summary": summary},
    }
    rendered = format_output(payload, "table", complete_lists=True)
    assert rendered.count("row-visible") == 1 and "summary" in rendered

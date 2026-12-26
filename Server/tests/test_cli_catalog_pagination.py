"""Offline directory pages carry a scope fingerprint into the next CLI invocation."""

import json
import shlex

from click.testing import CliRunner

from cli.main import cli


def test_cli_catalog_continuation_pins_the_scope() -> None:
    runner = CliRunner()
    start = runner.invoke(
        cli,
        [
            "--no-project-context",
            "--instance",
            "Game@aaaaaaaaaaaaaaaa",
            "tool",
            "search",
            "--selection",
            "agent",
            "--limit",
            "1",
            "--route-surfaces",
            "resources",
        ],
    )
    assert start.exit_code == 0, (start.output, start.exception)
    first = json.loads(start.stdout)
    continuation = shlex.split(first["next_command"])[1:]
    assert continuation[continuation.index("--instance") + 1] == "Game@aaaaaaaaaaaaaaaa"
    assert (
        continuation[continuation.index("--catalog-fingerprint") + 1]
        == first["catalog_fingerprint"]
    )

    resumed = runner.invoke(cli, continuation)
    assert resumed.exit_code == 0, (resumed.output, resumed.exception)
    second = json.loads(resumed.stdout)
    assert second["offset"] == first["next_offset"]
    assert second["families"][0]["family"] != first["families"][0]["family"]

    continuation[continuation.index("--route-surfaces") + 1] = "tools"
    stale = runner.invoke(cli, continuation)
    assert stale.exit_code == 2, (stale.output, stale.exception)
    assert json.loads(stale.stdout)["error_code"] == "catalog_changed"


def test_catalog_limits_schema_construction_to_the_selected_scope(monkeypatch):
    import services.tools as tools
    from services.registry.action_catalog import CatalogRequest, browse_catalog

    actual = tools._build_tool_definition
    built = []

    def observed(info, func):
        built.append((info["name"], info.get("group")))
        return actual(info, func)

    complete = tools.declared_tool_catalog_entries()
    monkeypatch.setattr(tools, "_build_tool_definition", observed)
    for request in (
        CatalogRequest(),
        CatalogRequest(group="skills"),
        CatalogRequest(group="core", limit=1),
        CatalogRequest(tool="manage_asset", limit=1),
    ):
        built.clear()
        selected = tools.declared_tool_catalog_entries(request=request)
        assert browse_catalog(request, selected) == browse_catalog(request, complete)
        if request.includes_resources:
            assert not built
        elif request.tool:
            assert [name for name, _ in built] == [request.tool]
        else:
            assert built and all(group == request.group for _, group in built)


def test_cli_fast_discovery_paths_match_full_schemas(monkeypatch):
    from cli.commands import tool as tool_command
    import services.tools as tools

    runner = CliRunner()
    complete = tool_command._load_offline_catalog()

    def invoke(arguments):
        result = runner.invoke(cli, list(arguments))
        assert result.exit_code == 0, (result.output, result.exception)
        return result.stdout

    prefix = ("--no-project-context", "tool")
    search = (
        *prefix,
        "search",
        "--selection",
        "agent",
        "--route-surfaces",
        "resources",
        "--limit",
        "7",
    )
    compact = [
        (*prefix, "families", "--route-surfaces", surface)
        for surface in ("both", "tools", "resources")
    ]
    controls = [
        (*prefix, "search", "--selection", "agent", "--route-surfaces", "tools"),
        (*prefix, "search", "--selection", "agent"),
        (*prefix, "search", "manage_editor", "--route-surfaces", "resources"),
    ]
    with monkeypatch.context() as baseline:
        baseline.setattr(tool_command, "_load_offline_catalog", lambda **kwargs: complete)
        requests = [*compact, (*search, "--family", "mcpforunity://editor/state")]
        expected = [invoke(args) for args in requests]
        args = search
        offset = 0
        while True:
            output = invoke(args)
            requests.append(args)
            expected.append(output)
            page = json.loads(output)
            assert page["offset"] == offset and page["families"]
            offset += len(page["families"])
            continuation = page.get("next_command")
            if continuation is None:
                assert page["next_offset"] is None and offset == page["total"]
                break
            assert page["next_offset"] == offset
            args = tuple(shlex.split(continuation)[1:])
        control_outputs = [invoke(args) for args in controls]

    original = tools._build_tool_definition
    builds = []

    def record(info, callback):
        builds.append(info["name"])
        return original(info, callback)

    monkeypatch.setattr(tools, "_build_tool_definition", record)
    for args, output in zip(requests, expected, strict=True):
        assert invoke(args) == output
        assert builds == [], args

    for args, output in zip(controls, control_outputs, strict=True):
        assert invoke(args) == output
        assert builds == [entry["name"] for entry in complete[0]]
        builds.clear()

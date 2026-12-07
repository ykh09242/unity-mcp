"""Table output preserves visible rows without formatting omitted values."""

import json

from click.testing import CliRunner
import pytest

from cli.main import cli
from cli.commands import asset as asset_commands, gameobject as gameobject_commands
from cli.utils.output import format_as_table


class CountedValue:
    reads = 0

    def __init__(self, value):
        self.value = value

    def __str__(self):
        type(self).reads += 1
        return self.value


@pytest.mark.parametrize("shape", ["records", "rows", "values", "mapping"])
def test_large_tables_only_format_visible_values(shape):
    CountedValue.reads = 0
    values = [CountedValue(f"item-{index:04d}") for index in range(1000)]
    if shape == "records":
        data = [{"name": value, "enabled": False} for value in values]
    elif shape == "rows":
        data = [[value, 0] for value in values]
    elif shape == "mapping":
        data = {f"key-{index:04d}": value for index, value in enumerate(values)}
    else:
        data = values

    table = format_as_table(data)

    assert CountedValue.reads == 50
    assert len(table.splitlines()) == 53
    assert table.endswith("... (950 more rows)")
    for index in range(50):
        assert f"item-{index:04d}" in table
    assert "item-0050" not in table
    assert "item-0999" not in table


def test_visible_rows_determine_table_widths():
    rows = [{"name": "a"}] * 50 + [{"name": "a hidden long value that cannot be displayed"}]
    table = format_as_table(rows)
    assert table.splitlines()[0] == "name"
    assert table.splitlines()[1] == "----"
    assert table.endswith("... (1 more rows)")


@pytest.mark.parametrize("count", [0, 1, 50])
def test_small_tables_keep_all_rows_without_omission_notice(count):
    values = [{"name": f"item-{index:04d}", "number": 0} for index in range(count)]
    table = format_as_table({"success": True, "data": values}) if count else format_as_table(values)
    if not count:
        assert table == "(no data)"
        return
    assert "more rows" not in table
    assert len(table.splitlines()) == count + 2
    assert table.splitlines()[0].strip().endswith("number")
    assert table.splitlines()[2].strip().endswith("0")


@pytest.mark.parametrize(
    ("surfaces", "query", "kind", "identifier"),
    [
        ("tools", "read_console", "tool", "read_console"),
        (
            "resources",
            "shader graph",
            "resource_template",
            "mcpforunity://shader/graph/{encoded_path}{?page_size,page_number}",
        ),
    ],
)
def test_search_table_has_full_route_identifiers(surfaces, query, kind, identifier):
    args = ["tool", "search", "--route-surfaces", surfaces, "--limit", "1", query]
    runner = CliRunner()
    table = runner.invoke(cli, ["--no-project-context", "--format", "table", *args])
    machine = runner.invoke(cli, ["--no-project-context", "--format", "json", *args])
    assert table.exit_code == machine.exit_code == 0, (table.output, machine.output)
    (group,) = json.loads(machine.output)["route_groups"]
    heading, _, representative = table.output.splitlines()[1:4]
    assert [value.strip() for value in heading.split("|")] == [
        "Group",
        "Kind",
        "Tool or URI",
        "Action",
        "Purpose",
    ]
    assert [value.strip() for value in representative.split("|", 4)][:4] == [
        "1",
        kind,
        identifier,
        group["representative"].get("operation", ""),
    ]


@pytest.mark.parametrize("output_format", ["text", "table"])
def test_gameobject_search_prints_every_handle_and_cursor_for_the_next_call(
    monkeypatch, output_format
):
    handles = [f"mcp-oh-v2.{'1' * 32}_{index:032x}" for index in range(64)]
    cursor = "d" * 32
    calls = []

    def find(command, params, _config):
        calls.append((command, params))
        if command == "get_gameobject_by_handle_v2":
            return {"success": params["handle"] == handles[42]}
        if params.get("cursor") == cursor:
            return {"success": True, "data": {"instanceIDs": [64], "hasMore": False}}
        return {
            "success": True,
            "data": {
                "instanceIDs": list(range(64)),
                "projection": [
                    {"instanceID": index, "handle": handle} for index, handle in enumerate(handles)
                ],
                "hasMore": True,
                "nextCursor": cursor,
            },
        }

    monkeypatch.setattr(gameobject_commands, "run_command", find)
    monkeypatch.setattr("cli.main.run_command", find)
    runner = CliRunner()
    global_args = ["--no-project-context", "--format", output_format]
    args = [*global_args, "gameobject", "find", "Door"]
    args += ["--scene-scope", "all_loaded", "--include-handle", "--limit", "64"]

    page = runner.invoke(cli, args)
    assert page.exit_code == 0, page.output
    assert all(handle in page.output for handle in handles)
    displayed_cursor = next(
        line.split(": ", 1)[1]
        for line in page.output.splitlines()
        if line.startswith("nextCursor: ")
    )
    next_page = runner.invoke(cli, [*args, "--cursor", displayed_cursor])

    assert next_page.exit_code == 0, next_page.output
    assert calls[-1][0] == "find_gameobjects"
    assert calls[-1][1]["cursor"] == cursor
    displayed_handle = next(
        line.split(": ", 1)[1]
        for line in page.output.splitlines()
        if line.startswith("Handle for 42: ")
    )
    lookup = runner.invoke(
        cli,
        [
            *global_args,
            "raw",
            "get_gameobject_by_handle_v2",
            json.dumps({"handle": displayed_handle}),
        ],
    )
    assert lookup.exit_code == 0, lookup.output
    assert calls[-1] == ("get_gameobject_by_handle_v2", {"handle": handles[42]})


@pytest.mark.parametrize("scope", ["legacy", "all_loaded"])
def test_gameobject_search_rejects_handle_pages_larger_than_the_native_projection(
    monkeypatch, scope
):
    calls = []
    monkeypatch.setattr(gameobject_commands, "run_command", lambda *args: calls.append(args))

    result = CliRunner().invoke(
        cli,
        [
            "--no-project-context",
            "gameobject",
            "find",
            "Door",
            "--scene-scope",
            scope,
            "--include-handle",
            "--limit",
            "65",
        ],
    )

    assert result.exit_code == 2, result.output
    assert "--limit" in result.output
    assert "64" in result.output
    assert not calls


@pytest.mark.parametrize("output_format", ["text", "table"])
def test_asset_search_prints_full_snapshot_for_the_next_page(monkeypatch, output_format):
    token = f"mcp-as-v1_{'e' * 32}_{'f' * 32}"
    calls = []

    def search(command, params, _config):
        calls.append((command, params))
        return {
            "success": True,
            "data": {
                "assets": [{"path": f"Assets/Door{params['pageNumber']}.prefab"}],
                "hasMore": params["pageNumber"] == 1,
                "searchSnapshot": token,
            },
        }

    monkeypatch.setattr(asset_commands, "run_command", search)
    runner = CliRunner()
    args = [
        "--no-project-context",
        "--format",
        output_format,
        "asset",
        "search",
        "Door*",
        "--metadata-only",
    ]

    page = runner.invoke(cli, args)
    assert page.exit_code == 0, page.output
    displayed_token = next(
        line.split(": ", 1)[1]
        for line in page.output.splitlines()
        if line.startswith("searchSnapshot: ")
    )
    next_page = runner.invoke(cli, [*args, "--search-snapshot", displayed_token, "--page", "2"])

    assert next_page.exit_code == 0, next_page.output
    assert calls[-1][0] == "manage_asset"
    assert calls[-1][1]["searchSnapshot"] == token
    assert calls[-1][1]["pageNumber"] == 2


@pytest.mark.parametrize("output", ["text", "table", "json"])
def test_sprite_info_and_inventory_retain_copyable_ids(monkeypatch, output):
    import importlib

    main = importlib.import_module("cli.main")
    sprite = importlib.import_module("cli.commands.sprite")
    project = "Studio" * 18
    rows = [{"project": project, "hash": "abcdef012345678" + suffix} for suffix in ("a", "b")]
    monkeypatch.setattr(
        main, "run_list_instances", lambda cfg: {"success": True, "instances": rows}
    )
    runner = CliRunner()
    args = ["--no-project-context", "--format", output]
    inventory = runner.invoke(cli, [*args, "instances"])
    assert inventory.exit_code == 0, inventory.output
    for row in rows:
        assert (
            row["hash"] if output == "json" else project + "@" + row["hash"]
        ) in inventory.output
    frames = [
        {
            "name": "Twin",
            "frame_index": i + 14,
            "file_id": str(-9007199254741050 - i),
            "x": i,
            "y": 0,
            "width": 16,
            "height": 16,
        }
        for i in range(2)
    ]
    monkeypatch.setattr(sprite, "run_command", lambda *args: {"success": True, "slices": frames})
    result = runner.invoke(cli, [*args, "sprite", "info", "Assets/Twins.png"])
    assert result.exit_code == 0, result.output
    for row in frames:
        assert row["file_id"] in result.output and str(row["frame_index"]) in result.output


@pytest.mark.parametrize("output", ["text", "table", "json"])
def test_terminal_geometry_keeps_revision_and_both_write_selectors(monkeypatch, output):
    import importlib

    sprite = importlib.import_module("cli.commands.sprite")
    rev = "80" * 32
    row = {"name": "Twin", "sprite_id": "af" * 16, "file_id": "-9007199254741017"}
    monkeypatch.setattr(
        sprite,
        "run_command",
        lambda *args: {"success": True, "revision": rev, "next_cursor": None, "sprites": [row]},
    )
    result = CliRunner().invoke(
        cli,
        ["--no-project-context", "--format", output, "sprite", "get-geometry", "Assets/Twins.png"],
    )
    assert result.exit_code == 0 and all(
        value in result.output for value in (rev, row["sprite_id"], row["file_id"])
    )


@pytest.mark.parametrize("output,expected", [("text", 64), ("table", 64), ("json", 65)])
def test_following_oversized_sprite_page_does_not_skip_frames(monkeypatch, output, expected):
    import importlib

    sprite = importlib.import_module("cli.commands.sprite")
    requests = []

    def page(cmd, params, config):
        cursor = params["cursor"]
        size = params["page_size"]
        requests.append((cursor, size))
        end = min(81, cursor + size)
        return {
            "success": True,
            "slices": [
                {"name": "Twin", "frame_index": i, "file_id": str(-9007199254741100 - i)}
                for i in range(cursor, end)
            ],
            "next_cursor": end if end < 81 else None,
        }

    monkeypatch.setattr(sprite, "run_command", page)
    args = [
        "--no-project-context",
        "--format",
        output,
        "sprite",
        "info",
        "Assets/Twins.png",
        "--page-size",
        "65",
        "--cursor",
    ]
    runner = CliRunner()
    first = runner.invoke(cli, [*args, "14"])
    assert first.exit_code == 0, first.output
    assert all(str(-9007199254741100 - i) in first.output for i in range(14, 14 + expected))
    following = runner.invoke(cli, [*args, str(14 + expected)])
    assert following.exit_code == 0, following.output
    assert all(str(-9007199254741100 - i) in following.output for i in range(14 + expected, 81))
    assert requests == [(14, expected), (14 + expected, expected)]


def _continued_page(monkeypatch, module_name, payload):
    module = __import__(f"cli.commands.{module_name}", fromlist=["run_command"])
    monkeypatch.setattr(module, "run_command", lambda *_args: {"success": True, "data": payload})


@pytest.mark.parametrize("output_format", ["text", "table"])
@pytest.mark.parametrize(
    ("module_name", "command", "payload", "markers"),
    [
        (
            "gameobject",
            ["gameobject", "find", "Door"],
            {
                "instanceIDs": [7000 + index for index in range(50)],
                "hasMore": True,
                "nextCursor": "c" * 32,
            },
            [str(7000 + index) for index in range(50)],
        ),
        (
            "scene",
            ["scene", "hierarchy"],
            {
                "items": [
                    {"name": f"Node-{index:03d}", "instanceID": 8000 + index} for index in range(50)
                ],
                "next_cursor": 50,
                "truncated": True,
            },
            [f"Node-{index:03d}" for index in range(50)],
        ),
        (
            "prefab",
            ["prefab", "hierarchy", "Assets/Door.prefab"],
            {
                "items": [
                    {"name": f"Part-{index:03d}", "path": f"Root/Part-{index:03d}"}
                    for index in range(50)
                ],
                "next_cursor": "a" * 32,
            },
            [f"Part-{index:03d}" for index in range(50)],
        ),
        (
            "asset",
            ["asset", "search", "Door*", "--metadata-only"],
            {
                "assets": [{"path": f"Assets/Door{index:03d}.prefab"} for index in range(50)],
                "hasMore": True,
                "searchSnapshot": f"mcp-as-v1_{'e' * 32}_{'f' * 32}",
            },
            [f"Door{index:03d}" for index in range(50)],
        ),
    ],
)
def test_a_page_with_a_printed_continuation_displays_every_row(
    monkeypatch, output_format, module_name, command, payload, markers
):
    _continued_page(monkeypatch, module_name, payload)
    page = CliRunner().invoke(cli, ["--no-project-context", "--format", output_format, *command])
    assert page.exit_code == 0, page.output
    missing = [marker for marker in markers if marker not in page.output]
    assert missing == [], page.output
    assert "more)" not in page.output and "more rows" not in page.output


@pytest.mark.parametrize("output_format", ["text", "table"])
@pytest.mark.parametrize(
    "payload",
    [
        {"data": {"rows": "ROWS", "next_cursor": "x"}},
        {"result_page": {"rows": "ROWS", "next_cursor": "x"}},
        {"rows": "ROWS", "next_offset": 50},
        {"rows": "ROWS", "offset": 0, "limit": 50, "has_more": True},
    ],
)
def test_nested_and_offset_continuations_display_every_full_row(output_format, payload):
    from cli.utils.output import format_output

    rows = [
        {"path": f"Assets/Very/Long/Folder/Structure/Item-{index:03d}.prefab"}
        for index in range(50)
    ]

    def fill(value):
        return {
            key: rows if item == "ROWS" else fill(item) if isinstance(item, dict) else item
            for key, item in value.items()
        }

    rendered = format_output({"success": True, "data": fill(payload)}, output_format)
    missing = [row["path"] for row in rows if row["path"] not in rendered]
    assert missing == [], rendered


def test_scene_hierarchy_table_with_cursor_prints_each_row_once(monkeypatch):
    payload = {
        "items": [{"name": f"Node-{index:03d}", "instanceID": 8000 + index} for index in range(50)],
        "next_cursor": 50,
    }
    _continued_page(monkeypatch, "scene", payload)
    page = CliRunner().invoke(
        cli, ["--no-project-context", "--format", "table", "scene", "hierarchy"]
    )
    assert page.exit_code == 0, page.output
    assert page.output.count("Node-007") == 1

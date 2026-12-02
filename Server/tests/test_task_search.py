"""Task discovery uses local declarations and never grants tool access."""

import json

from click.testing import CliRunner
import pytest


@pytest.mark.parametrize(
    "name",
    [
        "unity_reflect",
        "manage_terrain",
        "manage_addressables",
        "manage_animation",
        "manage_build",
        "manage_camera",
        "manage_graphics",
        "manage_packages",
        "manage_probuilder",
        "manage_profiler",
        "manage_vfx",
        "unity_docs",
    ],
)
def test_search_uses_real_action_declarations(name):
    from importlib import import_module

    from services.registry import get_registered_tools
    from services.registry.task_search import SearchRequest, search_catalog

    module = import_module(f"services.tools.{name}")
    entries = [entry for entry in get_registered_tools() if entry["name"] == name]
    result = search_catalog(SearchRequest(query=name), entries)["results"][0]

    assert result["actions"] == list(module.ALL_ACTIONS)
    assert result["actions"]
    assert result["readiness"] == "unobserved"


def test_real_imported_catalog_keeps_matching_action_beyond_description_clip():
    from pathlib import Path

    import services.tools as tools_package
    from services.registry import get_registered_tools
    from services.registry.task_search import SearchRequest, search_catalog
    from utils.module_discovery import discover_modules

    list(discover_modules(Path(tools_package.__file__).parent, tools_package.__name__))
    result = search_catalog(SearchRequest(query="memory_analyze_snapshots"), get_registered_tools())
    profiler = next(item for item in result["results"] if item["name"] == "manage_profiler")

    assert "memory_analyze_snapshots" not in profiler["description"]
    assert "memory_analyze_snapshots" in profiler["actions"]
    assert len(profiler["description"]) <= 1200


@pytest.mark.parametrize(
    ("name", "expected"),
    [
        (
            "manage_navigation",
            [
                "com.unity.ai.navigation",
                "com.unity.modules.ai",
                "sample_position/calculate_path require com.unity.ai.navigation",
                "agent/obstacle operations use the built-in AI module",
                "surface",
                "link",
                "agent",
                "obstacle",
                "agent_type_id",
                "scene_handle",
            ],
        ),
        (
            "manage_netcode",
            ["preflight requires com.unity.netcode.gameobjects", "scene_handle"],
        ),
        (
            "manage_input_actions",
            [
                "read and authoring operations require the installed Input System asset API",
                "Edit Mode",
                "expected_revision",
            ],
        ),
    ],
)
def test_search_reports_operation_specific_prerequisites_from_real_declarations(name, expected):
    from importlib import import_module

    from services.registry import get_registered_tools
    from services.registry.task_search import SearchRequest, search_catalog

    import_module(f"services.tools.{name}")
    entries = [entry for entry in get_registered_tools() if entry["name"] == name]
    result = search_catalog(SearchRequest(query=name), entries)["results"][0]
    requirements = " ".join(result["requirements"])

    for fragment in expected:
        assert fragment in requirements
    assert "capabilities: no optional package required" in requirements
    assert result["readiness"] == "unobserved"


def test_navigation_discovery_preserves_status_listing_without_job_id():
    from services.registry import get_registered_tools
    from services.registry.task_search import SearchRequest, search_catalog
    from services.tools.manage_navigation import manage_navigation

    entries = [entry for entry in get_registered_tools() if entry["func"] is manage_navigation]
    result = search_catalog(SearchRequest(query="manage_navigation"), entries)["results"][0]

    assert (
        "bake_status: job_id is optional; omit it to list retained jobs" in result["requirements"]
    )
    assert "cancel_bake requires an existing job_id" in result["requirements"]


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("name", "arguments", "normalized"),
    [
        (
            "unity_reflect",
            {"action": "GET_TYPE", "class_name": "UnityEngine.GameObject"},
            "get_type",
        ),
        ("manage_terrain", {"action": "GET_INFO", "target": "123"}, "get_info"),
        ("manage_profiler", {"action": "PING"}, "ping"),
        ("manage_packages", {"action": "STATUS"}, "status"),
    ],
)
async def test_declared_action_metadata_preserves_legacy_wire_arguments(
    monkeypatch, name, arguments, normalized
):
    from importlib import import_module
    from unittest.mock import AsyncMock

    from fastmcp import Client, FastMCP

    module = import_module(f"services.tools.{name}")
    send = AsyncMock(return_value={"success": True})
    monkeypatch.setattr(module, "get_unity_instance_from_context", AsyncMock(return_value="owned"))
    monkeypatch.setattr(module, "send_with_unity_instance", send)
    server = FastMCP("legacy-action-metadata")
    server.tool(getattr(module, name))

    async with Client(server) as client:
        result = await client.call_tool(name, arguments)

    assert result.structured_content["success"] is True
    assert send.call_args.args[-1]["action"] == normalized


@pytest.mark.parametrize(
    ("query", "expected"),
    [
        ("shader graph inspect", "manage_shader"),
        ("prefab capture", "capture_prefab"),
        ("UI button click", "manage_input"),
    ],
)
def test_task_phrases_rank_the_dedicated_tool_first(query, expected):
    from cli.main import cli

    result = CliRunner().invoke(cli, ["--format", "json", "tool", "search", query, "--limit", "3"])

    assert result.exit_code == 0, result.output
    payload = json.loads(result.stdout)
    assert payload["results"], query
    assert payload["results"][0]["name"] == expected
    assert all(item["readiness"] == "unobserved" for item in payload["results"])


@pytest.mark.asyncio
@pytest.mark.parametrize("profile", ["core", "full"])
async def test_scene_activation_is_discoverable_with_edit_intent(monkeypatch, profile):
    from fastmcp import Client, FastMCP

    from services.tools import register_all_tools

    monkeypatch.delenv("UNITY_MCP_TOOL_GROUPS", raising=False)
    monkeypatch.setenv("UNITY_MCP_TOOL_PROFILE", profile)
    server = FastMCP("scene-activation-discovery")
    register_all_tools(server)
    async with Client(server) as client:
        reply = await client.call_tool(
            "search_unity_tools", {"query": "set_active_scene", "intent": "edit", "limit": 3}
        )

    route = reply.structured_content["route_groups"][0]["representative"]
    assert route["tool"] in {"scene_lifecycle", "manage_scene"}
    assert route["operation"] == "set_active_scene"
    assert route["intent"] == "edit" and route["advertised"]


def test_original_query_can_reach_official_skill_without_claiming_readiness():
    from cli.main import cli

    runner = CliRunner()
    result = runner.invoke(cli, ["--format", "json", "tool", "search", "충돌", "--limit", "2"])
    assert result.exit_code == 0, result.output
    payload = json.loads(result.stdout)
    group = next(row for row in payload["navigation"]["groups"] if row["group"] == "physics")
    page = runner.invoke(
        cli,
        [
            "--format",
            "json",
            "tool",
            "catalog",
            "--group",
            group["browse"]["group"],
            "--limit",
            "2",
        ],
    )
    assert page.exit_code == 0, page.output
    catalog = json.loads(page.stdout)
    assert catalog["scope"] == "local_catalog" and len(catalog["tools"]) == 2
    assert all(
        item["advertised"] is None and item["readiness"] == "unobserved"
        for item in catalog["tools"]
    )
    assert any(item["official_skills"] for item in catalog["tools"])


@pytest.mark.parametrize(
    "arguments",
    [[""], [" "], ["x" * 513], ["physics", "--limit", "0"], ["physics", "--limit", "21"]],
)
def test_cli_refuses_invalid_search_bounds(arguments):
    # Given: malformed query or bounds.
    from cli.main import cli

    # When: arguments cross the CLI boundary.
    result = CliRunner().invoke(cli, ["tool", "search", *arguments])

    # Then: parsing refuses before catalog discovery or connection activity.
    assert result.exit_code == 2


def test_search_no_results_is_a_successful_empty_page():
    # Given: one real metadata declaration and a valid unmatched query.
    from services.registry.task_search import SearchRequest, search_catalog

    # When: a deterministic task query has no relevant terms.
    result = search_catalog(SearchRequest(query="unmatchablexyz"), [], visible_names=set())

    # Then: absence is distinct from invalid input.
    assert result["results"] == []
    assert result["total_matches"] == 0
    assert result["truncated"] is False


def test_search_orders_ties_by_name_and_does_not_change_disabled_entries():
    # Given: local declarations and a final visibility cap excluding both.
    from services.registry.task_search import SearchRequest, search_catalog

    entries = [
        {"name": name, "group": "graphics", "description": "render probe", "kwargs": {}}
        for name in ("probe_b", "probe_a")
    ]

    # When: the same request is evaluated over reverse declaration order.
    result = search_catalog(SearchRequest(query="probe", limit=1), entries, visible_names=set())

    # Then: ties are stable and discovery does not claim a disabled tool is callable.
    assert result["results"][0]["name"] == "probe_a"
    assert result["results"][0]["advertised"] is False
    assert result["results"][0]["maturity"] == "stable"
    assert result["truncated"] is True
    assert result["total_matches"] == 2


def test_exact_capability_query_prefers_focused_tool_and_preserves_action_maturity():
    # Given: a focused capability and its legacy source.
    from services.registry.task_search import SearchRequest, search_catalog

    entries = [
        {"name": name, "group": "graphics", "description": "", "kwargs": {}}
        for name in ("manage_render_pipeline", "manage_graphics")
    ]

    # When: the exact focused name is searched.
    result = search_catalog(SearchRequest(query="manage_render_pipeline"), entries)

    # Then: support status remains separate from tool/action selection and readiness.
    first = result["results"][0]
    assert first["name"] == "manage_render_pipeline"
    assert first["maturity"] == "stable"
    assert first["action_maturity"]["pipeline_get_diagnostics"] == "experimental"
    assert first["advertised"] is None


@pytest.mark.parametrize(
    ("query", "expected"),
    [
        (
            "manage_render_pipeline",
            [
                "pipeline_get_diagnostics [experimental]",
                "validate-urp-render-graph-renderer-feature",
            ],
        ),
        ("manage_localization", ["com.unity.localization", "localization/SKILL.md"]),
    ],
)
def test_text_search_shows_actions_support_and_requirements(query, expected):
    from cli.main import cli

    result = CliRunner().invoke(
        cli,
        [
            "--no-project-context",
            "--instance",
            "Selected@abc",
            "tool",
            "search",
            query,
            "--limit",
            "1",
        ],
    )

    assert result.exit_code == 0, result.output
    for value in expected:
        assert value in result.stdout
    assert "unobserved" in result.stdout
    assert (
        "--instance Selected@abc" in result.stdout or "--instance 'Selected@abc'" in result.stdout
    )
    assert f"tool describe {query}" in result.stdout


def test_text_search_reports_empty_results():
    from cli.main import cli

    result = CliRunner().invoke(cli, ["--no-project-context", "tool", "search", "unmatchablexyz"])
    assert result.exit_code == 0, result.output
    assert "No matching tools" in result.stdout
    assert "tool catalog" in result.stdout


def test_lexical_action_suggestions_distinguish_inputs_from_occlusion():
    from cli.main import cli

    for terms, name, action in [
        ("raycast occlusion pointer hit order", "manage_ugui", "diagnose_raycast"),
        ("shader graph nodes edges", "manage_shader", "inspect_graph"),
        (
            "Click the button visible on the game screen and verify its response.",
            "manage_input",
            "mouse",
        ),
    ]:
        response = CliRunner().invoke(cli, ["--format", "json", "tool", "search", terms])
        assert response.exit_code == 0, response.output
        route = json.loads(response.stdout)["routes"][0]
        assert (route["kind"], route["tool"], route["operation"]) == ("tool", name, action)
        assert route["purpose"] and route["advertised"] is None


def test_search_can_rank_a_readable_state_resource_before_mutating_actions():
    from cli.main import cli

    result = CliRunner().invoke(
        cli,
        [
            "--format",
            "json",
            "tool",
            "search",
            "current play mode active scene compilation editor readiness",
        ],
    )
    assert result.exit_code == 0, result.output
    route = json.loads(result.stdout)["routes"][0]
    assert route["kind"] == "resource" and route["uri"] == "mcpforunity://editor/state"
    assert route["advertised"] is None and route["readiness"] == "unobserved"


@pytest.mark.asyncio
async def test_mcp_resolves_scope_before_running_cpu_search_off_the_event_loop(monkeypatch):
    from threading import get_ident
    from types import SimpleNamespace
    from unittest.mock import AsyncMock

    from services.registry import task_search
    from services.tools import manage_tools

    caller = get_ident()
    item = {"name": "read_sample", "group": None, "description": "Read a sample.", "kwargs": {}}
    monkeypatch.setattr(
        manage_tools,
        "_catalog_inventory",
        AsyncMock(return_value=({"read_sample": item}, {"read_sample"})),
    )
    monkeypatch.setattr(manage_tools, "_catalog_resources", AsyncMock(return_value=[]))
    search = task_search.search_catalog

    def rank(request, entries, *, visible_names, resources):
        assert get_ident() != caller
        assert entries == [item] and visible_names == {"read_sample"} and resources == []
        return search(request, entries, visible_names=visible_names, resources=resources)

    monkeypatch.setattr(task_search, "search_catalog", rank)
    ctx = SimpleNamespace(fastmcp=SimpleNamespace(), get_state=AsyncMock(return_value=None))
    result = await manage_tools.search_unity_tools(
        ctx, query="fonction disponible", catalog_query="read_sample"
    )
    assert result["query"] == "fonction disponible"
    assert result["scope"] == "mcp_context" and result["matching"] == "lexical"
    assert result["route_groups"][0]["representative"]["tool"] == "read_sample"


def test_dispatcher_operation_prose_cannot_cross_action_boundaries():
    from services.registry.action_catalog import documented_actions

    declarations = "Operations:\n- empty:  \r\n- read_sample: Report the sample.\n- clear_sample: Erase the sample."
    assert documented_actions(declarations) == {
        "read_sample": "Report the sample.",
        "clear_sample": "Erase the sample.",
    }


@pytest.mark.parametrize("description", [{}, {"description": " \t "}])
def test_dynamic_action_uses_its_own_declared_purpose_in_search_and_describe(description):
    from services.registry import task_search
    from services.registry.action_catalog import describe_action

    item = {
        "name": "stock_desk",
        "group": None,
        "description": "Inventory operations.\n- alpha: Report remaining stock.\n- beta: Discard damaged stock.",
        "kwargs": {},
        "input_schema": {
            "properties": {
                "action": {"enum": ["alpha", "beta", "gamma"]},
                "aisle": {"type": "string"},
            },
            "oneOf": [
                {
                    "properties": {"action": {"const": "alpha"}},
                    "required": ["action", "aisle"],
                    **description,
                },
                {
                    "properties": {"action": {"const": "beta"}},
                    "description": "Remove damaged stock.",
                },
                {"properties": {"action": {"const": "gamma"}}},
            ],
        },
    }

    for action, purpose, source, required in (
        ("alpha", "Report remaining stock.", "declared", ["aisle"]),
        ("beta", "Remove damaged stock.", "declared", []),
        ("gamma", "gamma", "identifier", []),
    ):
        result = task_search.search_catalog(task_search.SearchRequest(query=action), [item])
        route = result["route_groups"][0]["representative"]
        assert (route["operation"], route["purpose"]) == (action, purpose)
        bound = describe_action(item, {"inputSchema": item["input_schema"]}, action)
        card = bound["operation"]
        assert (card["purpose"], card["purpose_source"], card["required_parameters"]) == (
            purpose,
            source,
            required,
        )
        assert bound["tool"]["inputSchema"]["required"] == ["action", *required]

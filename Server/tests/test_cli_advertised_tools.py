"""Live CLI tool listings use the connected SDK and finish the wire pagination."""

import asyncio  # noqa: ANYIO_OK -- signal SDK notification receipt across the CLI worker loop.
from contextlib import AsyncExitStack
import json

import anyio
from click.testing import CliRunner
from fastmcp import FastMCP, settings
import pytest
from starlette.responses import Response

from tests.test_cli_doctor import live_mcp
from tests.test_http_command_outcome import command_hub  # pylint: disable=unused-import
from transport.catalog_subscriptions import install_catalog_subscriptions


@pytest.fixture(autouse=True)
def local_auth(monkeypatch):
    monkeypatch.setenv("UNITY_MCP_LOCAL_AUTH_TOKEN", "disposable-inventory-token")
    monkeypatch.delenv("UNITY_MCP_LOCAL_AUTH_TOKEN_FILE", raising=False)


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "supplemental,repeat_cursor,legacy,output_format",
    [
        ("opaque:page/2", False, False, "json"),
        ("", False, True, "json"),
        ("", False, True, "text"),
        ("", False, True, "table"),
        ("opaque:page/2", True, False, "json"),
        ("opaque:page/2", True, False, "table"),
    ],
)
async def test_advertised_list_returns_every_page_or_no_partial_inventory(
    supplemental, repeat_cursor, legacy, output_format
):
    from cli.main import cli

    # Given a real SDK connection whose tool-list pages use opaque cursors.
    app = FastMCP("advertised tools fixture")

    @app.tool
    async def managed_fixture() -> str:
        pytest.fail("listing tools does not invoke the listed tool")

    pages = []

    async def wire_page(request, _headers):
        params = request.get("params", {})
        cursor = params.get("cursor")
        pages.append((cursor, params.get("_meta", {}).get("unity_instance")))
        metadata = {"resultType": "complete", "cacheScope": "private", "ttlMs": 0}
        if cursor is None:
            return {
                **metadata,
                "tools": [{"name": "managed_fixture", "inputSchema": {"type": "object"}}],
                "nextCursor": supplemental,
            }
        reply = {
            **metadata,
            "tools": [
                {
                    "name": "custom_fixture",
                    "description": "Only on the second SDK page",
                    "inputSchema": {"type": "object", "required": ["selector"]},
                },
                {
                    "name": "third_fixture_with_a_name_that_exceeds_the_default_table_cell_width",
                    "inputSchema": {"type": "object"},
                },
            ],
        }
        if repeat_cursor:
            reply["nextCursor"] = supplemental
        return reply

    # When the CLI requests its live advertised inventory for an explicit instance.
    trace = []
    target = "Fixture@aaaa111122223333"
    async with live_mcp(
        app, trace, legacy_only=legacy, legacy_events=not legacy, tool_page=wire_page
    ) as port:
        result = await anyio.to_thread.run_sync(
            CliRunner().invoke,
            cli,
            [
                "--no-project-context",
                "--port",
                str(port),
                "--instance",
                target,
                "--format",
                output_format,
                "tool",
                "list",
                "--advertised",
            ],
        )

    # Then only completed pages produce an inventory, and each page uses the selected scope.
    assert result.exit_code == int(repeat_cursor), result.output
    assert pages == [(None, target), (supplemental, target)]
    assert "tools/call" not in trace
    names = [
        "managed_fixture",
        "custom_fixture",
        "third_fixture_with_a_name_that_exceeds_the_default_table_cell_width",
    ]
    if output_format != "json":
        if repeat_cursor:
            assert "inventory limits" in result.stdout
            assert all(name not in result.stdout for name in names)
            return
        assert "Advertised tools (3)" in result.stdout
        assert "Page consistency could not be verified" in result.stdout
        lines = [line.strip() for line in result.stdout.splitlines()]
        assert [line for line in lines if line in names] == names
        if output_format == "table":
            assert "selected_project" in result.stdout
            assert target in result.stdout
        return
    payload = json.loads(result.stdout)
    if repeat_cursor:
        assert payload["code"] == "advertised_listing_incomplete"
        assert "tools" not in payload
    else:
        assert payload["scope"] == "selected_project"
        assert payload["requested_instance"] == target
        assert payload["total"] == 3
        if legacy:
            assert payload["consistency"] == "unverified_multi_page"
        assert [row["name"] for row in payload["tools"]] == names
        assert payload["tools"][1]["inputSchema"]["required"] == ["selector"]


@pytest.mark.asyncio
async def test_advertised_list_requires_project_proof_before_listing(tmp_path):
    from cli.main import cli

    # Given a root guard and an MCP server predating the project-proof resource.
    (tmp_path / "Assets").mkdir()
    (tmp_path / "ProjectSettings").mkdir()
    (tmp_path / "ProjectSettings" / "ProjectVersion.txt").touch()
    server = FastMCP("old server")
    trace = []

    # When the guarded CLI attempts to read live tool advertisements.
    async with live_mcp(server, trace) as port:
        result = await anyio.to_thread.run_sync(
            CliRunner().invoke,
            cli,
            [
                "--no-project-context",
                "--port",
                str(port),
                "--instance",
                "Fixture@aaaa111122223333",
                "--expect-project",
                str(tmp_path),
                "--format",
                "json",
                "tool",
                "list",
                "--advertised",
            ],
        )

    # Then the CLI reports the refusal in its standard JSON error format.
    assert result.exit_code == 1, result.output
    payload = json.loads(result.stdout)
    assert payload["success"] is False
    assert payload["code"] == "project_guard_unsupported"
    assert "tools" not in payload and "tools/list" not in trace


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "modern,churn,command,mutation",
    [
        (False, False, ["list", "--advertised"], "insert"),
        (True, False, ["list", "--advertised"], "insert"),
        (True, True, ["list", "--advertised"], "insert"),
        (False, False, ["describe", "beta"], "remove"),
        (True, False, ["schema", "beta"], "remove"),
        (False, False, ["schema", "alpha"], "insert"),
        (True, False, ["describe", "alpha"], "insert"),
    ],
)
async def test_advertised_list_restarts_when_the_sdk_observes_a_catalog_change(
    monkeypatch, modern, churn, command, mutation
):
    from cli.main import cli
    from cli.utils import advertised_tools, tool_description

    # Given a paged server that changes its first page during a scan.
    monkeypatch.setattr(settings, "enable_subscriptions_listen", modern)
    server = FastMCP("changing advertised tools")
    server.tool(name="beta")(lambda: "visible")
    runtime = install_catalog_subscriptions(server, remote_hosted=False) if modern else None
    event_loop = asyncio.get_running_loop()
    sdk_observed = anyio.Event()
    catalog = ["beta", "gamma"]
    change_count = 0

    class ObservedClient(advertised_tools.DiagnosticClient):
        @property
        def tool_inventory_epoch(self):
            return self.observed_epoch

        @tool_inventory_epoch.setter
        def tool_inventory_epoch(self, value):
            self.observed_epoch = value
            if value:
                event_loop.call_soon_threadsafe(sdk_observed.set)

    monkeypatch.setattr(advertised_tools, "DiagnosticClient", ObservedClient)
    monkeypatch.setattr(tool_description, "DiagnosticClient", ObservedClient)
    notification = {"jsonrpc": "2.0", "method": "notifications/tools/list_changed"}

    async def page(request, _headers):
        nonlocal change_count, sdk_observed
        cursor = request["params"].get("cursor")
        changed = cursor is not None and (churn or change_count == 0)
        if changed:
            change_count += 1
            if mutation == "remove":
                catalog.remove("beta")
            else:
                catalog.insert(0, "alpha" if change_count == 1 else f"added_{change_count}")
        listed = catalog[:1] if cursor is None else catalog[1:]
        result = {
            "resultType": "complete",
            "cacheScope": "private",
            "ttlMs": 0,
            "tools": [{"name": name, "inputSchema": {"type": "object"}} for name in listed],
        }
        if cursor is None:
            result["nextCursor"] = "offset-1"
        if changed and runtime is not None:
            sdk_observed = anyio.Event()
            runtime.publish()
            with anyio.fail_after(3):
                await sdk_observed.wait()
        elif changed:
            reply = {"jsonrpc": "2.0", "id": request["id"], "result": result}
            frames = "".join(f"data: {json.dumps(item)}\n\n" for item in (notification, reply))
            return Response(frames, media_type="text/event-stream")
        return result

    # When the actual CLI scans the server via legacy notifications or modern subscriptions.
    trace = []
    async with AsyncExitStack() as stack:
        if runtime is not None:
            await stack.enter_async_context(runtime.lifespan())
        port = await stack.enter_async_context(
            live_mcp(server, trace, legacy_only=not modern, tool_page=page)
        )
        result = await anyio.to_thread.run_sync(
            CliRunner().invoke,
            cli,
            [
                "--no-project-context",
                "--port",
                str(port),
                "--instance",
                "Fixture@aaaa111122223333",
                "--format",
                "json",
                "tool",
                *command,
            ],
        )

    # Then the CLI uses a fresh inventory and never reports a removed tool as callable.
    assert result.exit_code == (3 if mutation == "remove" else int(churn)), result.output
    payload = json.loads(result.stdout)
    if command[0] != "list":
        assert change_count == 1
        assert payload["advertised"] is (mutation == "insert")
        assert payload["evidence"]["tools_list"]["reason"] == "change_monitored"
        if mutation == "remove":
            assert payload["tool"] is None and payload["schema_source"] == "unavailable"
        else:
            assert payload["tool"]["name"] == "alpha"
        return
    if churn:
        assert change_count == 3
        assert payload["code"] == "advertised_listing_incomplete"
        assert "tools" not in payload
    else:
        assert change_count == 1
        assert [tool["name"] for tool in payload["tools"]] == ["alpha", "beta", "gamma"]
        if modern:
            assert payload["consistency"] == "change_monitored"


@pytest.mark.asyncio
@pytest.mark.parametrize("command", ["describe", "schema"])
@pytest.mark.parametrize("paginated", [False, True])
async def test_named_inspection_requires_a_verified_inventory_to_publish_a_callable_schema(
    command, paginated
):
    from cli.main import cli

    server = FastMCP("legacy tool inventory without change notifications")
    trace = []
    catalog = ["requested_tool", "execute_custom_tool", "survivor"]
    pages = []
    target = "Fixture@aaaa111122223333"

    async def page(request, _headers):
        params = request["params"]
        cursor = params.get("cursor")
        pages.append((cursor, params.get("_meta", {}).get("unity_instance")))
        if cursor is not None:
            del catalog[:2]
        offset = 2 if cursor is not None else 0
        names = catalog[offset : offset + 2] if paginated else catalog
        result = {
            "tools": [
                {"name": name, "inputSchema": {"type": "object", "required": ["selector"]}}
                for name in names
            ]
        }
        if paginated and cursor is None:
            result["nextCursor"] = "offset-2"
        return result

    async with live_mcp(
        server, trace, legacy_only=True, legacy_events=False, tool_page=page
    ) as port:
        result = await anyio.to_thread.run_sync(
            CliRunner().invoke,
            cli,
            [
                "--no-project-context",
                "--port",
                str(port),
                "--instance",
                target,
                "--format",
                "json",
                "tool",
                command,
                "requested_tool",
            ],
        )

    assert result.exit_code == (3 if paginated else 0), result.output
    receipt = json.loads(result.stdout)
    assert "tools/call" not in trace
    if paginated:
        assert pages == [(None, target), ("offset-2", target)]
        assert receipt["advertised"] is receipt["fallback_advertised"] is receipt["tool"] is None
        assert receipt["schema_source"] == "unavailable"
        assert receipt["reason"] == "unverified_multi_page"
        assert receipt["evidence"]["tools_list"]["status"] == "unknown"
    else:
        assert pages == [(None, target)]
        assert receipt["advertised"] is receipt["fallback_advertised"] is True
        assert receipt["tool"]["inputSchema"]["required"] == ["selector"]
        assert receipt["reason"] == "advertised"
        assert receipt["evidence"]["tools_list"]["reason"] == "single_page"


@pytest.mark.asyncio
@pytest.mark.parametrize("keep_overlapping", [False, True])
async def test_legacy_inventory_restarts_on_identical_overlap_or_reports_incomplete(
    keep_overlapping,
):
    from cli.main import cli

    # Given an older server with no notification stream and an identical descriptor on two pages.
    app = FastMCP("overlapping tool inventory")
    cursors = []
    scans = 0

    async def page(request, _headers):
        nonlocal scans
        cursor = request.get("params", {}).get("cursor")
        cursors.append(cursor)
        beta = {"name": "beta", "inputSchema": {"type": "object"}}
        if cursor is None:
            scans += 1
            if scans > 1 and not keep_overlapping:
                alpha = {"name": "alpha", "inputSchema": {"type": "object"}}
                return {"tools": [alpha, beta]}
            return {"tools": [beta], "nextCursor": "next"}
        return {"tools": [beta]}

    # When the public CLI follows the complete wire cursor chain.
    trace = []
    async with live_mcp(app, trace, legacy_only=True, legacy_events=False, tool_page=page) as port:
        result = await anyio.to_thread.run_sync(
            CliRunner().invoke,
            cli,
            [
                "--no-project-context",
                "--port",
                str(port),
                "--format",
                "json",
                "tool",
                "list",
                "--advertised",
            ],
        )

    # Then overlap invalidates the attempt even if both descriptors are identical.
    assert result.exit_code == int(keep_overlapping), result.output
    output = json.loads(result.stdout)
    if keep_overlapping:
        assert cursors == [None, "next"] * 3
        assert output["code"] == "advertised_listing_incomplete" and "tools" not in output
    else:
        assert cursors == [None, "next", None]
        assert [tool["name"] for tool in output["tools"]] == ["alpha", "beta"]
        assert output["consistency"] == "single_page"


@pytest.mark.asyncio
async def test_advertised_scan_keeps_original_project_proof_when_a_rescan_is_needed(
    command_hub, tmp_path
):
    from cli.main import cli
    from tests.http.test_doctor import doctor_server, install_native_replies, observations

    # Given a verified project and an Editor that reconnects during catalog pagination.
    (tmp_path / "Assets").mkdir()
    (tmp_path / "ProjectSettings").mkdir()
    (tmp_path / "ProjectSettings" / "ProjectVersion.txt").touch()
    target_hash = "aaaa111122223333"
    target = f"Fixture@{target_hash}"
    await command_hub.registry.unregister("session")
    await command_hub.registry.register("session", "Fixture", target_hash, "6000.3")
    values = observations()
    values["get_editor_state"]["unity"]["instance_id"] = target
    values["get_project_info"]["projectRoot"] = str(tmp_path)
    await install_native_replies(command_hub, values)
    cursors = []

    async def page(request, _headers):
        cursor = request["params"].get("cursor")
        cursors.append(cursor)
        if cursor is None:
            return {
                "tools": [{"name": "original", "inputSchema": {"type": "object"}}],
                "nextCursor": "next",
            }
        command_hub.websocket.state.plugin_generation = "replacement-generation"
        reply = {"jsonrpc": "2.0", "id": request["id"], "result": {"tools": []}}
        notification = {"jsonrpc": "2.0", "method": "notifications/tools/list_changed"}
        frames = "".join(f"data: {json.dumps(item)}\n\n" for item in (notification, reply))
        return Response(frames, media_type="text/event-stream")

    # When the guarded CLI receives a change notification for the original scan.
    trace = []
    async with live_mcp(doctor_server(), trace, legacy_only=True, tool_page=page) as port:
        result = await anyio.to_thread.run_sync(
            CliRunner().invoke,
            cli,
            [
                "--no-project-context",
                "--port",
                str(port),
                "--instance",
                target,
                "--expect-project",
                str(tmp_path),
                "--format",
                "json",
                "tool",
                "list",
                "--advertised",
            ],
        )

    # Then the command refuses to rescan using the replacement Editor's generation.
    assert result.exit_code == 1, result.output
    payload = json.loads(result.stdout)
    assert payload["code"] == "project_selection_changed"
    assert "tools" not in payload and cursors == [None, "next"]

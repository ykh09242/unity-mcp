"""Live CLI tool listings use the connected SDK and finish the wire pagination."""

import json

import anyio
from click.testing import CliRunner
from fastmcp import FastMCP
import pytest

from tests.test_cli_doctor import live_mcp


@pytest.fixture(autouse=True)
def local_auth(monkeypatch):
    monkeypatch.setenv("UNITY_MCP_LOCAL_AUTH_TOKEN", "disposable-inventory-token")
    monkeypatch.delenv("UNITY_MCP_LOCAL_AUTH_TOKEN_FILE", raising=False)


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "supplemental,repeat_cursor", [("opaque:page/2", False), ("", False), ("opaque:page/2", True)]
)
async def test_advertised_list_returns_every_page_or_no_partial_inventory(
    supplemental, repeat_cursor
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
                }
            ],
        }
        if repeat_cursor:
            reply["nextCursor"] = supplemental
        return reply

    # When the CLI requests its live advertised inventory for an explicit instance.
    trace = []
    target = "Fixture@aaaa111122223333"
    async with live_mcp(app, trace, tool_page=wire_page) as port:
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
                "list",
                "--advertised",
            ],
        )

    # Then only completed pages produce an inventory, and each page uses the selected scope.
    assert result.exit_code == int(repeat_cursor), result.output
    payload = json.loads(result.stdout)
    assert pages == [(None, target), (supplemental, target)]
    assert "tools/call" not in trace
    if repeat_cursor:
        assert payload["code"] == "advertised_listing_incomplete"
        assert "tools" not in payload
    else:
        assert payload["scope"] == "selected_project"
        assert payload["requested_instance"] == target
        assert payload["total"] == 2
        assert [row["name"] for row in payload["tools"]] == ["managed_fixture", "custom_fixture"]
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

"""Compare CLI readiness with the real local inventory and command selector."""

import json
from unittest.mock import AsyncMock

import httpx
import pytest
from click.testing import CliRunner
from starlette.testclient import TestClient

from cli.main import cli
from cli.utils import connection
from core.config import config
from main import create_mcp_server
from transport.models import SessionDetails, SessionList
from transport.plugin_hub import PluginHub


@pytest.fixture
def selection_client(monkeypatch, prepared_tool_factory):
    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setattr(config, "local_auth_token", "inert-selection-token")
    from fastmcp.tools.base import Tool

    with pytest.MonkeyPatch.context() as patch:
        patch.setattr(Tool, "from_function", prepared_tool_factory)
        server = create_mcp_server(False)
    return TestClient(server.http_app(), headers={"X-Unity-MCP-Token": "inert-selection-token"})


@pytest.mark.parametrize("command", [["scene", "active"], ["raw", "fixture"], ["tool", "list"]])
def test_authenticated_healthy_server_without_editor_retains_bounded_cli_diagnosis(
    selection_client, monkeypatch, command
):
    # Given: an authenticated healthy server with no Editor and a real CLI/HTTP boundary.
    monkeypatch.setattr(PluginHub, "get_sessions", AsyncMock(return_value=SessionList(sessions={})))
    dispatch = AsyncMock()
    monkeypatch.setattr(PluginHub, "send_command", dispatch)
    requests = []
    token = "inert-selection-token"
    client_type = httpx.AsyncClient

    def respond(request):
        requests.append(request)
        response = selection_client.request(
            request.method,
            request.url.path,
            content=request.content,
            headers=dict(request.headers),
        )
        return httpx.Response(response.status_code, json=response.json())

    monkeypatch.setattr(connection, "read_local_auth_token", lambda *_: token)
    monkeypatch.setattr(
        connection.httpx,
        "AsyncClient",
        lambda **_: client_type(transport=httpx.MockTransport(respond)),
    )
    assert selection_client.get("/health").json()["status"] == "healthy"

    # When: a real authenticated command cannot select any Editor.
    result = CliRunner().invoke(cli, ["--no-project-context", "--format", "json", *command])

    # Then: a stable diagnosis survives, with no command dispatch or credential echo.
    assert result.exit_code == 1, result.output
    document = json.loads(result.stdout)
    assert document["success"] is False
    assert document["code"] == "no_unity_instances"
    assert document["dispatch"] == "not_dispatched"
    assert len(result.stdout) < 1000
    assert token not in result.output
    assert len(requests) == 1
    assert requests[0].headers["X-Unity-MCP-Token"] == token
    dispatch.assert_not_awaited()


@pytest.mark.parametrize(
    "catalog,selector,expected,default",
    [
        (catalog, selector, expected, None)
        for catalog, selector, expected in [
            ([], None, None),
            ([("Sample", "abcdef1234567890")], None, "session-1"),
            ([("Sample", "abcdef1234567890")], "", "session-1"),
            ([("Sample", "abcdef1234567890")], "Sample", "session-1"),
            ([("Sample", "abcdef1234567890")], "abcdef1234567890", "session-1"),
            ([("Sample", "abcdef1234567890")], "Sample@abcdef1234567890", "session-1"),
            ([("Sample", "abcdef1234567890")], "Other@abcdef1234567890", None),
            ([("Sample", "abcdef1234567890")], "@abcdef1234567890", None),
            ([("Sample", "abcdef1234567890")], "abcd", None),
            ([("Sample", "abcdef1234567890")], "Sample@abcd", None),
            ([("Sample", "abcdef1234567890")], "session-1", None),
            ([("Sample", "abcdef1234567890")], "Sample@", None),
            ([("Sample", "abcdef1234567890")], " Sample ", None),
            ([("Sample", "abcdef1234567890")], " abcdef1234567890 ", None),
            ([("Sample", "abcdef1234567890")], "Sample@missing", None),
            ([("Game@2026", "abcdef1234567890")], "Game@2026", None),
            ([("Game@2026", "abcdef1234567890")], "Game@2026@abcdef1234567890", "session-1"),
            ([("Sample", "aaaa"), ("Other", "bbbb")], None, None),
            ([("Sample", "aaaa"), ("Other", "bbbb")], "Other", "session-2"),
            ([("Sample", "aaaa"), ("Sample", "bbbb")], "Sample", None),
            ([("Sample", "aaaa"), ("Sample", "bbbb")], "Sample@bbbb", "session-2"),
            ([("bbbb", "aaaa"), ("Other", "bbbb")], "bbbb", "session-2"),
            ([("bbbb", "aaaa"), ("Other", "bbbb"), ("Third", "bbbb")], "bbbb", None),
            ([("Sample", "aaaa"), ("Other", "aaaa")], "aaaa", None),
            ([("Sample", "aaaa"), ("Other", "aaaa")], "Other@aaaa", None),
            ([("Sample", "aaaa"), ("Other", "aaaa")], "Other", "session-2"),
            ([("Other", "bbbb"), ("Other", "aaaa")], "Different@bbbb", None),
        ]
    ]
    + [
        ([("Sample", "aaaa")], None, None, "Offline@bbbb"),
        ([("Sample", "aaaa")], None, "session-1", "Sample@aaaa"),
        ([("Sample", "aaaa"), ("Other", "bbbb")], None, "session-2", "Other@bbbb"),
        ([("Sample", "aaaa"), ("Other", "bbbb")], None, None, "Offline@cccc"),
        ([("Sample", "aaaa"), ("Other", "bbbb")], "Sample@aaaa", "session-1", "Other@bbbb"),
    ],
)
def test_readiness_agrees_with_forwarded_local_command(
    selection_client, monkeypatch, catalog, selector, expected, default
):
    # Given real inventory serialization and a recorder at the Editor boundary.
    monkeypatch.setenv("UNITY_MCP_DEFAULT_INSTANCE", default or "")
    sessions = SessionList(
        sessions={
            f"session-{index}": SessionDetails(
                project=project, hash=identity, unity_version="6000", connected_at="now"
            )
            for index, (project, identity) in enumerate(catalog, start=1)
        }
    )
    monkeypatch.setattr(PluginHub, "get_sessions", AsyncMock(return_value=sessions))
    dispatch = AsyncMock(return_value={"success": True})
    monkeypatch.setattr(PluginHub, "send_command", dispatch)
    requests = []

    def respond(request):
        requests.append(request)
        response = selection_client.request(
            request.method,
            request.url.path,
            content=request.content,
            headers={"Content-Type": request.headers.get("Content-Type", "application/json")},
        )
        return httpx.Response(response.status_code, json=response.json())

    client_type = httpx.AsyncClient
    monkeypatch.setattr(
        connection.httpx,
        "AsyncClient",
        lambda **_: client_type(transport=httpx.MockTransport(respond)),
    )
    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    arguments = ["--no-project-context", "--format", "json"]
    if selector is not None:
        arguments += ["--instance", selector]

    # When Click runs readiness, then the same selection is forwarded by a raw command.
    ready = CliRunner().invoke(cli, [*arguments, "status", "--ready"])
    dispatch.assert_not_awaited()
    assert [request.url.path for request in requests] == ["/health", "/api/instances"]
    command = CliRunner().invoke(cli, [*arguments, "raw", "manage_scene", "{}"])

    # Then readiness agrees with the real selector and route, including CLI omission.
    forwarded = json.loads(requests[-1].content)
    assert requests[-1].url.path == "/api/command"
    assert forwarded.get("unity_instance") == (selector or None)
    assert command.exit_code == (0 if expected else 1), (command.exception, command.output)
    if expected:
        assert dispatch.await_args.args == (expected, "manage_scene", {})
    else:
        dispatch.assert_not_awaited()
    assert ready.exit_code == (0 if expected else 1), (ready.exception, ready.output)
    assert json.loads(ready.stdout)["target_ready"] is (expected is not None)


@pytest.mark.parametrize(
    "default,digest,present,ordinary,job",
    [
        ("deadbeef", "deadbeef", False, "neighbor", None),
        ("deadbeef", "deadbeef", True, "owner", "owner"),
        ("deadbeef" * 2, "deadbeef" * 2, True, "owner", "owner"),
        ("DEADBEEF", "deadbeef", True, "neighbor", "owner"),
        ("a" * 16, "a" * 16, False, None, None),
        ("a" * 16, "a" * 16, True, "owner", "owner"),
        ("Named", "deadbeef", True, "neighbor", "neighbor"),
        ("Owner@deadbeef", "deadbeef", True, "owner", "owner"),
    ],
)
def test_job_default_selection_matches_direct_reads_without_changing_ordinary_names(
    selection_client, monkeypatch, default, digest, present, ordinary, job
):
    from tests.test_source_freshness_contracts import current

    monkeypatch.setenv("UNITY_MCP_DEFAULT_INSTANCE", default)
    monkeypatch.delenv("UNITY_MCP_INSTANCE", raising=False)
    sessions = SessionList(
        sessions={
            "neighbor": SessionDetails(
                project=default, hash="b" * 16, unity_version="6", connected_at=""
            )
        }
    )
    if present:
        sessions.sessions["owner"] = SessionDetails(
            project="Owner", hash=digest, unity_version="6", connected_at=""
        )
    monkeypatch.setattr(PluginHub, "get_sessions", AsyncMock(return_value=sessions))
    sent = []

    async def dispatch(session, operation, params, **kwargs):
        sent.append((session, operation))
        if operation == "get_compile_job":
            return {"success": True, "source_freshness": {**current(), "test_job_identity": True}}
        if operation == "run_tests":
            return {"success": True, "data": {"job_id": params["mode"]["job_id"]}}
        if operation == "get_test_job":
            return {"success": True, "data": {"job_id": params["job_id"], "status": "succeeded"}}
        return {"success": True}

    def respond(request):
        response = selection_client.request(
            request.method,
            request.url.path,
            content=request.content,
            headers={"Content-Type": "application/json"},
        )
        return httpx.Response(response.status_code, json=response.json())

    monkeypatch.setattr(PluginHub, "send_command", dispatch)
    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(respond)),
    )

    def invoke(*args):
        sent.clear()
        return CliRunner().invoke(cli, ["--no-project-context", "--format", "json", *args])

    ready = invoke("status", "--ready")
    assert json.loads(ready.stdout)["target_ready"] is bool(ordinary), ready.output
    invoke("raw", "manage_scene", "{}")
    assert sent == ([(ordinary, "manage_scene")] if ordinary else [])
    # Exercise the waiting route without imposing a one-second latency target on the
    # in-process HTTP stack. Deadline behavior has separate clock-driven CLI tests.
    wait_seconds = "30"
    for wait in ("0", wait_seconds):
        result = invoke("editor", "poll-test", "d" * 32, "--wait", wait)
        assert sent == ([(job, "get_test_job")] if job else []), (wait, result.output)
        assert result.exit_code == (0 if job else 1), result.output
    result = invoke("editor", "tests", "--wait", wait_seconds)
    assert sent == (
        [(job, "get_compile_job"), (job, "run_tests"), (job, "get_test_job")] if job else []
    ), result.output
    assert result.exit_code == (0 if job else 1), result.output

    if present and default in ("deadbeef", "deadbeef" * 2):
        # The same legacy address must also survive a non-job import. Leave
        # the namesake online after the first probe loses its owner.
        for disconnect in (False, True):

            async def changed(session, operation, params, *, remove=disconnect, **kwargs):
                if operation == "get_compile_job" and not sent:
                    sent.append((session, operation))
                    if remove:
                        sessions.sessions.pop("owner")
                    return {"success": True, "source_freshness": {**current(), "status": "changed"}}
                return await dispatch(session, operation, params, **kwargs)

            monkeypatch.setattr(PluginHub, "send_command", changed)
            result = invoke(
                "--instance", "Owner@" + digest.upper(), "editor", "tests", "--wait", wait_seconds
            )
            expected = ["get_compile_job"]
            if not disconnect:
                expected.extend(["refresh_unity", "get_compile_job", "run_tests", "get_test_job"])
            assert sent == [("owner", operation) for operation in expected], result.output
            assert result.exit_code == int(disconnect), result.output

"""A success that denies starting tests is never a usable job acknowledgement."""

import json
from unittest.mock import AsyncMock

import httpx
import pytest
from click.testing import CliRunner

from cli.main import cli
from cli.utils import connection
from models.source_freshness import parse_freshness
from services import job_completion, source_freshness
from services.test_selectors import project_test_start
from services.tools import run_tests as starts
from tests.test_source_freshness_contracts import current

REFUSALS = [
    {"test_job_created": False},
    {"dispatch": "not_dispatched"},
    {"reason": "command_not_dispatched"},
]
FOREIGN = "f" * 32


def acknowledgement(requested, actual, marker):
    data = {"status": "running", **marker}
    if actual != "missing":
        data["job_id"] = requested if actual == "matching" else FOREIGN
    return {"success": True, "data": data}


def assert_recovery(reply, requested):
    assert reply["success"] is False
    assert reply["error"] == "test_start_not_confirmed"
    data = reply["data"]
    assert data["job_id"] == data["next_read"]["job_id"] == requested
    assert FOREIGN not in str(reply)
    assert not {"dispatch", "reason", "test_job_created"}.intersection(data)


@pytest.mark.parametrize("marker", REFUSALS)
def test_refusal_preserved_only_on_failure(marker):
    refusal = {"success": False, "error": "busy", "data": marker}
    assert project_test_start(refusal, "A") is refusal
    legacy = project_test_start(acknowledgement(None, "foreign", marker), None)
    assert legacy["success"] is False and legacy["data"] == {"ownership": "unavailable"}


@pytest.mark.asyncio
@pytest.mark.parametrize("marker", REFUSALS)
@pytest.mark.parametrize("actual", ["matching", "foreign", "missing"])
async def test_mcp_never_waits_on_contradictory_start(monkeypatch, marker, actual):
    source = parse_freshness({**current(), "test_job_identity": True})
    monkeypatch.setattr(source_freshness, "ensure_source_freshness", AsyncMock(return_value=source))
    monkeypatch.setattr(starts, "preflight", AsyncMock(return_value=None))
    monkeypatch.setattr(starts, "get_unity_instance_from_context", AsyncMock(return_value="Editor"))
    monkeypatch.setattr(job_completion, "prepare_wait", AsyncMock(return_value=None))
    wait = AsyncMock()
    monkeypatch.setattr(job_completion, "complete_job", wait)
    requested = []

    async def dispatch(_, instance, command, params, **options):
        assert command == "run_tests"
        requested.append(params["mode"]["job_id"])
        return acknowledgement(requested[-1], actual, marker)

    monkeypatch.setattr(starts.unity_transport, "send_with_unity_instance", dispatch)
    reply = await starts.run_tests(object(), wait_timeout=5)
    wait.assert_not_awaited()
    assert len(requested) == 1
    assert_recovery(reply.model_dump(), requested[0])


@pytest.mark.parametrize("marker", REFUSALS)
@pytest.mark.parametrize("actual", ["matching", "foreign", "missing"])
def test_cli_never_polls_contradictory_start(monkeypatch, marker, actual):
    commands = []
    requested = []

    def respond(request):
        body = json.loads(request.content)
        commands.append(body["type"])
        if body["type"] == "get_compile_job":
            reply = {"success": True, "source_freshness": {**current(), "test_job_identity": True}}
        elif body["type"] == "run_tests":
            requested.append(body["params"]["mode"]["job_id"])
            reply = acknowledgement(requested[-1], actual, marker)
        else:
            reply = {"success": False, "error": "unexpected poll"}
        return httpx.Response(200, json=reply)

    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(respond)),
    )
    args = ["--format", "json", "--no-project-context", "--instance", "a" * 16]
    result = CliRunner().invoke(cli, [*args, "editor", "tests", "--wait", "5"])
    assert commands == ["get_compile_job", "run_tests"], result.output
    assert result.exit_code == 1, result.output
    assert_recovery(json.loads(result.output), requested[0])

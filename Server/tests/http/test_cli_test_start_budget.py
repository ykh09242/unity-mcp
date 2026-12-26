"""Exercise the CLI HTTP client, REST admission and Hub with an inert Editor."""

import json
import math
import time

import httpx
import pytest

from cli.utils import connection, source_freshness
from cli.utils.config import CLIConfig
from tests.http.test_local_project_context import A_HASH, environment, hub_environment  # noqa: F401
from tests.test_source_freshness_contracts import current
from transport.command_budget import http_request_budget


@pytest.mark.asyncio
@pytest.mark.parametrize("guarded", [False, True])
@pytest.mark.parametrize(
    "timeout,elapsed,legacy,explicit_token",
    [
        (600, 60, False, False),
        (600, 60, True, True),
        (600, 60, False, True),
        (600, 350, False, False),
        (300, 0, False, False),
        (5, 0, False, False),
    ],
)
async def test_test_start_forwards_only_the_remaining_long_wait_to_unity(
    environment, monkeypatch, guarded, timeout, elapsed, legacy, explicit_token
):
    _, _, peer, other, server = environment
    requests = []
    deadlines = []

    async def respond():
        request = http_request_budget.get()
        # Subtracting the start from a rounded deadline can move an exact 300 s by one ULP.
        deadlines.append((request.started_at, request.budget.expires_at, request.scope.when()))
        frame = peer.executes[-1]
        if frame["name"] == "get_compile_job":
            peer.reply = (
                {"success": True, "data": {}}
                if legacy
                else {"success": True, "source_freshness": {**current(), "test_job_identity": True}}
            )
        else:
            job_id = "legacy-job" if legacy else frame["params"]["mode"]["job_id"]
            peer.reply = {"success": True, "data": {"job_id": job_id}}

    async def forward(request):
        body = json.loads(request.content)
        requests.append((request.url.path, body, request.extensions["timeout"]["read"]))
        response = await server.post(request.url.path, json=body)
        monkeypatch.setattr(source_freshness, "monotonic", lambda: time.monotonic() + elapsed)
        return response

    peer.before_reply = respond
    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(forward)),
    )
    config = CLIConfig(
        timeout=timeout, unity_instance=A_HASH, expected_project_root=peer.root if guarded else None
    )
    params = {"mode": "EditMode"}
    if explicit_token:
        params["source_token"] = current()["source_token"]
    result = await connection.send_command("run_tests", params, config)
    assert result["success"] and not other.executes
    assert [body["type"] for _, body, _ in requests] == ["get_compile_job", "run_tests"]
    assert [frame["name"] for frame in peer.executes] == (
        ["get_compile_job"] * (2 if legacy else 1) + ["run_tests"]
    )
    for (path, body, seconds), index in zip(requests, (0, -1)):
        assert path == ("/api/context-command" if guarded else "/api/command")
        assert seconds == pytest.approx(timeout if index == 0 else timeout - elapsed, abs=2)
        started_at, expires_at, scope_deadline = deadlines[index]
        if seconds > 300:
            assert body["params"]["timeout_seconds"] == seconds
            assert expires_at == scope_deadline == started_at + (seconds + 5)
            assert peer.executes[index]["timeout"] == seconds
        else:
            assert "timeout_seconds" not in body["params"]
            assert expires_at == scope_deadline == started_at + 300
            assert peer.executes[index]["timeout"] == 300
    if legacy:
        assert 500 < peer.executes[1]["timeout"] <= requests[1][2]
    assert "timeout_seconds" not in params


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "command,timeout,explicit,forward_timeout",
    [
        ("get_compile_job", None, {}, False),
        ("get_compile_job", 0.25, {}, False),
        ("get_compile_job", math.nextafter(300, 0), {}, False),
        ("get_compile_job", 300, {}, False),
        ("get_compile_job", math.nextafter(300, math.inf), {}, True),
        ("get_compile_job", 600, {"timeoutSeconds": 7}, False),
        ("get_compile_job", 600, {"timeout_seconds": 7}, False),
        ("read_console", 600, {}, False),
    ],
)
async def test_only_long_compile_waits_without_explicit_native_timeouts_are_forwarded(
    monkeypatch, command, timeout, explicit, forward_timeout
):
    sent = []

    def forward(request):
        sent.append((json.loads(request.content)["params"], request.extensions["timeout"]["read"]))
        return httpx.Response(200, json={"success": True, "data": {}})

    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(forward)),
    )
    config = CLIConfig(timeout=600, unity_instance=A_HASH)
    await connection.send_command(command, dict(explicit), config, timeout=timeout)
    expected = {"timeout_seconds": timeout} if forward_timeout else explicit
    assert sent == [(expected, timeout or 600)]

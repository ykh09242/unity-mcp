"""Inspect only possible caller-supplied reads after a lost executing batch."""

import asyncio
import json

import httpx
import pytest

from cli.utils import connection
from cli.utils.config import CLIConfig
from tests.http.test_cli_test_target import HEADER, JOB, request_and_reply
from tests.http.test_local_project_context import (
    A_HASH,
    B_HASH,
    Peer,
    environment,  # noqa: F401
    hub_environment,  # noqa: F401
)
from tests.test_batch_settlement import start
from transport.command_budget import http_request_budget


@pytest.mark.asyncio
@pytest.mark.parametrize("command", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("guarded", [True, False])
@pytest.mark.parametrize("loss", ["json", "status", "timeout", "shape"])
async def test_reads_keep_the_accepting_instance_after_delivery_loss(
    environment, monkeypatch, command, guarded, loss
):
    hub, _, a, b, server = environment
    await b.endpoint.on_disconnect(b.websocket, 1000)
    params, _ = request_and_reply(command, {})
    params["commands"].extend(
        [
            {"tool": "refresh_unity", "params": {"compile": "request", "compile_id": "c" * 32}},
            {"tool": "refresh_unity", "params": {"compile": "request"}},
            {"tool": "run_tests", "params": {"mode": "EditMode"}},
            {"tool": "run_tests", "params": {"clear_stuck": "TRUE", **start(JOB)["params"]}},
            {"tool": "run_tests", "params": {"mode": {"job_id": "invalid"}}},
        ]
    )
    if loss == "timeout":

        async def expire():
            http_request_budget.get().scope.reschedule(asyncio.get_running_loop().time())
            await asyncio.Event().wait()

        a.before_reply = expire

    async def forward(request):
        response = await server.post(request.url.path, json=json.loads(request.content))
        assert response.headers[HEADER] == A_HASH
        headers = {HEADER: A_HASH}
        if loss == "status":
            return httpx.Response(502, json={"success": False}, headers=headers)
        if loss != "timeout":
            return httpx.Response(200, content=b"{" if loss == "json" else b"[]", headers=headers)
        return response

    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(forward)),
    )
    config = (
        CLIConfig(unity_instance=A_HASH, expected_project_root=str(a.root))
        if guarded
        else CLIConfig(unity_instance="Same")
    )
    try:
        response = await connection.send_command(command, params, config)
    except connection.UnityCommandError as exc:
        response = exc.response
    assert [frame["name"] for frame in a.executes] == [command]
    assert response["success"] is False
    data = response["data"]
    assert data["reason"] == "outcome_unknown" and data["unity_instance"] == A_HASH
    assert (
        not {"attemptedCount", "results", "outcomes", "callSuccessCount", "callFailureCount"}
        & data.keys()
    )
    reads = data["possible_reads"]
    assert reads == [
        {"index": 0, "tool": "get_test_job", "job_id": JOB},
        {"index": 2, "tool": "get_compile_job", "compile_id": "c" * 32},
    ]

    await a.endpoint.on_disconnect(a.websocket, 1000)
    neighbor = await Peer(hub, b.root, B_HASH).register(project_name=A_HASH)
    for online in (False, True):
        if online:
            original = await Peer(hub, a.root, A_HASH).register(project_name="Returned")
        for read in reads:
            lookup = {
                "type": read["tool"],
                "params": {k: v for k, v in read.items() if k.endswith("_id")},
                "unity_instance": data["unity_instance"],
            }
            reply = await server.post("/api/command", json=lookup)
            assert reply.status_code == (200 if online else 404)
        assert not neighbor.executes
    assert [f["name"] for f in original.executes] == ["get_test_job", "get_compile_job"]


@pytest.mark.asyncio
@pytest.mark.parametrize("case", ["missing", "conflicting", "refused", "malformed"])
async def test_lost_batch_does_not_redirect_or_invent_a_read(monkeypatch, case):
    params, _ = request_and_reply("batch_execute", {})
    headers = {HEADER: B_HASH} if case != "missing" else {}
    selector = A_HASH if case == "conflicting" else "Same"
    if case == "malformed":
        headers[HEADER] = "Same@" + A_HASH

    def respond(request):
        if case == "refused":
            body = {"success": False, "data": {"dispatch": "not_dispatched"}}
            return httpx.Response(503, json=body, headers=headers)
        return httpx.Response(502, json={"success": False}, headers=headers)

    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(respond)),
    )
    with pytest.raises(connection.UnityCommandError) as error:
        await connection.send_command("batch_execute", params, CLIConfig(unity_instance=selector))
    data = error.value.response["data"]
    if case == "conflicting":
        assert data["unity_instance"] == A_HASH
        assert data["possible_reads"] == [{"index": 0, "tool": "get_test_job", "job_id": JOB}]
    else:
        assert "possible_reads" not in data and "unity_instance" not in data
        if case == "refused":
            assert data["dispatch"] == "not_dispatched"

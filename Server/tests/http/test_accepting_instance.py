"""REST recovery addresses must survive a lost reply on the selected connection."""

import asyncio
from unittest.mock import AsyncMock

import pytest

from tests.http.test_cli_test_target import HEADER, request_and_reply
from tests.http.test_local_project_context import (
    A_HASH,
    environment,  # noqa: F401
    hub_environment,  # noqa: F401
    payload,
)
from transport.command_budget import http_request_budget


@pytest.mark.asyncio
@pytest.mark.parametrize("guarded", [False, True])
@pytest.mark.parametrize("command", ["batch_execute", "batch_apply_preview", "refresh_unity"])
@pytest.mark.parametrize("outcome", ["delivered", "timeout", "unsent", "refused"])
async def test_command_owner_survives_dispatch_only(
    environment, guarded, command, outcome, monkeypatch
):
    _, _, a, b, server = environment
    monkeypatch.setenv("UNITY_MCP_DEFAULT_INSTANCE", A_HASH)
    if command == "refresh_unity":
        params = {"compile": "request", "compile_id": "c" * 32}
    else:
        params, _ = request_and_reply(command, {})
    body = payload(a.root, command=command, params=params)
    if not guarded:
        body.pop("expected_project")
        body.pop("unity_instance")

    async def interrupt():
        http_request_budget.get().scope.reschedule(asyncio.get_running_loop().time())
        await asyncio.Event().wait()

    if outcome in {"unsent", "refused"}:
        from transport.plugin_hub import PluginHub

        async def stall_before_send(*args, **kwargs):
            await interrupt()

        if outcome == "refused":
            monkeypatch.setattr(
                PluginHub, "_admit_command_response", AsyncMock(side_effect=TimeoutError)
            )
        else:
            monkeypatch.setattr(PluginHub, "send_command", stall_before_send)
    elif outcome == "timeout":
        a.before_reply = interrupt

    response = await server.post("/api/context-command" if guarded else "/api/command", json=body)
    assert not b.executes
    if outcome in {"unsent", "refused"}:
        assert not a.executes and HEADER not in response.headers
        assert response.json()["data"]["reason"] == "command_deadline_exceeded"
    else:
        assert [frame["name"] for frame in a.executes] == [command]
        if outcome == "timeout":
            assert response.json()["data"]["reason"] == "outcome_unknown"
        assert response.headers[HEADER] == A_HASH

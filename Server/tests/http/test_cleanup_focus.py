"""Local REST cleanup retires delayed active reads on the selected Editor."""

import pytest

from tests.http.test_local_project_context import environment, hub_environment, payload  # noqa: F401
from tests.test_test_job_focus_policy import cleanup_command, delayed_first_read, policy  # noqa: F401


@pytest.mark.asyncio
@pytest.mark.parametrize("pressure", [None, "expired", "full"])
@pytest.mark.parametrize("route", ["/api/command", "/api/context-command"])
@pytest.mark.parametrize("operation", ["run_tests", "batch_execute", "batch_apply_preview"])
async def test_cleanup_blocks_old_focus_after_rest_dispatch(
    policy, environment, monkeypatch, route, operation, pressure
):
    _, _, a, b, client = environment
    params, a.reply = cleanup_command(operation, " TrUe ")
    request = payload(a.root, a.project_hash, operation, params)
    if route == "/api/command":
        request.pop("expected_project")
    async with delayed_first_read(monkeypatch, f"Same@{a.project_hash}", pressure=pressure):
        response = (await client.post(route, json=request)).json()
        assert response["success"] is True, response
    assert [frame["name"] for frame in a.executes] == [operation] and not b.executes
    policy.assert_not_awaited()

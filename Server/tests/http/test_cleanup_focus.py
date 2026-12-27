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


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["/api/command", "/api/context-command"])
@pytest.mark.parametrize("operation", ["run_tests", "batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize(
    "marker", [{"dispatch": "unknown"}, {"_mcp_status": "pending"}, {"isError": True}, {}]
)
async def test_cleanup_dispatch_agrees_with_focus_retirement(
    policy, environment, monkeypatch, route, operation, marker
):
    _, _, a, _, client = environment
    params, a.reply = cleanup_command(operation, True)
    if operation == "run_tests":
        a.reply = {"status": "success", "result": a.reply, **marker}
    else:
        a.reply["data"]["results"][0].update(marker)
    request = payload(a.root, a.project_hash, operation, params)
    if route == "/api/command":
        request.pop("expected_project")
    async with delayed_first_read(monkeypatch, f"Same@{a.project_hash}", pressure="expired"):
        response = (await client.post(route, json=request)).json()
        assert response.get("result", response)["success"] is (not marker), response
    assert policy.await_count == int(bool(marker))


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["/api/command", "/api/context-command"])
@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("change", ["tool", "state", "missing", "truncated", "index"])
async def test_unconfirmed_cleanup_does_not_retire_delayed_read(
    policy, environment, monkeypatch, route, operation, change
):
    _, _, a, _, client = environment
    params, a.reply = cleanup_command(operation, True)
    data = a.reply["data"]
    outcome = data["outcomes"][0]
    if change == "tool":
        outcome["tool"] = "get_test_job"
    elif change == "state":
        del outcome["state"]
    elif change == "truncated":
        outcome["toolTruncated"] = True
    elif change == "index":
        outcome["index"] = False
    else:
        data["results"].clear()
    request = payload(a.root, a.project_hash, operation, params)
    if route == "/api/command":
        request.pop("expected_project")
    async with delayed_first_read(monkeypatch, f"Same@{a.project_hash}", pressure="expired"):
        response = (await client.post(route, json=request)).json()
    assert (response.get("result", response)["success"], policy.await_count) == (False, 1)

"""The scorer distinguishes transport errors, wrong targets and changed Editor state."""

from contextlib import asynccontextmanager
import json

from fastmcp import Context, FastMCP
from mcp import Client
import pytest

from tools.experiments.read_reconnect_cohort import run_cohort, sealed_requests


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("fault", "completed", "failed", "attempts"),
    [("none", 2, 0, 14), ("reject", 1, 1, 13), ("misroute", 1, 0, 13), ("changed", 1, 0, 13)],
)
async def test_sdk_read_counts_and_reconnect_verdict(fault, completed, failed, attempts):
    server = FastMCP("read-reconnect-observation-fixture")
    connections = 0
    observed = []
    targets = ["First@aa", "Second@bb"]
    scenes = ["Entry", "Vault"]

    @server.resource("mcpforunity://tool-groups")
    def groups() -> dict:
        observed.append("groups")
        return {"profile": "core"}

    @server.resource("mcpforunity://instances")
    def inventory() -> dict:
        observed.append("inventory")
        return {"success": True, "instances": [{"id": target} for target in targets]}

    @server.resource("mcpforunity://editor/state")
    def state(ctx: Context) -> dict:
        instance = ctx.request_context.meta["unity_instance"]
        observed.append(instance)
        inject = connections == 3 and instance == targets[1]
        if inject and fault == "reject":
            raise ValueError("Rejected fixture read")
        if inject and fault == "misroute":
            instance = targets[0]
        name = scenes[targets.index(instance)]
        return {
            "success": True,
            "data": {
                "unity": {"instance_id": instance},
                "editor": {
                    "active_scene": {"name": name, "path": f"Assets/{name}.unity"},
                    "play_mode": {
                        "is_playing": inject and fault == "changed",
                        "is_paused": False,
                        "is_changing": False,
                    },
                },
                "staleness": {"is_stale": False},
            },
        }

    @asynccontextmanager
    async def connect(mode):
        nonlocal connections
        connections += 1
        async with Client(server._mcp_server, mode=mode, cache=None) as client:
            yield client

    receipt = await run_cohort(connect, "core", ["auto"], targets, scenes)
    assert connections == 3
    assert receipt["cases_completed"] == completed
    assert receipt["failed_resource_reads"] == failed
    assert receipt["resource_read_attempts"] == len(observed) == attempts
    assert receipt["cases"][0]["completed"]
    assert receipt["cases"][1]["completed"] is (fault == "none")


def test_seal_covers_wording_and_connection_schedule(tmp_path):
    original = sealed_requests()
    original[1]["connections"] = [original[1]["connections"][0]]
    changed = tmp_path / "cases.json"
    changed.write_text(json.dumps(original), encoding="utf-8")
    with pytest.raises(ValueError, match="Sealed"):
        sealed_requests(changed)

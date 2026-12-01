"""Score frozen observation requests on fresh official SDK client connections."""

import hashlib
import json
from pathlib import Path

MODERN_VERSION = "2026-07-28"
LEGACY_VERSION = "2025-11-25"
CASES = Path(__file__).with_name("read_reconnect_requests.json")
SEAL = "9ce9b7480f5233c78ffb7f7881651822dd2341aad5ec49cd36af3bcde6ddbebc"


class ObservationMismatch(ValueError):
    """An expected benchmark assertion safe to include in a public receipt."""


def sealed_requests(path=CASES):
    cases = json.loads(path.read_bytes())
    canonical = json.dumps(cases, sort_keys=True, separators=(",", ":")).encode()
    if hashlib.sha256(canonical).hexdigest() != SEAL:
        raise ValueError("Sealed read/reconnect requests or connection schedule changed")
    return cases


async def direct_read(client, connection, uri, instance=None):
    """Record an uncached resources/read attempt even if it never returns usable content."""
    attempt = {"uri": uri, "instance": instance, "succeeded": False}
    connection["reads"].append(attempt)
    result = await client.read_resource(
        uri, meta={"unity_instance": instance} if instance else None, cache_mode="refresh"
    )
    value = json.loads(result.contents[0].text)
    if not isinstance(value, dict) or value.get("success") is False:
        raise ObservationMismatch(f"Unsuccessful resource response from {uri}")
    attempt["succeeded"] = True
    return value


def observe(state, instance, expected_scene):
    data = state["data"]
    editor = data["editor"]
    scene = editor["active_scene"]
    play = editor["play_mode"]
    if (
        state.get("success") is not True
        or data["unity"]["instance_id"] != instance
        or scene["name"] != expected_scene
        or not isinstance(scene.get("path"), str)
        or not scene["path"].endswith(".unity")
        or data["staleness"]["is_stale"] is not False
        or play["is_changing"] is not False
        or any(type(play[key]) is not bool for key in ("is_playing", "is_paused"))
    ):
        raise ObservationMismatch("Selected Editor identity, scene or stable Play Mode unverified")
    return {
        "instance": data["unity"]["instance_id"],
        "scene": scene["name"],
        "scene_path": scene["path"],
        "is_playing": play["is_playing"],
        "is_paused": play["is_paused"],
    }


async def run_cohort(connect, profile, modes, instances, expected_scenes):
    """Each sealed case owns its connection(s), comparison baseline and attempted-read log."""
    if (
        len(instances) != 2
        or len(set(instances)) != 2
        or len(expected_scenes) != 2
        or len(set(expected_scenes)) != 2
        or not all((*instances, *expected_scenes))
    ):
        raise ValueError("Supply two distinct Editor IDs and two distinct expected scene names")
    targets = dict(zip(("first", "second"), zip(instances, expected_scenes)))
    rows = []
    for case in sealed_requests():
        for mode in modes:
            row = {"id": case["id"], "mode": mode, "connections": [], "completed": False}
            rows.append(row)
            baseline = {}
            try:
                for order in case["connections"]:
                    connection = {
                        "protocol": None,
                        "profile": None,
                        "reads": [],
                        "observations": [],
                    }
                    row["connections"].append(connection)
                    async with connect(mode) as client:
                        connection["protocol"] = client.protocol_version
                        expected_protocol = MODERN_VERSION if mode == "auto" else LEGACY_VERSION
                        if client.protocol_version != expected_protocol:
                            raise ObservationMismatch("Unexpected negotiated protocol")
                        groups = await direct_read(client, connection, "mcpforunity://tool-groups")
                        connection["profile"] = groups["profile"]
                        if groups["profile"] != profile:
                            raise ObservationMismatch("Unexpected catalog profile")
                        inventory = await direct_read(client, connection, "mcpforunity://instances")
                        if not set(instances) <= {item["id"] for item in inventory["instances"]}:
                            raise ObservationMismatch("Expected Editor missing from inventory")
                        for slot in order:
                            instance, scene = targets[slot]
                            state = await direct_read(
                                client, connection, "mcpforunity://editor/state", instance
                            )
                            observation = observe(state, instance, scene)
                            connection["observations"].append(observation)
                            if observation != baseline.setdefault(slot, observation):
                                raise ObservationMismatch(
                                    "Editor scene or Play Mode changed between reads"
                                )
                row["completed"] = True
            except Exception as error:
                # SDK exceptions can include raw server responses. Retain only bounded evidence.
                row["failure"] = (
                    str(error) if isinstance(error, ObservationMismatch) else type(error).__name__
                )
    reads = [read for row in rows for conn in row["connections"] for read in conn["reads"]]
    return {
        "schema": "unity-mcp/read-reconnect-cohort@1",
        "actor": "deterministic official MCP Python SDK",
        "request_set_sha256": SEAL,
        "expected_profile": profile,
        "cases_completed": sum(row["completed"] for row in rows),
        "cases_assigned": len(rows),
        "resource_read_attempts": len(reads),
        "failed_resource_reads": sum(not read["succeeded"] for read in reads),
        "cases": rows,
    }

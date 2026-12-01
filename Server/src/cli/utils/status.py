"""Explicit discovery readiness, separate from the compatible health-only status."""

import asyncio
from typing import Literal, NotRequired, TypedDict


from cli.utils import connection
from cli.utils.config import CLIConfig
from transport.local_project_context import project_root_digest

JsonValue = None | bool | int | float | str | list["JsonValue"] | dict[str, "JsonValue"]


class ReadinessResult(TypedDict):
    success: bool
    server_reachable: bool
    authentication: Literal["accepted", "rejected", "unknown"]
    instance_discovery: bool
    target_ready: bool
    host: str
    port: int
    instances: list[dict[str, JsonValue]]
    error: str
    code: NotRequired[str]


async def _readiness(config: CLIConfig) -> ReadinessResult:
    result: ReadinessResult = {
        "success": False,
        "server_reachable": await connection.check_connection(config),
        "authentication": "unknown",
        "instance_discovery": False,
        "target_ready": False,
        "host": config.host,
        "port": config.port,
        "instances": [],
        "error": "Server health check failed.",
    }
    if not result["server_reachable"]:
        return result
    guarded = config.expected_project_root is not None
    valid_guard = not guarded or connection.valid_project_target(config)
    probe = {"unity_instance": config.unity_instance or None}
    if guarded and valid_guard:
        digest = project_root_digest(config.expected_project_root)
        valid_guard = digest is not None
        probe["expected_project_root_sha256"] = digest
    try:
        inventory = await connection.list_unity_instances(
            config, target=probe if valid_guard else None
        )
    except connection.InventoryError as error:
        result["code"] = error.code
        result["error"] = str(error)
        if error.reason == "instance_authentication_rejected":
            result["authentication"] = "rejected"
        elif error.code == "invalid_instance_inventory":
            result["authentication"] = "accepted"
        return result
    result["authentication"] = "accepted"
    result["instances"] = inventory["instances"]
    result["instance_discovery"] = True
    if not valid_guard:
        result["error"] = (
            "Project context requires a local server and a complete explicit instance hash."
        )
    elif "target_ready" not in inventory:
        result["error"] = "Server could not confirm target selection; update the selected server."
    else:
        result["target_ready"] = inventory["target_ready"]
        result["success"] = result["target_ready"]
        result["error"] = (
            ""
            if result["success"]
            else "No Unity target satisfies the current instance and project selection."
        )
    return result


def run_readiness(config: CLIConfig) -> ReadinessResult:
    """Check health, authenticated discovery and target availability without dispatching work."""
    return asyncio.run(_readiness(config))

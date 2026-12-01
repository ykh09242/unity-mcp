"""Explicit discovery readiness, separate from the compatible health-only status."""

import asyncio
from typing import Literal, TypedDict

import httpx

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
    result["error"] = "Instance discovery failed; verify the server and authentication."
    try:
        async with connection._http_client(config) as client:
            url = connection._server_url(config, "/api/instances")
            options = {
                "headers": connection._auth_headers(config),
                "timeout": min(config.timeout, 10),
            }
            guarded = config.expected_project_root is not None
            valid_guard = not guarded or connection.valid_project_target(config)
            probe = {"unity_instance": config.unity_instance or None}
            if guarded and valid_guard:
                digest = project_root_digest(config.expected_project_root)
                valid_guard = digest is not None
                probe["expected_project_root_sha256"] = digest
            if valid_guard:
                response = await client.post(url, json=probe, **options)
            if not valid_guard or response.status_code in (404, 405):
                # Older servers expose inventory but cannot confirm their selection policy.
                response = await client.get(url, **options)
                confirmed = False
            else:
                confirmed = True
        if response.status_code in (401, 403):
            result["authentication"] = "rejected"
            result["error"] = "Authentication rejected; verify the selected server credentials."
            return result
        response.raise_for_status()
        result["authentication"] = "accepted"
        payload = response.json()
        instances = payload.get("instances") if isinstance(payload, dict) else None
        if not isinstance(instances, list) or any(
            not isinstance(row, dict) or not isinstance(row.get("hash"), str) or not row["hash"]
            for row in instances
        ):
            result["error"] = "Instance discovery returned an invalid inventory."
            return result
        result["instances"] = instances
        result["instance_discovery"] = True
        if not valid_guard:
            result["error"] = (
                "Project context requires a local server and a complete explicit instance hash."
            )
            return result
        if not confirmed or type(payload.get("target_ready")) is not bool:
            result["error"] = (
                "Server could not confirm target selection; update the selected server."
            )
            return result
        result["target_ready"] = payload["target_ready"]
        result["success"] = result["target_ready"]
        result["error"] = (
            ""
            if result["success"]
            else "No Unity target satisfies the current instance and project selection."
        )
    except (connection.UnityConnectionError, httpx.HTTPError, ValueError, OSError):
        # Do not echo response bodies, authentication material or rejected selectors.
        pass
    return result


def run_readiness(config: CLIConfig) -> ReadinessResult:
    """Check health, authenticated discovery and target availability without dispatching work."""
    return asyncio.run(_readiness(config))

"""Continuation hints for resources described by the offline CLI catalog."""

from cli.utils.config import CLIConfig
from cli.utils.followup import followup_command
from services.registry.action_catalog import RESOURCE_TEMPLATE_EXPANSION


def add_resource_guidance(result: dict, config: CLIConfig) -> None:
    """Attach native MCP requests and local skill commands to the catalog's resource rows."""
    rows = [
        row
        for key in ("resources", "resource_templates", "skills", "routes", "operations")
        if isinstance(result.get(key), list)
        for row in result[key]
    ]
    rows.extend(result.get("no_match", {}).get("alternatives", ()))
    for group in result.get("route_groups", ()):
        rows.extend((group["representative"], *group["alternatives"]))

    for row in rows:
        template, uri = row.get("uri_template"), row.get("uri")
        if uri and uri.startswith("skill://"):
            row["read_command"] = followup_command(config, ["tool", "read-skill", uri])
            continue
        if not (template or uri):
            continue
        params = {"uri": uri} if uri else {}
        if config.unity_instance:
            params["_meta"] = {"unity_instance": config.unity_instance}
        call = {"method": "resources/read", "params": params}
        if template:
            row["native_read_after_expansion"] = {**call, "set_param": "uri"}
            row["read_guidance"] = RESOURCE_TEMPLATE_EXPANSION
        else:
            row["read_call"] = call
        row["read_target"] = {"host": config.host, "port": config.port}
        if not config.unity_instance:
            select = "For an Editor-scoped read, choose an observed Name@hash in params._meta.unity_instance."
            row["read_guidance"] = " ".join(filter(None, (row.get("read_guidance"), select)))
        if config.expected_project_root is not None:
            row["read_target"]["expected_project_root"] = config.expected_project_root
            guard = "Confirm the target's project root before reading; the CLI project guard is not applied by MCP."
            row["read_guidance"] = " ".join(filter(None, (row.get("read_guidance"), guard)))

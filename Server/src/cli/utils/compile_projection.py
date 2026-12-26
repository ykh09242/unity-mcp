"""Recognize native compile requests and expose shared refresh projection to the CLI."""

from cli.utils.project_context import exact_hash
from services.compile_projection import (
    bind_compile_envelope as bind_compile_target,
    compile_editor_target,
    compile_targets_agree,
    project_compile_response as _project,
)
from models.unity_response import result_delivery_uncertain


def project_compile_response(result, params, instance, *, uncertain=False):
    """Older servers can prove an owner only in a consistent acknowledgement."""
    if (
        not exact_hash(instance)
        and not uncertain
        and result.get("success") is True
        and not result_delivery_uncertain(result.get("data"))
        and compile_targets_agree(instance, result)
        and (target := compile_editor_target(result))
    ):
        instance = target["instance"]
    projected = _project(result, params, instance, uncertain=uncertain)
    data = projected.get("data")
    if isinstance(data, dict) and not exact_hash(instance) and "follow_up" in data:
        data["follow_up"] = {"action": "inspect_original_editor"}
    return projected


def displayed_compile_target(data, compile_id, requested):
    """Retain the locally projected address when refreshing the displayed verdict."""
    if exact_hash(requested):
        return requested
    arguments = data.get("follow_up", {}).get("next_call", {}).get("arguments", {})
    instance = arguments.get("unity_instance")
    if arguments.get("compile_id") == compile_id and exact_hash(instance):
        return instance
    return None


def is_compile_request(command: str, params: dict) -> bool:
    """Match RefreshUnity.ReadOption without trimming or coercing invalid values."""
    mode = params.get("compile")
    return (
        command.lower() == "refresh_unity" and isinstance(mode, str) and mode.lower() == "request"
    )

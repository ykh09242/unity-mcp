"""Recognize native compile requests and expose shared refresh projection to the CLI."""

from cli.utils.project_context import exact_hash
from services.compile_projection import (
    bind_compile_envelope as bind_compile_target,
    compile_editor_target,
    compile_targets_agree,
    project_compile_response as _project,
)


def project_compile_response(result, params, instance, *envelopes, uncertain=False):
    """Older servers can prove an owner only in a consistent acknowledgement."""
    projected = _project(result, params, instance, *envelopes, uncertain=uncertain)
    data = projected.get("data")
    if exact_hash(instance) or not isinstance(data, dict) or "follow_up" not in data:
        return projected
    # A batch member can retain a native status wrapper. Only strengthen its
    # address after checking the final dispatch verdict and all enclosing targets.
    follow_up = data["follow_up"]
    if (
        not uncertain
        and projected.get("success", projected.get("status") == "success") is True
        and compile_targets_agree(instance, result, *envelopes)
        and (target := compile_editor_target(result))
    ):
        if "next_call" in follow_up:
            follow_up["next_call"]["arguments"]["unity_instance"] = target["instance"]
    else:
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

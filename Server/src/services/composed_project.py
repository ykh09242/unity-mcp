"""Admit a composed action against the local Editor registration used by its native calls."""

from pydantic import ValidationError

from core.config import config
from transport.command_resume import CAPABILITY as RESUME_CAPABILITY
from transport.local_project_context import (
    InventoryTarget,
    LocalProjectContext,
    full_hash,
    local_project_context,
    project_root_digest,
)


async def execute_composed(service, ctx, action, options):
    if not isinstance(options, dict) or "expected_project" not in options:
        return await service.execute(ctx, action, options)

    from transport.plugin_hub import PluginHub

    guard = LocalProjectContext()
    if config.transport_mode != "http" or config.http_remote_hosted:
        return guard.refuse("project_context_unavailable")
    options = options.copy()
    try:
        expectation = InventoryTarget.model_validate(options.pop("expected_project"))
    except ValidationError:
        return guard.refuse("project_context_invalid")
    requested = expectation.unity_instance or ""
    project_hash = full_hash(requested)
    if project_hash is None or expectation.expected_project_root_sha256 is None:
        return guard.refuse("project_context_invalid")
    selected = await ctx.get_state("unity_instance")
    session_id = await ctx.get_state("unity_session_id")
    captured = await PluginHub.capture_local_project_context(
        guard, project_hash, expectation.expected_project_root_sha256
    )
    if captured is None:
        return guard.refuse(guard.refusal or "project_context_unavailable")
    sid, session = captured
    if (
        sid != session_id
        or selected != f"{session.project}@{session.hash}"
        or "@" in requested
        and requested.rpartition("@")[0] != session.project
        or guard.selection.user_id is not None
    ):
        return guard.refuse("project_context_mismatch")
    token = local_project_context.set(guard)
    try:
        return await service.execute(ctx, action, options)
    finally:
        local_project_context.reset(token)


async def rebind_verification_project(process: str) -> bool:
    """Admit the next stage after a verified same-process domain reload."""
    from transport.plugin_hub import PluginHub

    guard = local_project_context.get()
    if guard is None or guard.refusal is not None or guard.selection is None:
        return False
    original = guard.selection
    if not PluginHub._supports(original.websocket, RESUME_CAPABILITY) or (
        getattr(original.websocket.state, "plugin_resume_generation", None) != process
    ):
        return False
    candidate = LocalProjectContext()
    await PluginHub.capture_local_project_context(
        candidate, original.project_hash, project_root_digest(original.root)
    )
    selected = candidate.selection
    if (
        selected is None
        or selected.registry is not original.registry
        or selected.user_id != original.user_id
        or not PluginHub._supports(selected.websocket, RESUME_CAPABILITY)
        or getattr(selected.websocket.state, "plugin_resume_generation", None) != process
    ):
        return False
    guard.selection = selected
    return True

"""Defines the batch_execute tool for orchestrating multiple Unity MCP commands."""

from __future__ import annotations

import logging
import time
from typing import Annotated, Any, Literal

from fastmcp import Context
from mcp.types import ToolAnnotations

from core.batch_limits import ABSOLUTE_MAX_COMMANDS_PER_BATCH
from core.config import config
from models.response_limits import ResponseOwner, response_limit_error, response_owner
from services.credential_lease import CredentialLeaseError, require_credential_lease
from services.command_progress import claim_command_progress
from services.animator_actions import guarded_animator_batch_member
from services.batch_member_checks import (
    BATCH_ENTRY_KEYS,
    reject_member_routing,
    check_batch_members,
    direct_only_member,
    refused_member_input,
    unsupported_key_error,
)
from services.batch_preview_receipt import preview_reply_is_exact as _preview_reply_is_exact
from services.operation_permissions import (
    _NATIVE_COMMANDS,
    authorize_remote_operation,
    native_batch_parameters,
    remote_operation_allowed,
)
from services.registry import mcp_for_unity_tool
from services.texture_actions import checked_texture_parameters
from services.tools import get_unity_instance_from_context
from services.tools.shared_tool_reads import SharedReadCapacityError, SharedToolReads
from services.tools.utils import coerce_bool, coerce_int
from transport.unity_transport import send_with_unity_instance
from transport.legacy.unity_connection import (
    async_send_command_with_retry,
    get_authenticated_stdio_generation,
)

logger = logging.getLogger(__name__)

# Default for the Unity Editor setting, included here for the tool description.
DEFAULT_MAX_COMMANDS_PER_BATCH = 100

# Settings are mutable and belong to a selected user's editor instance.
_LIMIT_CACHE_TTL_SECONDS = 5.0
_LIMIT_CACHE_MAX_ENTRIES = 128
_cached_max_commands: dict[tuple, tuple[int, float]] = {}
_limit_cache_generation = 0
# Share only the validated setting; unrelated editor snapshots are request-local.
_limit_reads: SharedToolReads[int | None] = SharedToolReads(freshness_s=_LIMIT_CACHE_TTL_SECONDS)


async def _get_max_commands_from_editor_state(
    ctx: Context, unity_instance: str | None
) -> int | None:
    """Return the observed Editor batch limit, or None when it cannot be read."""
    if not await remote_operation_allowed("get_editor_state", {}, ctx=ctx):
        return None
    lease = (
        await require_credential_lease()
        if config.http_remote_hosted and config.transport_mode.lower() == "http"
        else None
    )
    cache_key = None
    if unity_instance:
        try:
            user_id = await ctx.get_state("user_id")
            http_session = (
                await ctx.get_state("unity_session_id")
                if config.transport_mode.lower() == "http"
                else await get_authenticated_stdio_generation(unity_instance)
            )
            if (user_id is None or isinstance(user_id, str)) and (
                not config.http_remote_hosted or bool(user_id)
            ):
                if isinstance(http_session, str) and bool(http_session):
                    cache_key = (config.transport_mode, user_id, unity_instance, http_session)
        except Exception:
            pass
    if lease is not None and cache_key is not None:
        cache_key = (lease.service, lease.generation, *cache_key)
    cached = _cached_max_commands.get(cache_key) if cache_key is not None else None
    if cached is not None and time.monotonic() < cached[1]:
        return cached[0]

    generation = _limit_cache_generation
    read_key = (generation, cache_key) if cache_key is not None else None

    async def fetch_editor_settings() -> int | None:
        # The enriched resource also scans external assets and reads project_info;
        # batch validation only needs one scalar from the editor's settings.
        raw_owner = ResponseOwner()
        token = response_owner.set(raw_owner)
        try:
            value = await send_with_unity_instance(
                async_send_command_with_retry,
                unity_instance,
                "get_editor_state",
                {},
            )
            value = value.model_dump() if hasattr(value, "model_dump") else value
            data = (
                value.data
                if hasattr(value, "data")
                else (value.get("data") if isinstance(value, dict) else None)
            )
            if isinstance(data, dict):
                settings = data.get("settings")
                if isinstance(settings, dict):
                    limit = settings.get("batch_execute_max_commands")
                    if type(limit) is int and 1 <= limit <= ABSOLUTE_MAX_COMMANDS_PER_BATCH:
                        return limit
            return None
        finally:
            response_owner.reset(token)
            raw_owner.release()

    try:
        async with _limit_reads.session(read_key) as shared_read:
            limit = await shared_read.fetch(fetch_editor_settings)
        if limit is not None:
            identity_current = (
                config.transport_mode.lower() == "http"
                or cache_key is not None
                and cache_key[3] == await get_authenticated_stdio_generation(unity_instance)
            )
            if cache_key is not None and generation == _limit_cache_generation and identity_current:
                if (
                    cache_key not in _cached_max_commands
                    and len(_cached_max_commands) >= _LIMIT_CACHE_MAX_ENTRIES
                ):
                    _cached_max_commands.pop(next(iter(_cached_max_commands)))
                _cached_max_commands[cache_key] = (
                    limit,
                    time.monotonic() + _LIMIT_CACHE_TTL_SECONDS,
                )
            return limit
    except CredentialLeaseError:
        raise
    except SharedReadCapacityError:
        raise
    except Exception as exc:
        logger.debug("Could not read batch limit from editor state: %s", exc)

    return None


def invalidate_cached_max_commands() -> None:
    """Reset the cached limit so the next call re-reads from editor state."""
    global _limit_cache_generation
    _limit_cache_generation += 1
    _cached_max_commands.clear()


@mcp_for_unity_tool(
    name="batch_execute",
    description=(
        "Execute multiple native MCP commands in one request. Batch independent operations whose inputs "
        "are already known; keep operations needing earlier returned IDs/results in separate calls. "
        "Batching reduces round trips, with no guaranteed latency or token savings. It is not transactional: "
        "inspect each indexed outcome, and observe uncertain writes before retrying. "
        "The command limit is configurable in the Unity MCP Tools window "
        f"(default {DEFAULT_MAX_COMMANDS_PER_BATCH}, hard max {ABSOLUTE_MAX_COMMANDS_PER_BATCH}). "
        "Use small bounded batches. Preview validates supported scope without running children; "
        "applying a target guard rechecks targets/permissions without a rollback guarantee."
    ),
    annotations=ToolAnnotations(
        title="Batch Execute",
        destructiveHint=True,
    ),
)
async def batch_execute(
    ctx: Context,
    commands: Annotated[list[dict[str, Any]], "List of commands with 'tool' and 'params' keys."],
    parallel: Annotated[
        bool | None, "Compatibility request; the Editor currently executes commands sequentially"
    ] = None,
    fail_fast: Annotated[bool | None, "Stop processing after the first failure"] = None,
    max_parallelism: Annotated[
        int | None, "Compatibility hint; the Editor currently executes commands sequentially"
    ] = None,
    validate_only: Annotated[
        bool,
        "Validate action names without executing children; requires the peer preview capability",
    ] = False,
    preview_scope: Annotated[
        Literal["action_names", "targets"],
        "With validate_only, inspect action names or supported concrete targets",
    ] = "action_names",
    preview: Annotated[
        dict[str, Any] | None,
        "Unmodified target-preview guard to recheck before supported mutations; no rollback or retry guarantee",
    ] = None,
    verification: Annotated[
        Literal["off", "scripts"],
        "scripts verifies confirmed writes after the batch settles and admits up to 256 distinct "
        "script targets. It rejects apply_change_set and recover_change_set before dispatch. "
        "Use script_change_set directly for those ID-only operations.",
    ] = "off",
) -> dict[str, Any]:
    """Execute sequentially, or request a read-only action-name preview.

    Preview uses a distinct native command and the same full member authorization.
    The opt-in targets scope validates supported inputs, targets and revisions;
    unsupported/future dependencies stay incomplete. Applying its guard uses a
    distinct peer command and rechecks every target and permission. Ordinary
    settled responses add indexed outcomes; cancellation/lost replies retain their
    existing unknown-outcome contract and never imply rollback.
    """
    if type(validate_only) is not bool:
        raise ValueError("validate_only must be a boolean")
    if verification not in {"off", "scripts"} or validate_only and verification != "off":
        raise ValueError("verification must be off, or scripts for an executing batch")
    if preview_scope not in ("action_names", "targets"):
        raise ValueError("preview_scope must be action_names or targets")
    if preview_scope != "action_names" and not validate_only:
        raise ValueError("preview_scope=targets requires validate_only")
    if preview is not None and (not isinstance(preview, dict) or validate_only):
        raise ValueError("preview must be an object and cannot be combined with validate_only")
    parallel = coerce_bool(parallel)
    fail_fast = coerce_bool(fail_fast)
    max_parallelism = coerce_int(max_parallelism)
    if not isinstance(commands, list) or not commands:
        raise ValueError("'commands' must be a non-empty list of command specifications")

    if len(commands) > ABSOLUTE_MAX_COMMANDS_PER_BATCH:
        raise ValueError(
            f"batch_execute supports at most {ABSOLUTE_MAX_COMMANDS_PER_BATCH} commands; received {len(commands)}"
        )

    normalized_commands: list[dict[str, Any]] = []
    custom_names: set[str] = set()
    for index, command in enumerate(commands):
        if not isinstance(command, dict):
            raise ValueError(
                f"Command at index {index} must be an object with 'tool' and 'params' keys"
            )

        reject_member_routing(command)
        if reason := unsupported_key_error(command, BATCH_ENTRY_KEYS):
            raise ValueError(f"Command at index {index} has {reason}")
        tool_name = command.get("tool")
        params = command.get("params", {})

        if not isinstance(tool_name, str) or not tool_name.strip():
            raise ValueError(f"Command at index {index} is missing a valid 'tool' name")
        if tool_name.casefold() in {"batch_execute", "batch_validate", "batch_apply_preview"}:
            raise ValueError("Nested batch_execute commands are not allowed")

        if params is None:
            params = {}
        if not isinstance(params, dict):
            raise ValueError(f"Command '{tool_name}' must specify parameters as an object/dict")

        # Preserve wire spelling for signed target previews. Semantic renames
        # for graphics and animator calls are identical on validation and apply.
        if config.http_remote_hosted or tool_name.casefold() in _NATIVE_COMMANDS:
            params = native_batch_parameters(tool_name, params, preserve_spelling=True)
        else:
            reject_member_routing(params)
            custom_names.add(tool_name)
        if tool_name.casefold() == "manage_script":
            from utils.script_paths import mark_script_directory

            params = mark_script_directory(params)
        if config.http_remote_hosted and tool_name == "manage_texture":
            params = checked_texture_parameters(params)
        normalized_commands.append(
            guarded_animator_batch_member({"tool": tool_name, "params": params})
        )

    # The entire normalized batch is admitted before context/settings/preflight
    # work. A later forbidden member cannot leave earlier native side effects.
    if verification == "scripts":
        from services.verification.batch import require_script_verification_capacity

        require_script_verification_capacity(normalized_commands)
    await authorize_remote_operation("batch_execute", {"commands": normalized_commands}, ctx=ctx)
    # After authorization, so a denied batch still reports its permission error.
    for index, command in enumerate(normalized_commands):
        error = refused_member_input(command["tool"], command["params"])
        if error:
            raise ValueError(f"Command at index {index}: {error}")
        direct = direct_only_member(command["tool"], command["params"])
        if direct is not None:
            raise ValueError(
                f"Command at index {index} ({direct}) returns server-validated evidence; call it directly"
            )
    unity_instance = await get_unity_instance_from_context(ctx)
    if custom_names:
        from services.custom_tool_service import (
            CustomToolService,
            resolve_project_id_for_unity_instance,
            run_project_discovery,
        )

        project_id = await run_project_discovery(
            resolve_project_id_for_unity_instance, unity_instance
        )
        if not project_id:
            raise ValueError("Custom batch members require a selected Unity project.")
        # This project-scoped view excludes reserved names and global fallback
        # tools. Check the complete batch before any settings read or dispatch.
        registered = await CustomToolService.get_instance().list_registered_tools(project_id)
        if custom_names.difference(tool.name for tool in registered):
            raise ValueError("Batch contains an unregistered tool for the selected project.")
    try:
        max_commands = await _get_max_commands_from_editor_state(ctx, unity_instance)
    except SharedReadCapacityError:
        return response_limit_error("result_capacity")
    if max_commands is not None and len(commands) > max_commands:
        raise ValueError(
            f"batch_execute supports up to {max_commands} commands (configured in Unity); received {len(commands)}"
        )

    payload: dict[str, Any] = {
        "commands": normalized_commands,
    }

    if parallel is not None:
        payload["parallel"] = parallel
    if fail_fast is not None:
        payload["failFast"] = fail_fast
    if max_parallelism is not None:
        payload["maxParallelism"] = max_parallelism

    if validate_only and preview_scope == "targets":
        payload["previewScope"] = "targets"
    if preview is not None:
        payload["preview"] = preview
    native_command = (
        "batch_validate"
        if validate_only
        else "batch_apply_preview"
        if preview is not None
        else "batch_execute"
    )
    progress = None if validate_only else claim_command_progress(len(normalized_commands))
    reply = await send_with_unity_instance(
        async_send_command_with_retry,
        unity_instance,
        native_command,
        payload,
        **({"_progress": progress} if progress is not None else {}),
    )
    if validate_only and not _preview_reply_is_exact(reply, normalized_commands, preview_scope):
        if isinstance(reply, dict) and reply.get("success") is False:
            data = reply.get("data")
            # A busy Editor cannot produce a preview receipt. Report the native
            # reason without interpreting it as proof or resending the batch.
            if reply.get("error") == "Native operation is busy" and reply.get("code") in (
                "operation_busy",
                "editor_compiling",
                "editor_importing",
                "native_job_active",
                "recovery_required",
            ):
                return reply
            if reply.get("error") in ("permission_denied", "auth_required") or (
                isinstance(data, dict) and data.get("reason") == "outcome_unknown"
            ):
                return reply
        return {
            "success": False,
            "error": "batch_validation_unavailable",
            "message": "The selected peer did not provide the requested dedicated batch validation contract; no execution fallback was attempted.",
            "data": {"reason": "batch_validation_unavailable"},
        }
    if not validate_only:
        reply = check_batch_members(reply, normalized_commands, unity_instance)
    if verification == "scripts":
        from services.verification.batch import complete_batch

        return await complete_batch(ctx, unity_instance, reply, normalized_commands)
    return reply

"""Demand-driven source admission with one frozen Editor and observation deadline."""

import asyncio
import time
import uuid
from typing import Literal

from models.unity_response import start_was_refused
from models.source_freshness import SourceFreshness, parse_freshness
from services.compile_projection import compile_editor_target, compile_targets_agree
from services.operation_permissions import remote_operation_allowed
from services import test_start_timing as timing
from services.test_selectors import legacy_test_capability, normalize_capability_probe
from transport.native_arbitration import VerifiedNotDispatched, wait_for_dispatch


_GAPS_IMPORT_CANNOT_REPAIR = {"input_limit", "metadata_limit", "excluded_discovery_path"}


async def ensure_source_freshness(
    ctx,
    *,
    instance: str | None,
    deadline: float,
    refresh_policy: Literal["never", "if_needed"],
    before_dispatch=None,
    after_response=None,
    dispatch_generation=None,
    expected_editor_generation: str | None = None,
    imported_by: tuple[str, str] | None = None,
) -> SourceFreshness:
    # CLI observation uses its own HTTP adapter. Keep MCP/Editor startup off that clock.
    from transport import unity_transport
    from transport.legacy.unity_connection import async_send_command_with_retry

    if refresh_policy not in ("never", "if_needed"):
        raise ValueError("refresh_policy must be never or if_needed")
    if not instance:
        return SourceFreshness(reason="exact_editor_required")

    async def permitted(command, params):
        try:
            return await asyncio.wait_for(
                remote_operation_allowed(command, params, ctx=ctx),
                max(0, deadline - time.monotonic()),
            )
        except TimeoutError:
            return None

    async def send(command, params):
        try:
            on_refusal = None
            if before_dispatch is not None:
                async with asyncio.timeout(max(0.0, deadline - time.monotonic())):
                    on_refusal = await before_dispatch(command, params)
        except Exception:
            # Authorization and child registration run before native transport.
            # This local refusal does not settle a verification child by receipt.
            if command == "refresh_unity":
                return {"success": False, "dispatch": "not_dispatched"}
            raise
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            if on_refusal is not None:
                on_refusal()
            if command == "refresh_unity":
                return {"success": False, "dispatch": "not_dispatched"}
            raise TimeoutError()
        generation = dispatch_generation() if dispatch_generation is not None else None
        response = await wait_for_dispatch(
            unity_transport.send_with_unity_instance(
                async_send_command_with_retry,
                instance,
                command,
                params,
                retry_on_reload=False,
                _deadline=deadline,
                **({"_expected_generation": generation} if generation is not None else {}),
                **(
                    {"_response_adapter": normalize_capability_probe}
                    if command == "get_compile_job"
                    else {"_preserve_queue_refusal": True}
                ),
            ),
            remaining,
            command=command,
            starting=command == "refresh_unity" and on_refusal is not None,
            on_refusal=on_refusal,
            deadline=deadline,
        )
        if on_refusal is not None and isinstance(response, VerifiedNotDispatched):
            on_refusal()
        return response.model_dump() if hasattr(response, "model_dump") else response

    return await observe_source_freshness(
        send,
        permitted,
        deadline=deadline,
        refresh_policy=refresh_policy,
        imported_by=imported_by,
        instance=instance,
        expected_editor_generation=expected_editor_generation,
        after_response=after_response,
    )


def target_changed(reply):
    data = reply.get("data") if isinstance(reply, dict) else None
    return isinstance(data, dict) and data.get("reason") in (
        "operation_target_changed",
        "no_unity_session",
        "stale_connection",
    )


async def observe_source_freshness(
    send,
    permitted,
    *,
    deadline,
    refresh_policy,
    imported_by=None,
    instance=None,
    expected_editor_generation: str | None = None,
    after_response=None,
):
    """Shared bounded protocol; adapters retain target and per-dispatch authority."""
    if refresh_policy not in ("never", "if_needed"):
        raise ValueError("refresh_policy must be never or if_needed")
    compile_id = uuid.uuid4().hex
    identity = imported_by
    imported = imported_by is not None
    compiled = False
    pending: SourceFreshness | None = None
    expected = None

    async def dispatch(command, params):
        nonlocal expected
        reply = await send(command, params)
        # Bind before unwrapping a capability reply or settling a verification child.
        if not compile_targets_agree(
            instance, expected, reply, expected_generation=expected_editor_generation
        ):
            return {"success": False, "data": {"reason": "operation_target_changed"}}
        if expected is None and (target := compile_editor_target(reply)):
            expected = {"editor_target": target}
        if after_response is not None:
            after_response(command, params, reply)
        return reply

    def unavailable(reason):
        if reason == "observation_deadline" and pending is not None:
            # The Editor can already be waiting on someone else's compilation.
            # Keep that observation separate from a compile issued by this caller.
            return SourceFreshness(
                reason=reason,
                project_id=pending.project_id,
                session_id=pending.session_id,
                compile_id=pending.compile_id,
                requested_compile_id=compile_id if compiled else None,
                last_observed_reason=pending.reason,
            )
        return SourceFreshness(
            reason=reason,
            compile_id=compile_id if compiled else None,
            requested_compile_id=compile_id if compiled else None,
        )

    while time.monotonic() < deadline:
        permission = await permitted("get_compile_job", {})
        if permission is None:
            return unavailable("observation_deadline")
        if not permission:
            return unavailable("read_permission_required")
        try:
            reply = await dispatch(
                "get_compile_job", {"compile_id": compile_id, "observe_source": True}
            )
        except TimeoutError:
            return unavailable("observation_deadline")
        except Exception:
            # A disconnected observer does not authorize another compilation.
            return unavailable("observation_unavailable")
        if (
            isinstance(reply, VerifiedNotDispatched)
            and reply.get("error") == "command_deadline_exceeded"
        ):
            return unavailable("observation_deadline")
        reply = normalize_capability_probe(reply)
        if reply.get("success") is not True:
            if target_changed(reply):
                return unavailable("operation_target_changed")
            data = reply.get("data")
            # Queue refusals can cross REST without the in-process marker
            # or a command name. This is a read and cannot authorize a start.
            if (
                isinstance(data, dict)
                and "command" not in data
                and data.get("dispatch") == "not_dispatched"
                and data.get("reason") == "command_deadline_exceeded"
            ):
                return unavailable("observation_deadline")
            if (
                isinstance(data, dict)
                and data.get("command") == "get_compile_job"
                and (
                    data.get("reason") == "command_deadline_exceeded"
                    or (data.get("reason") == "outcome_unknown" and data.get("cause") == "timeout")
                )
            ):
                return unavailable("observation_deadline")
            return unavailable("observation_unavailable")
        if "source_freshness" not in reply:
            if not legacy_test_capability(reply.get("data"), compile_id):
                return unavailable("observation_unavailable")
            evidence = parse_freshness(None)
        else:
            raw = reply["source_freshness"]
            # Only a missing capability on a recognized old peer may opt out.
            # A model default or a current peer cannot assert that exemption.
            if raw is None or (
                isinstance(raw, dict)
                and ("reason" not in raw or raw.get("reason") == "unsupported")
            ):
                return unavailable("invalid_evidence")
            evidence = parse_freshness(raw)
        if compiled:
            evidence = evidence.model_copy(update={"requested_compile_id": compile_id})
        pair = (evidence.project_id, evidence.session_id)
        if identity is not None and pair != identity:
            return unavailable("editor_identity_changed")
        if all(pair):
            identity = pair
        if evidence.status == "observed_current" and time.monotonic() >= deadline:
            return unavailable("observation_deadline")
        if evidence.status in ("observed_current", "compile_failed", "unavailable"):
            return evidence
        # Compilation can invalidate a capture between the initial transition
        # check and publication. Observe the same request again without writing.
        if evidence.status == "pending" or (
            evidence.status == "incomplete"
            and evidence.reason == "compilation_started"
            and all(pair)
        ):
            pending = evidence if all(pair) else None
            await asyncio.sleep(min(0.1, max(0, deadline - time.monotonic())))
            continue
        pending = None
        if evidence.status == "incomplete" and _GAPS_IMPORT_CANNOT_REPAIR.intersection(
            evidence.coverage.reasons
        ):
            # An import changes neither the observer's budgets nor its discovery exclusions.
            return evidence
        # A deleted/renamed source can still appear in Unity's old imported
        # assembly inventory. One authorized import may repair that context.
        if refresh_policy == "never" or compiled or (imported and not evidence.coverage.complete):
            return evidence
        params = {
            "mode": "force",
            "scope": "scripts" if imported else "all",
            "compile": "request" if imported else "none",
            "wait_for_ready": False,
            "timeout_seconds": max(0.001, deadline - time.monotonic()),
        }
        if imported:
            params.update(force_recompile=True, compile_id=compile_id)
        timing.step("import")
        permission = await permitted("refresh_unity", params)
        if permission is None:
            return unavailable("observation_deadline")
        if not permission:
            return unavailable("refresh_permission_required")
        if time.monotonic() >= deadline:
            return unavailable("observation_deadline")
        try:
            reply = await dispatch("refresh_unity", params)
        except Exception:
            return SourceFreshness(
                reason="refresh_outcome_unknown", compile_id=compile_id if imported else None
            )
        if not isinstance(reply, dict) or reply.get("success") is not True:
            if isinstance(reply, VerifiedNotDispatched) or (
                isinstance(reply, dict) and start_was_refused(reply)
            ):
                return unavailable(
                    "operation_target_changed"
                    if target_changed(reply)
                    else "refresh_not_dispatched"
                )
            return SourceFreshness(
                reason="refresh_not_confirmed", compile_id=compile_id if imported else None
            )
        if imported:
            compiled = True
        else:
            imported = True
        timing.step("source")
    return unavailable("observation_deadline")

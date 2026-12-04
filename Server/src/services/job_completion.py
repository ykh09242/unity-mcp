"""Optional first observation of an already-started native job."""

import asyncio
from contextvars import ContextVar
from dataclasses import dataclass
from services.tools.test_job_wait import test_job_wait_deadline

from models.models import MCPResponse
from models.response_lifetime import ResponsePollLifetime
from models.unity_response import normalize_unity_response
from services.operation_permissions import authorize_remote_operation
from services.tools.wait_for_operation import (
    capture_target,
    fetch_observation,
    operation_wait_target,
    wait_for_operation,
)

recording_observations = ContextVar("recording_observations", default=None)


@dataclass(frozen=True)
class PreparedObservation:
    target: object
    deadline: float


async def prepare_wait(ctx, wait_timeout):
    """Capture the observation connection before issuing the original operation."""
    if type(wait_timeout) is not int or not 0 <= wait_timeout <= 60:
        raise ValueError("wait_timeout must be an integer from 0 to 60")
    if not wait_timeout:
        return None
    try:
        started = asyncio.get_running_loop().time()
        deadline = started + wait_timeout
        if (parent := test_job_wait_deadline.get()) is not None:
            deadline = min(deadline, parent)
        capture_deadline = min(deadline, started + 3)
        async with asyncio.timeout_at(capture_deadline):
            target = await capture_target(ctx, deadline=capture_deadline)
            return PreparedObservation(target, deadline) if target is not None else None
    except Exception:
        return None


async def complete_job(ctx, target, kind, response, wait_timeout):
    """Preserve the start/cancel receipt even if status observation cannot complete."""
    if not wait_timeout:
        return response
    value = response.model_dump() if isinstance(response, MCPResponse) else response
    if not isinstance(value, dict) or not isinstance(value.get("data"), dict):
        return response
    data = value["data"]
    job_id = data.get("audit_id" if kind == "auditor" else "job_id")
    if not isinstance(job_id, str) or not job_id:
        return response
    completion = {"status": "unavailable", "complete": False, "job_id": job_id}
    if target is None:
        completion["reason"] = "original_observation_connection_unavailable"
    else:
        loop = asyncio.get_running_loop()
        deadline = loop.time() + wait_timeout
        if isinstance(target, PreparedObservation):
            target, deadline = target.target, min(deadline, target.deadline)
        if (parent := test_job_wait_deadline.get()) is not None:
            deadline = min(deadline, parent)
        token = operation_wait_target.set(target)
        deadline_token = test_job_wait_deadline.set(deadline)
        try:
            if loop.time() >= deadline:
                raise TimeoutError("Initial observation budget exhausted")
            async with asyncio.timeout_at(deadline):
                await authorize_remote_operation(
                    "wait_for_operation", {"kind": kind, "job_id": job_id}, ctx=ctx
                )
                if loop.time() >= deadline:
                    raise TimeoutError("Initial observation budget exhausted")
            observation = await wait_for_operation(ctx, kind, job_id, wait_timeout)
            observed = observation.get("data")
            if observation.get("success") is True and isinstance(observed, dict):
                completion.update(
                    status=observed["job_status"],
                    complete=observed["terminal"],
                    phase=observed["phase"],
                    wait_status=observed["wait_status"],
                    summary=observed.get("summary", {}),
                )
                if kind == "package" and observed["terminal"]:
                    completion["source_state"] = {"status": "unavailable"}
                    remaining = deadline - asyncio.get_running_loop().time()
                    if remaining > 0:
                        async with asyncio.timeout_at(deadline):
                            await authorize_remote_operation("get_editor_state", {}, ctx=ctx)
                        remaining = deadline - asyncio.get_running_loop().time()
                        if remaining <= 0:
                            raise TimeoutError("Initial observation budget exhausted")
                        async with ResponsePollLifetime() as lifetime:
                            state = await lifetime.fetch(
                                fetch_observation(
                                    target, "get_editor_state", {}, deadline=deadline
                                ),
                                remaining,
                            )
                        state = normalize_unity_response(state)
                        source = (
                            state.get("data")
                            if isinstance(state, dict) and state.get("success")
                            else None
                        )
                        if isinstance(source, dict):
                            projection = {"status": "observed", "scope": "editor_flags"}
                            fields = {
                                "compilation": ("is_compiling", "is_domain_reload_pending"),
                                "assets": ("is_updating", "external_changes_dirty"),
                            }
                            for section, keys in fields.items():
                                values = source.get(section)
                                if isinstance(values, dict):
                                    projection[section] = {
                                        key: values[key]
                                        for key in keys
                                        if type(values.get(key)) is bool
                                    }
                            completion["source_state"] = projection
            else:
                if isinstance(observed, dict):
                    completion.update(
                        {
                            key: observed[key]
                            for key in (
                                "kind",
                                "command_id",
                                "session_id",
                                "status_frame_dispatched",
                                "last_observation",
                                "next_read",
                            )
                            if key in observed
                        }
                    )
                completion["reason"] = str(observation.get("error", "observation_unavailable"))[
                    :256
                ]
        except Exception as error:
            completion["reason"] = type(error).__name__
        finally:
            test_job_wait_deadline.reset(deadline_token)
            operation_wait_target.reset(token)
    result = {**value, "data": {**data, "completion": completion}}
    return type(response).model_validate(result) if isinstance(response, MCPResponse) else result

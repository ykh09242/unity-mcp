"""Exact-target, once-only native diagnostic dispatch with private job identities."""

import asyncio
from dataclasses import dataclass, field
import secrets
from time import monotonic
from typing import Any
from uuid import uuid4

from pydantic import ValidationError

from core.config import config
from models import MCPResponse
from models.script_quality import parse_quality_options
from services.script_quality.baselines import baseline_eligible, baseline_receipt
from services.script_quality.pages import collect_result, result_page, InconsistentResult
from services.script_quality.results import QualityResults, RetentionRefused
from services.registry.operation_target import capture_target
from services.tools import get_unity_instance_from_context
from transport.legacy.unity_connection import async_send_command_with_retry
from transport.local_project_context import local_project_context
from transport.native_arbitration import VerifiedNotDispatched, wait_for_dispatch
from transport.unity_transport import send_with_unity_instance


@dataclass
class QualityJob:
    owner: tuple[str, str]
    instance: str | None
    action: str
    baseline_id: str | None
    created: float
    terminal: bool = False
    retained: bool = False
    baseline_token: str | None = None
    observation: bytes | None = None
    collection_expires: float | None = None
    lock: asyncio.Lock = field(default_factory=asyncio.Lock, repr=False)
    resume_generation: str | None = None
    process_ended: bool = False

    def bind_observation(self, observation):
        if self.observation is not None and self.observation != observation:
            raise InconsistentResult()
        self.observation = observation


class ScriptQualityService:
    """A server-lifetime store; native jobs are never replayed after reload or eviction."""

    def __init__(self):
        self.jobs: dict[str, QualityJob] = {}
        self.results = QualityResults()
        self._cursor_secret = secrets.token_bytes(32)

    def reconcile_process(self, target):
        current = getattr(target, "resume_generation", None)
        if not current or not target.is_current():
            return
        for identity in tuple(self.results.active):
            job = self.jobs[identity]
            if (
                job.owner != target.scope.key
                or not job.resume_generation
                or job.resume_generation == current
            ):
                continue
            job.terminal = True
            job.process_ended = True
            job.collection_expires = None
            self.results.settle(identity, job.owner)

    async def execute(
        self, ctx, action: str, options: dict | None, *, on_dispatch=None, expected_target=None
    ):
        starting = action in {"analyze", "capture_baseline"}

        def admission_error(code, message):
            response = self.error(code, message)
            if starting:
                response["analysis_job_created"] = False
            return response

        try:
            parsed = parse_quality_options(action, options).model_dump(exclude_none=True)
        except (ValueError, ValidationError) as error:
            return admission_error("invalid_script_quality_request", str(error)[:2048])
        instance = await get_unity_instance_from_context(ctx)
        user_id = None
        if config.http_remote_hosted:
            from services.credential_lease import require_credential_lease

            user_id = (await require_credential_lease()).user_id
        target = await capture_target(instance, user_id=user_id)
        if target is None:
            return admission_error(
                "analysis_target_unavailable", "Select a connected Editor project."
            )
        if expected_target is not None and (
            target.scope != expected_target.scope or not expected_target.is_current()
        ):
            return admission_error(
                "analysis_target_changed", "The selected Editor connection changed before dispatch."
            )
        if target.authorize_public is not None:
            check = await target.authorize_public(
                "manage_script_quality", {"action": action, "options": parsed}
            )
            check()
        if not target.is_current():
            return admission_error(
                "analysis_target_changed", "The selected Editor connection changed before dispatch."
            )
        owner = target.scope.key
        self.reconcile_process(target)
        now = self.results.clock()
        for identity in list(self.results.active):
            pending = self.jobs[identity]
            if pending.collection_expires is not None and pending.collection_expires <= now:
                self.results.settle(identity, pending.owner)
                pending.retained = True
                pending.collection_expires = None
        job_id = parsed.get("job_id") or parsed.get("analysis_id")
        if action in {"status", "cancel", "impact"}:
            job = self.jobs.get(job_id)
            if job is None or job.owner != owner:
                return self.error(
                    "analysis_not_found",
                    "This analysis is unavailable in the authenticated project scope.",
                )
            if getattr(job, "process_ended", False):
                return self.error(
                    "analysis_not_found", "The original Editor process ended before collection."
                )
            if job.retained and action in {"status", "cancel"}:
                return self._page(job_id, job, parsed)
            if action == "cancel" and job.observation is not None:
                action = "status"
        if action == "impact":
            from services.script_quality.impact import inspect_script_impact
            from services.reference_graph.store import RevisionConflict

            record = self.results.record(job_id, owner)
            current = record.metadata() if record is not None else None
            if current is None:
                return self.error(
                    "analysis_expired_or_evicted", "Completed analysis evidence is required."
                )
            prior = self.results.record(parsed.get("baseline_id"), owner, baseline=True)
            baseline = prior.metadata() if prior is not None else None
            deadline = monotonic() + 30

            async def native(parameters):
                return await self._send(target, instance, parameters, deadline)

            async def check_source():
                observation = await self._send(
                    target,
                    instance,
                    {"compile_id": uuid4().hex, "observe_source": True},
                    deadline,
                    command="get_compile_job",
                )
                source = observation.get("source_freshness", {})
                if (
                    observation.get("success") is not True
                    or source.get("coverage", {}).get("complete") is not True
                    or not current.get("source_token")
                    or any(
                        source.get(key) != current.get(key)
                        for key in ("project_id", "source_token")
                    )
                ):
                    raise ValueError("impact_source_changed_or_unavailable")

            try:
                await check_source()
                result = await asyncio.wait_for(
                    inspect_script_impact(
                        ctx,
                        current,
                        baseline,
                        options=parsed,
                        owner=owner,
                        secret=self._cursor_secret,
                        graph=getattr(
                            getattr(ctx, "fastmcp", None), "_reference_graph_service", None
                        ),
                        native=native,
                    ),
                    max(0, deadline - monotonic()),
                )
                await check_source()
                if not target.is_current():
                    raise ValueError("analysis_target_changed")
                return {"success": True, "data": result}
            except (ValueError, RevisionConflict, TimeoutError, ConnectionError) as error:
                return self.error("impact_unavailable", str(error)[:2048])
        if starting:
            oldest = None
            if len(self.jobs) >= 512:
                self.results.expire()
                oldest = next(
                    (
                        key
                        for key, item in self.jobs.items()
                        if item.terminal
                        and not item.lock.locked()
                        and key not in self.results.active
                        and key not in self.results.records
                    ),
                    None,
                )
                if oldest is None:
                    return admission_error(
                        "analysis_capacity_unavailable",
                        "Outstanding native jobs retain their ownership records.",
                    )
            job_id = uuid4().hex
            try:
                self.results.reserve(job_id, owner)
            except RetentionRefused as error:
                return admission_error(
                    str(error),
                    "The bounded evidence store has no capacity; settle outstanding jobs first.",
                )
            # Only discard an inactive witness when the replacement owns a reservation.
            if oldest is not None:
                del self.jobs[oldest]
            job = self.jobs[job_id] = QualityJob(
                owner,
                instance,
                action,
                parsed.get("baseline_id"),
                monotonic(),
                resume_generation=getattr(target, "resume_generation", None),
            )
            if parsed.get("baseline_id"):
                baseline = self.results.record(parsed["baseline_id"], owner, baseline=True)
                if baseline is not None:
                    job.baseline_token = baseline.metadata().get("source_token")
        params = {"action": action, **parsed}
        params.pop("baseline_id", None)
        if job_id is not None:
            params["job_id"] = job_id
        if action == "status":
            params.pop("cursor", None)
            params["page_size"] = 500
        deadline = monotonic() + 30
        dispatch = "pending"

        def start_dispatch():
            nonlocal dispatch
            notify_refusal = on_dispatch(job_id) if on_dispatch is not None else None
            if not starting:
                # Cancel admission has no ownership of the running analysis.
                return notify_refusal
            dispatch = "sent"

            def refuse():
                nonlocal dispatch
                dispatch = "refused"
                job.terminal = True
                self.results.settle(job_id, owner)
                if notify_refusal is not None:
                    notify_refusal()

            return refuse

        try:
            response = await self._send(
                target,
                instance,
                params,
                deadline,
                before_send=start_dispatch
                if starting or action == "cancel" and on_dispatch is not None
                else None,
            )
        except (TimeoutError, ConnectionError):
            if dispatch == "refused":
                raise
            if starting and dispatch == "pending":
                return admission_error(
                    "analysis_dispatch_refused", "Analysis dispatch did not start."
                )
            return {
                **self.error(
                    "analysis_transport_unknown",
                    "The native outcome is unknown; query status with this job_id before starting again.",
                ),
                "job_id": job_id,
            }
        finally:
            if starting and dispatch == "pending":
                self.results.settle(job_id, owner)
                del self.jobs[job_id]
        if isinstance(response, MCPResponse):
            response = response.model_dump(exclude_none=True)
        if dispatch == "refused":
            return {**response, "job_id": job_id, "analysis_job_created": False}
        if job_id is not None:
            data = response.get("data") if isinstance(response, dict) else None
            success = response.get("success") if isinstance(response, dict) else None
            identity = data.get("job_id", job_id) if isinstance(data, dict) else job_id
            if (
                type(success) is not bool
                or identity != job_id
                or response.get("job_id", job_id) != job_id
                or success
                and (
                    not isinstance(data, dict)
                    or not isinstance(data.get("state"), str)
                    or ("terminal" in data and type(data["terminal"]) is not bool)
                    or (data.get("state") == "completed" or data.get("terminal") is True)
                    and data.get("job_id") != job_id
                )
            ):
                # An ambiguous start is recoverable only through the original local handle.
                return {
                    **self.error(
                        "analysis_result_inconsistent",
                        "The native receipt is malformed or names a different or missing job identity.",
                    ),
                    "job_id": job_id,
                }
            if success:
                data["job_id"] = job_id
                if data.get("terminal") is True and data.get("state") in {
                    "completed",
                    "failed",
                    "canceled",
                }:
                    job.terminal = True
                    if (
                        data.get("state") == "completed"
                        and not job.retained
                        and job.collection_expires is None
                    ):
                        job.collection_expires = self.results.clock() + self.results.ttl
                if (
                    action == "status"
                    and data.get("state") == "completed"
                    and data.get("terminal") is True
                ):
                    async with job.lock:
                        if job.retained:
                            return self._page(job_id, job, parsed)
                        try:

                            async def fetch(cursor):
                                return await self._send(
                                    target,
                                    instance,
                                    {
                                        "action": "status",
                                        "job_id": job_id,
                                        "page_size": 500,
                                        "cursor": cursor,
                                    },
                                    deadline,
                                )

                            result = await collect_result(
                                response, job_id, fetch, job.bind_observation
                            )
                            if (
                                job.collection_expires is None
                                or job.collection_expires <= self.results.clock()
                            ):
                                self.results.settle(job_id, owner)
                                job.retained = True
                                job.collection_expires = None
                                return self._page(job_id, job, parsed)
                            self.results.complete(
                                job_id,
                                owner,
                                result,
                                baseline=job.action == "capture_baseline"
                                and baseline_eligible(result),
                                comparison_id=job.baseline_id,
                                comparison_token=job.baseline_token,
                            )
                            job.retained = True
                            job.collection_expires = None
                        except (TimeoutError, ConnectionError):
                            return {
                                **self.error(
                                    "analysis_collection_interrupted",
                                    "Retry status with this job_id to collect the completed analysis.",
                                ),
                                "job_id": job_id,
                            }
                        except (InconsistentResult, RetentionRefused):
                            self.results.settle(job_id, owner)
                            job.retained = True
                            job.collection_expires = None
                            return self.error(
                                "analysis_result_inconsistent",
                                "The completed native result could not be collected as one bounded source observation.",
                            )
                    return self._page(job_id, job, parsed)
                if data.get("state") in {"failed", "canceled"} and data.get("terminal") is True:
                    self.results.settle(job_id, owner)
            else:
                response = {**response, "job_id": job_id}
                if (
                    action in {"analyze", "capture_baseline"}
                    and response.get("error") == "script_quality_unavailable"
                    and isinstance(data, dict)
                    and isinstance(data.get("reason"), str)
                    and data.get("reason")
                    in {
                        "analysis_process_unsettled",
                        "installation_manifest_limit",
                        "unowned_host_manifest",
                        "linked_host_path",
                        "host_source_limit",
                        "analysis_capacity_unavailable",
                        "analysis_consent_required",
                        "analyzer_unavailable",
                        "analysis_host_update_required",
                        "shipped_host_source_unavailable",
                        "host_files_missing",
                    }
                ):
                    # Only a known pre-admission refusal proves no process exists.
                    job.terminal = True
                    self.results.settle(job_id, owner)
        return response

    async def _send(
        self,
        target,
        instance,
        params,
        deadline,
        *,
        command="manage_script_quality",
        before_send=None,
    ):
        remaining = deadline - monotonic()
        if remaining <= 0:
            raise TimeoutError()
        check = None
        if target.authorize_public is not None:
            check = await target.authorize_public(command, params)
            check()
        if not target.is_current():
            raise ConnectionError("analysis_target_changed")
        remaining = deadline - monotonic()
        if remaining <= 0:
            raise TimeoutError()
        on_refusal = before_send() if before_send is not None else None
        response = await wait_for_dispatch(
            send_with_unity_instance(
                async_send_command_with_retry,
                instance,
                command,
                params,
                retry_on_reload=False,
                _deadline=deadline,
                **(
                    {"_expected_generation": target.transport_generation}
                    if getattr(target, "transport_generation", None)
                    else {}
                ),
                **({"_preserve_queue_refusal": True} if before_send is not None else {}),
            ),
            remaining,
            command=command,
            starting=params.get("action") in {"analyze", "capture_baseline"},
            on_refusal=on_refusal,
            deadline=deadline,
        )
        # Settle this attempt before rechecking access to its public response.
        refused = on_refusal is not None and isinstance(response, VerifiedNotDispatched)
        if refused:
            on_refusal()
        if not target.is_current():
            if refused and local_project_context.get() is not None:
                # Return only the local admission outcome for the retired target.
                return self.error(
                    "analysis_target_changed", "Project-bound analysis did not start."
                )
            raise ConnectionError("analysis_target_changed")
        if check is not None:
            check()
        return (
            response.model_dump(exclude_none=True)
            if isinstance(response, MCPResponse)
            else response
        )

    def _page(self, identity, job, options):
        record = self.results.record(identity, job.owner)
        if record is None:
            return self.error(
                "analysis_expired_or_evicted",
                "The retained result is unavailable; this identifier will not re-fetch or rerun native work.",
            )
        baseline = None
        if record.comparison is not None:
            baseline = self.results.record(record.comparison_id, job.owner, baseline=True)
            if (
                baseline is not None
                and baseline.metadata().get("source_token") != job.baseline_token
            ):
                baseline = None
        result = record.metadata()
        try:
            page = result_page(
                record,
                baseline,
                record.comparison if baseline else record.unclassified,
                result,
                identity=identity,
                owner=job.owner,
                secret=self._cursor_secret,
                size=options.get("page_size", 100),
                cursor=options.get("cursor"),
            )
        except InconsistentResult as error:
            return self.error(
                str(error),
                "The page cursor or retained result no longer matches this source and comparison view.",
            )
        data = {
            "job_id": identity,
            "analysis_id": identity,
            "state": "completed",
            "terminal": True,
            "result": page,
        }
        if job.action == "capture_baseline":
            receipt = baseline_receipt(identity, result)
            data.update(
                baseline_id=receipt["baseline_id"],
                baseline_timing=receipt["baseline_timing"],
                baseline_reason=receipt["reason"],
            )
        return {"success": True, "data": data}

    @staticmethod
    def error(code: str, message: str):
        return {"success": False, "code": code, "error": message}

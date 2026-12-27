"""Explicitly wait for one native suite with bounded cancellation finalization."""

from time import monotonic, sleep
from collections.abc import Callable
from typing import Final, Literal

import click
from cli.utils.connection import (
    UnityCommandError,
    SuiteTransportError,
    UnityConnectionError,
    not_dispatched,
)
from models.unity_response import result_delivery_uncertain, start_was_refused
from pydantic import BaseModel, ConfigDict, JsonValue

TERMINAL: Final = frozenset({"succeeded", "failed", "timed_out", "cancelled"})
SuiteRequest = Callable[[dict[str, JsonValue], float], dict[str, JsonValue]]


class SuiteObservation(BaseModel):
    """The response boundary proves suite identity and lifecycle status."""

    model_config = ConfigDict(frozen=True, extra="ignore")
    suite_id: str
    status: Literal["running", "succeeded", "failed", "timed_out", "cancelled"]


class _UnconfirmedSuite(ValueError):
    """The ID may belong to a different invocation."""


def _report(
    response: dict[str, JsonValue], parameters: dict[str, JsonValue]
) -> dict[str, JsonValue]:
    """Reject malformed or misrouted observations instead of treating them as completion."""
    data = response.get("data")
    if not isinstance(data, dict):
        message = "Suite response has no report"
        raise ValueError(message)
    observation = SuiteObservation.model_validate(data)
    if observation.suite_id != parameters["suite_id"]:
        message = "Suite response identity does not match the requested suite"
        raise ValueError(message)
    suite = data.get("suite")
    if (
        not isinstance(suite, dict)
        or suite.get("name") != parameters["name"]
        or any(
            type(data.get(key)) is not int or data[key] != parameters[key]
            for key in ("repeat_count", "timeout_seconds")
        )
        or "source_revision" not in data
        or data["source_revision"] != parameters.get("source_revision")
    ):
        raise _UnconfirmedSuite("Suite request identity could not be confirmed")
    return data


def _unsent(exc: BaseException) -> bool:
    return (
        isinstance(exc, SuiteTransportError)
        and exc.unsent
        or isinstance(exc, UnityCommandError)
        and not_dispatched(exc.response)
    )


def _outcome_unknown(exc: BaseException) -> bool:
    if isinstance(exc, SuiteTransportError):
        return not exc.answered and not exc.unsent
    if isinstance(exc, UnityCommandError):
        return result_delivery_uncertain(exc.response.get("data"))
    return isinstance(exc, UnityConnectionError)


def _detail(exc: BaseException) -> str:
    if isinstance(exc, KeyboardInterrupt):
        return "Interrupted"
    if isinstance(exc, UnityCommandError):
        if result_delivery_uncertain(exc.response.get("data")):
            return "Suite request outcome unknown"
        if _unsent(exc):
            from models.connection_diagnosis import no_unity_instances_response

            refusal = no_unity_instances_response()
            if exc.response == refusal:
                return refusal["error"]
            return "Suite request not dispatched"
    if isinstance(exc, (SuiteTransportError, UnityCommandError, _UnconfirmedSuite)):
        return str(exc)
    if isinstance(exc, UnityConnectionError):
        return "Suite connection failed"
    return "Invalid suite report"


def wait_for_suite(
    request: SuiteRequest,
    parameters: dict[str, JsonValue],
    *,
    timeout_seconds: int,
    cleanup_wait_seconds: int,
    poll_interval_seconds: float,
    request_timeout: int,
    deadline: float | None = None,
) -> dict[str, JsonValue]:
    """Start once. Only a matching running receipt authorizes bounded cleanup."""
    suite_id = str(parameters["suite_id"])
    now = monotonic()
    if deadline is None:
        deadline = now + timeout_seconds
    if now >= deadline:
        raise UnityCommandError(
            {
                "success": False,
                "code": "suite_deadline_exceeded",
                "error": "Suite execution deadline expired before dispatch.",
                "data": {"dispatch": "not_dispatched"},
            }
        )
    unresolved: dict[str, JsonValue] = {"suite_id": suite_id, "status": "unknown", "scenarios": []}
    last = unresolved
    client_error: str | None = None
    cancelling = False
    cancellation_sent = False
    unanswered: str | None = None
    try:
        last = _report(request(parameters, min(request_timeout, deadline - now)), parameters)
    except UnityCommandError as exc:
        if exc.response.get("code") == "job_identity_unconfirmed":
            # Read the submitted ID first. Never cancel on an ID alone.
            client_error = "Suite start identity was not confirmed"
        elif start_was_refused(exc.response) or not result_delivery_uncertain(
            exc.response.get("data")
        ):
            raise
    except UnityConnectionError as exc:
        if isinstance(exc, SuiteTransportError) and (exc.unsent or exc.answered):
            raise
        unanswered = _detail(exc)
    except KeyboardInterrupt:
        client_error = "Interrupted"
    except ValueError as exc:
        return {**unresolved, "client_error": _detail(exc)}
    cleanup_deadline = monotonic() + cleanup_wait_seconds if client_error else None
    if cleanup_deadline is not None:
        deadline = cleanup_deadline
    if last is unresolved:
        click.echo(f"Suite start was not confirmed; observing suite {suite_id}.", err=True)
    while True:
        if last.get("status") in TERMINAL:
            # Observation can finish after a timely send. Preserve the receipt
            # without cancelling a terminal job or claiming a timely success.
            if client_error is None and monotonic() >= deadline:
                return {
                    **last,
                    "native_status": last["status"],
                    "client_error": "Client suite execution deadline exceeded",
                }
            return last if client_error is None else {**last, "client_error": client_error}
        remaining = deadline - monotonic()
        first_cancel = False
        if remaining <= 0:
            if not cancelling:
                client_error = client_error or "Client suite execution deadline exceeded"
                if last is unresolved:
                    return {
                        **unresolved,
                        "client_error": client_error
                        + "; suite identity unconfirmed"
                        + (f": {unanswered}" if unanswered else ""),
                    }
                first_cancel = cancelling = True
                if cleanup_deadline is None:
                    remaining = cleanup_wait_seconds
                    deadline = monotonic() + remaining
                else:
                    deadline = cleanup_deadline
                    remaining = deadline - monotonic()
                    if remaining <= 0:
                        continue
                unanswered = None
            else:
                message = (
                    "finalization was not observed"
                    if cancellation_sent
                    else "cancellation was not dispatched"
                )
                return {
                    **last,
                    "client_error": f"{client_error}; {message} within cleanup grace"
                    + (f": {unanswered}" if unanswered else ""),
                }
        send_cancel = cancelling and not cancellation_sent
        try:
            if not first_cancel:
                sleep(min(poll_interval_seconds, remaining))
                remaining = deadline - monotonic()
                if remaining <= 0:
                    continue
            last = _report(
                request(
                    {
                        "action": "suite_cancel" if send_cancel else "suite_status",
                        "suite_id": suite_id,
                    },
                    min(request_timeout, remaining),
                ),
                parameters,
            )
            cancellation_sent = cancelling
            unanswered = None
            if client_error and not cancelling:
                deadline = monotonic()
        except _UnconfirmedSuite as exc:
            return {**unresolved, "client_error": _detail(exc)}
        except (UnityConnectionError, UnityCommandError, ValueError, KeyboardInterrupt) as exc:
            detail = _detail(exc)
            if _unsent(exc):
                unanswered = detail
                continue
            if send_cancel:
                cancellation_sent = True
                client_error = f"{client_error}; cancellation receipt unavailable: {detail}"
                if isinstance(exc, KeyboardInterrupt):
                    return {**last, "client_error": client_error}
                continue
            if _outcome_unknown(exc):
                unanswered = detail
                continue
            if cancellation_sent:
                return {
                    **last,
                    "client_error": f"{client_error}; finalization receipt unavailable: {detail}",
                }
            if last is unresolved:
                if isinstance(exc, KeyboardInterrupt) and cleanup_deadline is None:
                    client_error = detail
                    cleanup_deadline = deadline = monotonic() + cleanup_wait_seconds
                    continue
                return {**unresolved, "client_error": f"Suite identity unconfirmed: {detail}"}
            client_error = client_error or detail
            deadline = monotonic()

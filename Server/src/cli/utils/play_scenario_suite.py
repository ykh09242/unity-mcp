"""Explicitly wait for one native suite with bounded cancellation finalization."""

import math
from time import monotonic, sleep
from collections.abc import Callable
from typing import Final, Literal

import click
from cli.utils.connection import (
    UnityCommandError,
    UnityCommandTimeoutError,
    UnityConnectionError,
    not_dispatched,
)
from models.unity_response import result_delivery_uncertain, start_was_refused
from pydantic import BaseModel, ConfigDict, JsonValue

TERMINAL: Final = frozenset({"succeeded", "failed", "timed_out", "cancelled"})
SuiteRequest = Callable[[dict[str, JsonValue], int], dict[str, JsonValue]]


class SuiteObservation(BaseModel):
    """The response boundary proves suite identity and lifecycle status."""

    model_config = ConfigDict(frozen=True, extra="ignore")
    suite_id: str
    status: Literal["running", "succeeded", "failed", "timed_out", "cancelled"]


def _report(response: dict[str, JsonValue], suite_id: str) -> dict[str, JsonValue]:
    """Reject malformed or misrouted observations instead of treating them as completion."""
    data = response.get("data")
    if not isinstance(data, dict):
        message = "Suite response has no report"
        raise ValueError(message)
    observation = SuiteObservation.model_validate(data)
    if observation.suite_id != suite_id:
        message = "Suite response identity does not match the requested suite"
        raise ValueError(message)
    return data


def _unsent(exc: Exception) -> bool:
    """The server refused the request before dispatch, or asked for it again."""
    return isinstance(exc, UnityCommandError) and (
        not_dispatched(exc.response) or exc.response.get("hint") == "retry"
    )


def wait_for_suite(
    request: SuiteRequest,
    parameters: dict[str, JsonValue],
    *,
    timeout_seconds: int,
    cleanup_wait_seconds: int,
    poll_interval_seconds: float,
    request_timeout: int,
) -> dict[str, JsonValue]:
    """Start once, then observe one ID.

    Only an interruption, the deadline, an unconfirmed identity or an answered failure cancels
    the suite, once. A request that got no answer says nothing about the suite.
    """
    suite_id = str(parameters["suite_id"])
    deadline = monotonic() + timeout_seconds
    last: dict[str, JsonValue] = {"suite_id": suite_id, "status": "running", "scenarios": []}
    client_error: str | None = None
    cancelling = False
    cancellation_sent = False
    unconfirmed_start = False
    unanswered: str | None = None
    # Deliberately mutable: this loop accumulates the latest receipt and cancellation state.
    try:
        last = _report(request(parameters, min(request_timeout, timeout_seconds)), suite_id)
    except UnityCommandError as exc:
        if exc.response.get("code") == "job_identity_unconfirmed":
            # Admission was possible. Only clean up the ID we actually submitted.
            client_error = str(exc)
            deadline = monotonic()
        elif start_was_refused(exc.response) or not result_delivery_uncertain(
            exc.response.get("data")
        ):
            # A definite admission rejection did not reserve the Editor or start a child.
            raise
        else:
            unconfirmed_start = True
    except UnityCommandTimeoutError:
        unconfirmed_start = True
    except (UnityConnectionError, ValueError, KeyboardInterrupt) as exc:
        client_error = "Interrupted" if isinstance(exc, KeyboardInterrupt) else str(exc)
        deadline = monotonic()
    if unconfirmed_start:
        # The suite may be running, and its ID is the only handle on it.
        click.echo(f"Suite start was not confirmed; observing suite {suite_id}.", err=True)
    while True:
        if last.get("status") in TERMINAL and client_error is None:
            return last
        remaining = deadline - monotonic()
        if remaining <= 0 and not cancelling:
            client_error = client_error or "Client suite execution deadline exceeded"
            cancelling = True
            deadline = monotonic() + cleanup_wait_seconds
            try:
                last = _report(
                    request(
                        {"action": "suite_cancel", "suite_id": suite_id},
                        min(request_timeout, cleanup_wait_seconds),
                    ),
                    suite_id,
                )
                cancellation_sent = True
            except (
                UnityConnectionError,
                UnityCommandError,
                ValueError,
                KeyboardInterrupt,
            ) as exc:
                if _unsent(exc):
                    # A cancel that never reached the Editor is sent again below.
                    unanswered = str(exc)
                else:
                    cancellation_sent = True
                    client_error += "; cancellation receipt unavailable: " + str(exc)
            continue
        if last.get("status") in TERMINAL:
            return {**last, "client_error": client_error}
        if remaining <= 0:
            return {
                **last,
                "client_error": client_error
                + (
                    "; finalization was not observed within cleanup grace"
                    if cancellation_sent
                    else "; cancellation was not dispatched within cleanup grace"
                )
                + (f": {unanswered}" if unanswered else ""),
            }
        resend_cancel = cancelling and not cancellation_sent
        try:
            sleep(min(poll_interval_seconds, remaining))
            remaining = deadline - monotonic()
            if remaining <= 0:
                continue
            last = _report(
                request(
                    {
                        "action": "suite_cancel" if resend_cancel else "suite_status",
                        "suite_id": suite_id,
                    },
                    max(1, min(request_timeout, math.ceil(remaining))),
                ),
                suite_id,
            )
            cancellation_sent = cancelling
            unanswered = None
        except (UnityConnectionError, UnityCommandError, ValueError, KeyboardInterrupt) as exc:
            detail = "Interrupted" if isinstance(exc, KeyboardInterrupt) else str(exc)
            if resend_cancel:
                if _unsent(exc):
                    unanswered = detail
                    continue
                cancellation_sent = True
                client_error += "; cancellation receipt unavailable: " + detail
                if isinstance(exc, KeyboardInterrupt):
                    # A second interruption ends the wait.
                    return {**last, "client_error": client_error}
                continue
            if (
                _unsent(exc)
                or isinstance(exc, UnityConnectionError)
                or isinstance(exc, UnityCommandError)
                and result_delivery_uncertain(exc.response.get("data"))
            ):
                # No answer says nothing about the suite: read the same ID again.
                unanswered = detail
                continue
            client_error = client_error or detail
            if cancellation_sent:
                return {
                    **last,
                    "client_error": client_error + "; finalization receipt unavailable: " + detail,
                }
            deadline = monotonic()

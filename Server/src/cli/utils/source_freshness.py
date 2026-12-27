"""Bind native CLI test starts to the same source protocol as MCP verification."""

import asyncio
from contextlib import nullcontext
import json
from time import monotonic

import click

from cli.utils.connection import UnityCommandError, UnityCommandTimeoutError, UnityConnectionError
from cli.utils.instance_inventory import canonical_job_selector, has_bound_selector, pin_editor
from cli.utils.project_context import exact_hash
from services import test_start_timing as timing


def start_diagnostics(config):
    if config.verbose and not timing.active():

        def emit(row):
            click.echo("test_start_timing " + json.dumps(row, separators=(",", ":")), err=True)

        return timing.capture(lambda: monotonic(), emit)
    return nullcontext()


async def prepare_test_start(params, config, *, deadline, send, inventory):
    selected = canonical_job_selector(config)
    if exact_hash(config.unity_instance) is None:
        try:
            selected = await asyncio.wait_for(
                pin_editor(config, inventory, job_target=True), max(0, deadline - monotonic())
            )
        except TimeoutError:
            raise UnityCommandError(
                {
                    "success": False,
                    "code": "editor_selection_unavailable",
                    "error": "Editor selection deadline expired; no tests were started.",
                }
            ) from None

    async def dispatch(command, arguments):
        nonlocal selected
        # Addressed probes already require the full hash. A plain import also
        # accepts literal project names, so pin it before the first such write.
        if command == "refresh_unity" and not has_bound_selector(selected):
            try:
                selected = await asyncio.wait_for(
                    pin_editor(selected, inventory, job_target=True), max(0, deadline - monotonic())
                )
            except (TimeoutError, UnityConnectionError, UnityCommandError):
                return {"success": False, "dispatch": "not_dispatched"}
        remaining = max(0, deadline - monotonic())
        if remaining <= 0 and command == "refresh_unity":
            return {"success": False, "dispatch": "not_dispatched"}
        try:
            return await asyncio.wait_for(
                send(command, arguments, selected, timeout=remaining), remaining
            )
        except UnityCommandTimeoutError as error:
            if command == "get_compile_job":
                # A timed-out status read has the same meaning as expiry
                # of the surrounding observer. A write can be uncertain.
                raise TimeoutError from error
            raise
        except UnityCommandError as error:
            from models.unity_response import start_was_refused

            if command == "refresh_unity" and start_was_refused(error.response):
                return error.response
            raise

    timing.step("source")
    if "source_token" in params:
        from services.test_selectors import bind_supported_test_start, TestCapabilityUnavailable

        try:
            params = await bind_supported_test_start(params, dispatch)
        except TestCapabilityUnavailable as error:
            raise UnityCommandError(error.refusal()) from error
        return params, selected

    async def permitted(_command, _arguments):
        # The HTTP server checks the live grants and optional project-root guard
        # independently on every native command; the CLI cannot confer authority.
        return True

    from services.source_freshness import observe_source_freshness

    evidence = await observe_source_freshness(
        dispatch,
        permitted,
        deadline=deadline,
        refresh_policy="if_needed",
        instance=selected.unity_instance,
    )
    if evidence.status != "observed_current":
        raise UnityCommandError(
            {
                "success": False,
                "code": "source_freshness_required",
                "error": "Current source compilation and loaded assemblies were not confirmed.",
                "data": {"source_freshness": evidence.model_dump(by_alias=True)},
                "hint": "Inspect the existing source/compile evidence before retrying; no tests were started.",
            }
        )
    if evidence.test_job_identity:
        from services.test_selectors import bind_test_start

        params = bind_test_start(params, evidence.session_id)
    return (
        {**params, "source_token": evidence.source_token, "require_source_freshness": True},
        selected,
    )

"""Connection utilities for CLI to communicate with Unity via MCP server."""

from __future__ import annotations
import asyncio
from collections.abc import Iterator
from contextlib import contextmanager
from contextvars import ContextVar
from dataclasses import dataclass
import functools
import json
import math
import sys
from typing import Any, Callable, Dict, Final, Optional, TypeVar

import click
from typing import TYPE_CHECKING

if TYPE_CHECKING:
    import httpx

from cli.utils.config import get_config, CLIConfig
from cli.utils.input_errors import CLIInputError
from cli.utils.project_context import exact_hash, is_loopback
from core.local_auth import LOCAL_AUTH_HEADER, read_local_auth_token
from services import test_start_timing as timing
from services.animator_actions import guarded_animator_batch_member, guarded_animator_parameters
from services.execution_receipt_identity import ReceiptOptions
from services.test_selectors import is_test_cleanup, validate_test_selectors
from transport.command_timeout import MAX_COMMAND_TIMEOUT


def __getattr__(name: str):
    # Keep the existing module attribute available to callers substituting a transport.
    if name == "httpx":
        import httpx

        return httpx
    raise AttributeError(name)


class UnityConnectionError(Exception):
    """Raised when connection to Unity fails."""

    code = "connection_error"


class SuiteTransportError(UnityConnectionError):
    """Only fixed phase information crosses into persisted suite reports."""

    def __init__(self, *, unsent: bool = False, status: int | None = None):
        self.unsent = unsent
        self.answered = status is not None and 400 <= status < 500
        phase = "not dispatched" if unsent else "refused" if self.answered else "outcome unknown"
        suffix = f" (HTTP {status})" if status is not None else ""
        super().__init__(f"Suite request {phase}{suffix}")


class UnityCommandTimeoutError(UnityConnectionError):
    """Raised when a Unity command HTTP request times out."""


class InventoryError(UnityConnectionError):
    """Only fixed diagnostics cross the CLI inventory boundary."""

    messages = {
        "invalid_instance_inventory": "Instance discovery returned an invalid inventory.",
        "instance_authentication_rejected": "Authentication rejected; verify the selected server credentials.",
        "instance_discovery_failed": "Instance discovery failed; verify the server and authentication.",
    }

    def __init__(self, reason: str):
        super().__init__(self.messages[reason])
        self.reason = reason
        self.code = reason if reason == "invalid_instance_inventory" else "connection_error"


class UnityCommandError(Exception):
    """A completed Unity command failed, retaining its diagnostic payload."""

    def __init__(self, response: Dict[str, Any]):
        self.response = response
        super().__init__(response.get("error") or response.get("message") or "Unity command failed")


F = TypeVar("F", bound=Callable[..., Any])

PUBLIC_CONNECTION_ERROR: Final = "Unity MCP connection failed. Verify the server is running, reachable, and its local authentication token is available."


@dataclass
class _RemoteHostWarning:
    """Mutable notice state shared by one invocation and its async/worker contexts."""

    emitted: bool = False


_REMOTE_HOST_WARNING: Final[ContextVar[_RemoteHostWarning | None]] = ContextVar(
    "unity_mcp_remote_host_warning", default=None
)


@contextmanager
def remote_host_warning_scope() -> Iterator[None]:
    """Reset warning deduplication for every CLI invocation, including embedded callers."""
    token = _REMOTE_HOST_WARNING.set(_RemoteHostWarning())
    try:
        yield
    finally:
        _REMOTE_HOST_WARNING.reset(token)


def print_connection_error(error: UnityConnectionError, format_type: str) -> None:
    """Render setup/transport failures without echoing credentials in JSON mode."""
    from cli.utils.output import format_output, print_error

    if format_type == "json":
        # Exceptions and HTTP bodies can echo credentials. Keep the public
        # diagnostic fixed instead of serializing untrusted transport text.
        click.echo(
            format_output(
                {
                    "success": False,
                    "code": error.code,
                    "error": str(error)
                    if error.code == "invalid_instance_inventory"
                    else PUBLIC_CONNECTION_ERROR,
                },
                "json",
            )
        )
    else:
        print_error(str(error))


def handle_unity_errors(func: F) -> F:
    """Handle local input, failed Unity commands and transport errors consistently.

    Preserve completed command responses in the requested output format.
    JSON transport failures omit untrusted exception/response diagnostics;
    text transport failures retain their human stderr output. Both exit with code 1.
    Typed command input failures emit one JSON error with a stable code, or retain
    their human stderr diagnostic; JSON diagnostic text is capped at 1000 characters.

    Usage:
        @scene.command("active")
        @handle_unity_errors
        def active():
            config = get_config()
            result = run_command("manage_scene", {"action": "get_active"}, config)
            click.echo(format_output(result, config.format))
    """
    import click
    from cli.utils.output import format_output, print_error, print_info

    @functools.wraps(func)
    def wrapper(*args: Any, **kwargs: Any) -> Any:
        try:
            return func(*args, **kwargs)
        except CLIInputError as e:
            if get_config().format == "json":
                click.echo(
                    format_output(
                        {"success": False, "code": e.code, "error": str(e)[:1000]}, "json"
                    )
                )
            else:
                print_error(str(e))
                for hint in e.hints:
                    print_info(hint, err=True)
            sys.exit(1)
        except UnityCommandError as e:
            click.echo(format_output(e.response, get_config().format))
            sys.exit(1)
        except UnityConnectionError as e:
            print_connection_error(e, get_config().format)
            sys.exit(1)

    return wrapper  # type: ignore[return-value]


def warn_if_remote_host(config: CLIConfig) -> None:
    """Warn user if connecting to a non-localhost server.

    This is a security measure to alert users that connecting to remote
    servers exposes Unity control to potential network attacks.

    Args:
        config: CLI configuration with host setting
    """
    import click

    local_hosts = ("127.0.0.1", "localhost", "::1")
    if config.host.lower() not in local_hosts:
        state = _REMOTE_HOST_WARNING.get()
        if state is not None:
            if state.emitted:
                return
            state.emitted = True
        click.echo(
            "⚠️  Security Warning: Connecting to non-localhost server.\n"
            "   HTTP does not encrypt the launch token or Unity commands.\n"
            "   Use a trusted tunnel when connecting across machines.\n"
            "   Only proceed if you trust this network.\n",
            err=True,
        )


def _server_url(config: CLIConfig, path: str) -> str:
    """Build an HTTP endpoint authority, including raw IPv6 host literals."""
    host = config.host
    if ":" in host and not host.startswith("["):
        host = f"[{host}]"
    return f"http://{host}:{config.port}{path}"


def valid_project_target(config: CLIConfig, *, receipt_control: bool = False) -> bool:
    return is_loopback(config.host) and (
        receipt_control or exact_hash(config.unity_instance) is not None
    )


def _http_client(config: CLIConfig) -> httpx.AsyncClient:
    import httpx

    warn_if_remote_host(config)
    # A loopback launch token must never reach an intermediary selected by HTTP_PROXY.
    if is_loopback(config.host.strip("[]").lower().removesuffix(".")):
        return httpx.AsyncClient(trust_env=False, follow_redirects=False)
    return httpx.AsyncClient()


def _raise_structured_target_refusal(response: httpx.Response) -> None:
    """Preserve completed target-selection refusals for commands and inventory."""
    if response.status_code not in (404, 409):
        return
    try:
        failure = response.json()
    except (ValueError, RecursionError):
        return
    if isinstance(failure, dict) and failure.get("success") is False:
        raise UnityCommandError(failure)


def _raise_known_no_editor(response: httpx.Response) -> None:
    """Admit only the bounded, fixed no-session 503 contract; never echo HTTP diagnostics."""
    if response.status_code != 503 or len(response.content) > 4096:
        return
    try:
        failure = response.json()
    except (ValueError, RecursionError):
        return
    from models.connection_diagnosis import no_unity_instances_response

    expected = no_unity_instances_response()
    if (
        isinstance(failure, dict)
        and failure.get("success") is False
        and all(failure.get(key) == value for key, value in expected.items())
    ):
        raise UnityCommandError(expected)


def _raise_known_not_dispatched(response: httpx.Response) -> None:
    """Keep the server's proof that nothing reached the Editor; never echo HTTP diagnostics."""
    if response.status_code != 503 or len(response.content) > 4096:
        return
    try:
        failure = response.json()
    except (ValueError, RecursionError):
        return
    data = failure.get("data") if isinstance(failure, dict) else None
    if (
        isinstance(data, dict)
        and failure.get("success") is False
        and data.get("reason") == "command_not_dispatched"
        and data.get("dispatch") == "not_dispatched"
    ):
        raise UnityCommandError(
            {
                "success": False,
                "error": "The command was not dispatched to Unity.",
                "hint": "retry",
                "data": {"reason": "command_not_dispatched", "dispatch": "not_dispatched"},
            }
        )


def not_dispatched(response: Dict[str, Any]) -> bool:
    """Whether a failed request provably never reached the Editor, so it may be sent again.

    A refusal that names another project is an answer, not a gap, and stays final.
    """
    from models.unity_response import start_was_refused

    data = response.get("data")
    if isinstance(data, dict) and data.get("reason") == "project_context_mismatch":
        return False
    return start_was_refused(response) or (
        isinstance(data, dict)
        and data.get("reason") == "command_capacity"
        and response.get("hint") == "retry"
    )


def _validate_finite_numbers(value: object, path: str = "params") -> None:
    """Reject non-JSON numeric values locally without restricting signed finite values."""
    if isinstance(value, float) and not math.isfinite(value):
        raise CLIInputError("invalid_numeric_input", f"{path} must be a finite number.")
    if isinstance(value, dict):
        for key, item in value.items():
            _validate_finite_numbers(item, f"{path}.{str(key)[:100]}")
    elif isinstance(value, (list, tuple)):
        for index, item in enumerate(value):
            _validate_finite_numbers(item, f"{path}[{index}]")


def _protected_refusal():
    return UnityCommandError(
        {
            "success": False,
            "error": "Protected request was not dispatched.",
            "data": {"reason": "command_not_dispatched", "dispatch": "not_dispatched"},
        }
    )


def _contradictory_receipt_envelope(reply):
    """A nested handler cannot override a failed transport or supply its own receipt."""
    if not isinstance(reply, dict):
        return True

    def denies_success(envelope):
        # Inspect the receipt while the original positive claim is still visible.
        # A projected failure would otherwise make a contradictory pre-dispatch
        # receipt look like a genuine refusal and drop the protected lookup.
        receipt = envelope.get("execution_receipt")
        return (
            envelope.get("status", "success") != "success"
            or envelope.get("isError", False) is not False
            or envelope.get("_mcp_status", "complete") != "complete"
            or envelope.get("error") not in (None, "")
            or isinstance(receipt, dict)
            and receipt.get("status") == "not_dispatched"
        )

    nested = reply.get("result")
    if isinstance(nested, dict):
        if "execution_receipt" in nested:
            return True
        if "success" in reply and "success" in nested and reply["success"] is not nested["success"]:
            return True
        # Either layer can claim success, even if the other omits the flag.
        if nested.get("success") is True or reply.get("success") is True:
            return denies_success(reply) or denies_success(nested)
    # A legacy wrapper can imply success without either side saying success=True.
    # Validate both envelopes before normalization discards the original error.
    if "success" not in reply and reply.get("status") == "success":
        if isinstance(nested, dict) and "success" in nested:
            return False  # A normally wrapped handler failure stays a failure.
        return denies_success(reply) or isinstance(nested, dict) and denies_success(nested)
    return reply.get("success") is True and denies_success(reply)


def _verbose_output(message):
    try:
        click.echo(message, err=True)
    except (OSError, ValueError):
        # A failed diagnostic stream cannot settle or invalidate a command.
        pass


def require_valid_test_selectors(params: dict[str, Any]) -> None:
    """Give every first-party CLI test start the same local input error."""
    if error := validate_test_selectors(params):
        raise CLIInputError("invalid_test_selector", error)


def _build_timed_post(client, url, headers, payload, timeout, remaining_budget, *, refresh):
    """Encode the caller's data once. Leave only a numeric suffix for final handoff."""
    body = dict(payload)
    params = dict(body.pop("params"))
    if refresh:
        # Source preparation calculated this field before entering the CLI transport.
        params.pop("timeout_seconds", None)
    body["params"] = params  # Last object, so we never search user data for a placeholder.
    encoded = client.build_request("POST", url, json=body, headers=headers, timeout=timeout)
    if not encoded.content.endswith(b"}}"):
        raise ValueError("Unexpected command JSON encoding.")
    prefix = encoded.content[:-2]
    _, remaining = remaining_budget()

    async def content():
        yield prefix
        yield suffix

    # Reuse the JSON headers (including Content-Length) so HTTPX does not select
    # chunked encoding. Construct the stream and all headers before the last clock read.
    request = client.build_request(
        "POST", url, content=content(), headers=encoded.headers, timeout=remaining
    )
    now, remaining = remaining_budget()
    suffix = b"}}"
    if refresh or remaining > CLIConfig.timeout:
        native = min(remaining, MAX_COMMAND_TIMEOUT)
        suffix = (b"," if params else b"") + b'"timeout_seconds":' + str(native).encode() + suffix
    request.headers["Content-Length"] = str(len(prefix) + len(suffix))
    return request, (now, remaining)


async def send_command(
    command_type: str,
    params: Dict[str, Any],
    config: Optional[CLIConfig] = None,
    timeout: Optional[float] = None,
    *,
    execution: ReceiptOptions | None = None,
    _deadline: float | None = None,
) -> Dict[str, Any]:
    """Send a command to Unity via the MCP HTTP server.

    Args:
        command_type: The command type (e.g., 'manage_gameobject', 'manage_scene')
        params: Command parameters
        config: Optional CLI configuration
        timeout: Optional timeout override

    Returns:
        Response dict from Unity

    Raises:
        UnityConnectionError: If connection fails
    """
    cfg = config or get_config()
    if cfg.verbose and command_type.lower() == "run_tests" and not is_test_cleanup(params):
        from cli.utils.source_freshness import start_diagnostics
        from models.unity_response import start_was_refused

        with start_diagnostics(cfg):
            try:
                return await _send_command(
                    command_type, params, cfg, timeout, execution=execution, deadline=_deadline
                )
            except UnityCommandError as error:
                if start_was_refused(error.response):
                    timing.answer("not_dispatched")
                raise
    return await _send_command(
        command_type, params, cfg, timeout, execution=execution, deadline=_deadline
    )


async def _send_command(
    command_type,
    params,
    cfg,
    timeout=None,
    *,
    execution=None,
    deadline=None,
    observing_source=False,
):
    _validate_finite_numbers(params)
    native_command = command_type.lower()
    from cli.utils.followup import bind_followup_owner
    from transport.followup_target import needs_followup_target
    from cli.utils.compile_projection import (
        bind_compile_target,
        is_compile_request,
        project_compile_response,
    )
    from services.batch_member_checks import prepare_raw_command
    from services.compile_projection import bind_refresh_dispatch, refresh_refusal

    try:
        params = prepare_raw_command(native_command, params)
    except ValueError as error:
        raise click.UsageError(str(error)) from error
    suite_request = (
        execution is None
        and native_command == "manage_play_scenario"
        and params.get("action")
        in (
            "suite_run",
            "suite_status",
            "suite_cancel",
        )
    )
    starting_compile = is_compile_request(native_command, params)
    executing_batch = native_command in {"batch_execute", "batch_apply_preview"}
    submitted_job = (
        execution is None
        and native_command in {"manage_build", "manage_packages"}
        and needs_followup_target(native_command, params)
        and any(key in params for key in ("build_id", "query_id", "mutation_id"))
    )
    starting_tests = native_command == "run_tests" and not is_test_cleanup(params)
    if starting_tests:
        require_valid_test_selectors(params)

    guarded = cfg.expected_project_root is not None
    url = _server_url(cfg, "/api/context-command" if guarded else "/api/command")

    # All local CLI surfaces, including raw and project-guarded dispatch, send
    # native commands directly. Explicit runtime setters need a fail-closed wire action.
    try:
        if native_command == "manage_animation":
            params = guarded_animator_parameters(params)
        elif native_command in {
            "batch_execute",
            "batch_validate",
            "batch_apply_preview",
        } and isinstance(params.get("commands"), list):
            params = {
                **params,
                "commands": [
                    guarded_animator_batch_member(member) if isinstance(member, dict) else member
                    for member in params["commands"]
                ],
            }
    except ValueError as error:
        raise click.UsageError(str(error)) from error
    payload = {
        "type": command_type,
        "params": params,
    }

    if cfg.unity_instance:
        payload["unity_instance"] = cfg.unity_instance

    if execution is not None:
        execution.validate()
        if exact_hash(cfg.unity_instance) != execution.project_hash:
            raise CLIInputError("invalid_execution_options", "Execution receipt target mismatch.")
        if native_command == "get_execution_receipt" or (
            starting_tests and "source_token" not in params
        ):
            raise CLIInputError(
                "invalid_execution_options",
                "Receipt control cannot create receipts; protected test starts require an explicit source_token.",
            )
        payload["execution"] = {
            "version": 1,
            "store_id": execution.store_id,
            "project_hash": execution.project_hash,
            "retain_result": execution.retain_result,
        }
        if execution.idempotency_key is not None:
            payload["execution"]["idempotency_key"] = execution.idempotency_key

    if guarded:
        # Receipt controls authorize stored records without dispatching to a live Editor.
        if not valid_project_target(cfg, receipt_control=command_type == "get_execution_receipt"):
            raise click.UsageError(
                "Project context requires a local server and a complete explicit instance hash."
            )
        payload["expected_project"] = {"root": cfg.expected_project_root}

    supplied_mode = params.get("mode")
    has_job_identity = isinstance(supplied_mode, dict) and (
        "job_id" in supplied_mode or "job_session" in supplied_mode
    )
    source_admitted = (
        starting_tests
        and execution is None
        and ("source_token" not in params or not has_job_identity)
    )
    if starting_tests:
        from cli.utils import source_freshness

        started = source_freshness.monotonic()
        # A protected command already spent part of its budget on store discovery.
        if deadline is None:
            deadline = started + min(timeout or cfg.timeout, MAX_COMMAND_TIMEOUT)
        timing.begin(started, deadline)
        if source_admitted:
            params, cfg = await source_freshness.prepare_test_start(
                params,
                cfg,
                deadline=deadline,
                # A refresh wait can read the same job under a deadline. Only
                # a test preflight interprets that read as a capability probe.
                send=functools.partial(_send_command, deadline=deadline, observing_source=True),
                inventory=functools.partial(
                    list_unity_instances, deadline=deadline, clock=source_freshness.monotonic
                ),
            )
            payload["params"] = params
            payload["unity_instance"] = cfg.unity_instance
        timing.step("pre_send")

    def compile_transport_failure(refused=False):
        # Preserve classification without exposing a guarded response body.
        failure = {
            "success": False,
            "error": "Refresh was refused before dispatch."
            if refused
            else "Refresh acknowledgement unavailable. Inspect the original Editor before retrying.",
            "data": {"reason": "command_not_dispatched", "dispatch": "not_dispatched"}
            if refused
            else {"reason": "outcome_unknown"},
        }
        if starting_compile and execution is None and not observing_source and not refused:
            failure = project_compile_response(failure, params, recovery_instance, uncertain=True)
        return UnityCommandError(failure)

    recovery_instance = cfg.unity_instance

    def uncertain_batch():
        from cli.utils.batch_recovery import missing_batch_reply

        return UnityCommandError(missing_batch_reply(params, recovery_instance))

    def missing_job_reply(response):
        # The named CLI retained the submitted ID. Preserve independent dispatch
        # evidence even when the HTTP envelope cannot supply a usable receipt.
        return UnityCommandError(
            bind_followup_owner(
                native_command,
                params,
                {
                    "success": False,
                    "error": "Job reply unavailable.",
                    "data": {"reason": "outcome_unknown"},
                },
                cfg,
                response.headers.get("X-Unity-MCP-Accepting-Instance"),
            )
        )

    def uncertain_test_start(reason, http_status=None):
        from services.test_selectors import test_start_recovery

        mode = params.get("mode")
        recovery = test_start_recovery(
            mode.get("job_id") if isinstance(mode, dict) else None, recovery_instance
        )
        if execution is not None and execution.idempotency_key and "job_id" not in recovery["data"]:
            from cli.utils.execution_receipts import lookup_parameters

            recovery["data"]["next_read"] = {
                "tool": "get_execution_receipt",
                "params": lookup_parameters(
                    execution.store_id,
                    execution.project_hash,
                    None,
                    execution.idempotency_key,
                    True,
                ),
            }
        recovery["data"]["transport_failure"] = reason
        if http_status is not None:
            recovery["data"]["http_status"] = http_status
        return UnityCommandError(recovery)

    private_request = (
        execution is not None
        or observing_source
        or starting_tests
        or native_command in {"get_execution_receipt", "get_test_job"}
    )
    verbose = cfg.verbose and not (observing_source or native_command == "get_test_job")
    if verbose and private_request:
        _verbose_output("> POST <redacted>")
    elif verbose:
        visible = {**payload, "expected_project": "<redacted>"} if guarded else payload
        _verbose_output(f"> POST {url} {json.dumps(visible)}")

    from models.unity_response import normalize_unity_response, start_was_refused
    import httpx

    def remaining_budget():
        from cli.utils.source_freshness import monotonic

        now = monotonic()
        if now < deadline:
            return now, deadline - now
        if execution is not None:
            raise _protected_refusal()
        if native_command == "get_execution_receipt":
            raise UnityCommandTimeoutError("Receipt discovery deadline expired.")
        if native_command == "refresh_unity":
            raise compile_transport_failure(refused=True)
        if observing_source:
            raise UnityCommandTimeoutError("Source observation deadline expired.")
        if native_command in ("get_editor_state", "get_compile_job"):
            raise UnityCommandTimeoutError("Refresh observation deadline expired.")
        if not starting_tests:
            raise UnityCommandError(
                {
                    "success": False,
                    "code": "wait_deadline_exceeded",
                    "error": "The job wait expired before this request could be sent.",
                    "data": {"dispatch": "not_dispatched", "reason": "command_deadline_exceeded"},
                }
            )
        raise UnityCommandError(
            {
                "success": False,
                "code": "test_admission_deadline",
                "error": "Test admission expired before dispatch. No tests were started.",
                "data": {
                    "dispatch": "not_dispatched",
                    "reason": "command_deadline_exceeded",
                    "test_job_created": False,
                },
            }
        )

    entered_post = False
    try:
        async with _http_client(cfg) as client:
            headers = _auth_headers(cfg)
            # Verbose output, client startup and credentials can all block. Spend
            # the same absolute deadline here, before transport takes ownership.
            if deadline is not None:
                _, timeout = remaining_budget()

            # Only these unsigned requests own a derived native allowance.
            refresh = (
                deadline is not None and execution is None and native_command == "refresh_unity"
            )
            derived = refresh or (
                (source_admitted or native_command == "get_compile_job")
                and execution is None
                and timeout is not None
                and timeout > CLIConfig.timeout
                and "timeout_seconds" not in params
                and "timeoutSeconds" not in params
            )
            handoff = None
            if deadline is not None and derived:
                request, handoff = _build_timed_post(
                    client, url, headers, payload, timeout, remaining_budget, refresh=refresh
                )
            else:
                body = payload
                if derived:
                    native = min(timeout, MAX_COMMAND_TIMEOUT)
                    body = {**payload, "params": {**params, "timeout_seconds": native}}
                request = client.build_request(
                    "POST", url, json=body, headers=headers, timeout=timeout or cfg.timeout
                )
            if deadline is not None:
                now, remaining = handoff or remaining_budget()
                request.extensions["timeout"] = httpx.Timeout(remaining).as_dict()
                if execution is None and (starting_tests or native_command == "get_compile_job"):
                    # Cap server admission independently of the native execution
                    # timeout, including requests that omit the 300-second default.
                    request.headers["X-Unity-MCP-Admission-Timeout"] = str(remaining)
                if starting_tests:
                    timing.step("handoff", now)
            entered_post = True
            response = await client.send(request)
            if verbose:
                _verbose_output(
                    f"< {response.status_code}"
                    if guarded
                    or private_request
                    or suite_request
                    or (cfg.format == "json" and not 200 <= response.status_code < 300)
                    else f"< {response.status_code} {response.text}"
                )
            # Only the REST dispatcher's selection can strengthen a name or default.
            # A handler's failure body must never redirect a read to another project.
            accepting = response.headers.get("X-Unity-MCP-Accepting-Instance")
            if accepting and exact_hash(accepting) != accepting.lower():
                accepting = None
            if (
                accepting
                and (starting_tests or starting_compile or executing_batch)
                and exact_hash(recovery_instance) is None
            ):
                recovery_instance = accepting
            # A failed HTTP status may still carry the selection for a lost
            # start. Preserve it independently of whether the body is usable.
            response.raise_for_status()
            try:
                raw_result = response.json()
            except (ValueError, RecursionError) as error:
                if starting_compile:
                    raise compile_transport_failure() from None
                if starting_tests:
                    raise uncertain_test_start(type(error).__name__) from error
                if executing_batch:
                    raise uncertain_batch() from None
                if submitted_job:
                    raise missing_job_reply(response) from None
                raise
            if not isinstance(raw_result, dict):
                if submitted_job:
                    raise missing_job_reply(response)
                if executing_batch:
                    raise uncertain_batch()
                if starting_tests:
                    raise uncertain_test_start("invalid_start_response")
                if starting_compile:
                    raise compile_transport_failure()
            if native_command == "get_execution_receipt":
                # Control validation needs the original outer flags and identity.
                from models.response_limits import bound_response

                return bound_response(raw_result, command=(native_command, params))
            if (execution is not None or starting_compile) and _contradictory_receipt_envelope(
                raw_result
            ):
                if starting_tests:
                    raise uncertain_test_start("invalid_start_response")
                if not starting_compile:
                    raise UnityConnectionError("Protected request outcome unknown.")
                if refresh_refusal(raw_result) is None:
                    raise compile_transport_failure()
                # Keep the refusal without accepting the contradictory handler's
                # result or receipt. Only the outer REST layer can issue a receipt.
                result = bind_refresh_dispatch({}, raw_result)
                if execution is not None and "execution_receipt" in raw_result:
                    result["execution_receipt"] = raw_result["execution_receipt"]
                return result
            if observing_source:
                from services.test_selectors import normalize_capability_probe

                result = (
                    normalize_capability_probe(raw_result)
                    if native_command == "get_compile_job"
                    else normalize_unity_response(raw_result, command=(native_command, params))
                )
                if native_command == "refresh_unity":
                    result = bind_refresh_dispatch(result, raw_result)
                result = bind_compile_target(
                    result, raw_result, cfg.unity_instance, observation=True
                )
            elif native_command in {"get_test_job", "cancel_test_job"}:
                from services.test_selectors import normalize_requested_job

                result = normalize_requested_job(raw_result, params, command=native_command)
            else:
                native_reply = raw_result
                if starting_tests and execution is not None and "execution_receipt" in raw_result:
                    # The protected caller validates the REST receipt separately below.
                    # A genuine refusal must not create a native recovery address.
                    native_reply = {k: v for k, v in raw_result.items() if k != "execution_receipt"}
                result = normalize_unity_response(native_reply, command=(native_command, params))
                if native_command == "refresh_unity":
                    result = bind_refresh_dispatch(result, raw_result)
                if native_command == "get_compile_job":
                    result = bind_compile_target(
                        result, raw_result, cfg.unity_instance, observation=True
                    )
            if executing_batch:
                from cli.utils.batch_recovery import incomplete_batch, missing_batch_reply
                from services.batch_member_checks import check_raw_batch

                missing = incomplete_batch(result, raw_result, params)
                if missing == "malformed":
                    raise uncertain_batch()
                if missing == "lost":
                    return missing_batch_reply(params, recovery_instance, result)
                result = check_raw_batch(
                    result,
                    params,
                    recovery_instance,
                    original_envelope=raw_result,
                    compile_projector=project_compile_response,
                )
            if starting_tests and (
                not isinstance(result, dict) or type(result.get("success")) is not bool
            ):
                raise uncertain_test_start("invalid_start_response")
            # The receipt owner negotiates the native ID after admitting the original fingerprint.
            from models.unity_response import checked_job_receipt

            result = checked_job_receipt(native_command, params, result)
            if starting_compile and not observing_source:
                if not isinstance(result, dict) or type(result.get("success")) is not bool:
                    raise compile_transport_failure()
                result = bind_compile_target(result, raw_result, cfg.unity_instance)
                if execution is None:
                    result = project_compile_response(result, params, recovery_instance)
            if starting_tests and (execution is None or has_job_identity or result["success"]):
                from services.test_selectors import project_test_start

                mode = params.get("mode")
                projected = project_test_start(
                    result,
                    mode.get("job_id") if isinstance(mode, dict) else None,
                    recovery_instance,
                )
                if (
                    execution is not None
                    and not has_job_identity
                    and result["success"]
                    and not projected["success"]
                ):
                    result = uncertain_test_start("missing_native_job_id").response
                else:
                    result = projected
            if execution is not None and isinstance(raw_result, dict) and isinstance(result, dict):
                if "execution_receipt" in raw_result:
                    result = {**result, "execution_receipt": raw_result["execution_receipt"]}
            if source_admitted and isinstance(result, dict):
                result["unity_instance"] = cfg.unity_instance
            # Protected acknowledgements require the matching, completed receipt.
            # The receipt owner has the final say after validating its metadata.
            if starting_tests and execution is None:
                if result.get("success") is True:
                    timing.answer("acknowledged")
                elif not_dispatched(result):
                    timing.answer("not_dispatched")
                elif result.get("error") != "test_start_not_confirmed":
                    timing.answer("refused")
            if execution is None and isinstance(result, dict):
                result = bind_followup_owner(
                    native_command,
                    params,
                    result,
                    cfg,
                    response.headers.get("X-Unity-MCP-Accepting-Instance"),
                )
            return result
    except (UnityCommandError, UnityCommandTimeoutError):
        raise
    except httpx.HTTPStatusError as e:
        _raise_known_no_editor(e.response)
        if submitted_job and e.response.status_code in {500, 502, 503, 504}:
            _raise_known_not_dispatched(e.response)
            try:
                failure = e.response.json()
            except (ValueError, RecursionError):
                failure = None
            if not isinstance(failure, dict) or not start_was_refused(failure):
                raise missing_job_reply(e.response) from None
        if execution is not None or (
            (starting_tests or starting_compile or executing_batch)
            and e.response.status_code in {500, 502, 503, 504}
        ):
            try:
                rejected = e.response.json()
            except (ValueError, RecursionError):
                rejected = None
            if (
                execution is not None
                and isinstance(rejected, dict)
                and rejected.get("success") is False
                and start_was_refused(rejected)
            ):
                if starting_tests:
                    timing.answer("not_dispatched")
                raise _protected_refusal() from None
            if starting_compile:
                raise compile_transport_failure(refresh_refusal(rejected) is not None) from None
            if executing_batch:
                if isinstance(rejected, dict) and start_was_refused(rejected):
                    raise UnityCommandError(
                        {
                            "success": False,
                            "error": "The batch was not dispatched to Unity.",
                            "data": {"dispatch": "not_dispatched"},
                        }
                    ) from None
                raise uncertain_batch() from None
            if not starting_tests:
                raise UnityConnectionError("Protected request outcome unknown.") from None
            if (
                execution is None
                and isinstance(rejected, dict)
                and isinstance(rejected.get("data"), dict)
                and rejected["data"].get("dispatch") == "not_dispatched"
            ):
                timing.answer("not_dispatched")
                raise UnityCommandError(rejected) from e
            raise uncertain_test_start(type(e).__name__, e.response.status_code) from e
        _raise_known_not_dispatched(e.response)
        if suite_request:
            if e.response.status_code in (404, 409):
                try:
                    _raise_structured_target_refusal(e.response)
                except UnityCommandError as refusal:
                    if not_dispatched(refusal.response):
                        raise UnityCommandError(
                            {
                                "success": False,
                                "error": "Suite target unavailable",
                                "data": {"dispatch": "not_dispatched"},
                            }
                        ) from None
            raise SuiteTransportError(status=e.response.status_code) from None
        if guarded:
            raise UnityConnectionError(
                "Project context request refused; verify the selected local server supports guarded commands."
            ) from None
        _raise_structured_target_refusal(e.response)
        raise UnityConnectionError(
            f"HTTP error from server: {e.response.status_code} - {e.response.text}"
        )
    except Exception as error:
        # Pool acquisition and connection setup happen before HTTP can send a body.
        # A write or read timeout may follow an accepted command.
        unsent = not entered_post or isinstance(
            error, (httpx.ConnectError, httpx.ConnectTimeout, httpx.PoolTimeout)
        )
        if suite_request:
            raise SuiteTransportError(unsent=unsent) from None
        if unsent:
            if starting_compile or (observing_source and native_command == "refresh_unity"):
                raise compile_transport_failure(refused=True) from None
            if starting_tests:
                timing.answer("not_dispatched")
            if execution is not None:
                raise _protected_refusal() from None
            if starting_tests:
                raise UnityCommandError(
                    {
                        "success": False,
                        "code": "test_job_transport_error",
                        "error": PUBLIC_CONNECTION_ERROR,
                        "data": {"dispatch": "not_dispatched", "test_job_created": False},
                        "hint": "No tests were started. Check the connection before retrying.",
                    }
                ) from None
        if isinstance(error, httpx.ConnectError):
            raise UnityConnectionError(
                f"Cannot connect to Unity MCP server at {cfg.host}:{cfg.port}. "
                f"Make sure the server is running and Unity is connected.\n"
                f"Error: {error}"
            ) from error
        if (
            not unsent
            and (starting_tests or starting_compile or executing_batch)
            and isinstance(
                error,
                (
                    httpx.TimeoutException,
                    httpx.ReadError,
                    httpx.WriteError,
                    httpx.DecodingError,
                    httpx.RemoteProtocolError,
                ),
            )
        ):
            if starting_compile:
                raise compile_transport_failure() from None
            if executing_batch:
                raise uncertain_batch() from None
            raise uncertain_test_start(type(error).__name__) from error
        if isinstance(error, httpx.TimeoutException):
            raise UnityCommandTimeoutError(
                f"Connection to Unity timed out after {timeout or cfg.timeout}s. "
                f"Unity may be busy or unresponsive."
            ) from error
        if guarded:
            raise UnityConnectionError(
                "Project context request failed; inspect the selected server before retrying."
            ) from None
        raise UnityConnectionError(f"Unexpected error: {error}") from error


def run_command(
    command_type: str,
    params: Dict[str, Any],
    config: Optional[CLIConfig] = None,
    timeout: Optional[float] = None,
    *,
    deadline: float | None = None,
) -> Dict[str, Any]:
    """Synchronous wrapper for send_command.

    Args:
        command_type: The command type
        params: Command parameters
        config: Optional CLI configuration
        timeout: Optional timeout override

    Returns:
        Response dict from Unity

    Raises:
        UnityCommandError: If Unity explicitly reports a failed operation.
        UnityConnectionError: If the request cannot complete.
    """
    # Wait loops pass the original monotonic deadline. Standalone relative
    # timeouts start here and still cover client creation, headers and encoding.
    if deadline is not None:
        request = send_command(command_type, params, config, timeout, _deadline=deadline)
    elif timeout is not None and command_type in (
        "manage_editor",
        "get_test_job",
        "manage_play_scenario",
        "get_editor_state",
        "get_compile_job",
    ):
        from cli.utils.source_freshness import monotonic

        request = send_command(
            command_type, params, config, timeout, _deadline=monotonic() + timeout
        )
    else:
        request = send_command(command_type, params, config, timeout)
    response = asyncio.run(request)
    if isinstance(response, dict) and response.get("success") is False:
        raise UnityCommandError(response)
    return response


async def check_connection(config: Optional[CLIConfig] = None) -> bool:
    """Check if we can connect to the Unity MCP server.

    Args:
        config: Optional CLI configuration

    Returns:
        True if connection successful, False otherwise
    """
    cfg = config or get_config()
    url = _server_url(cfg, "/health")

    try:
        async with _http_client(cfg) as client:
            response = await client.get(url, timeout=min(cfg.timeout, 5))
            return response.status_code == 200
    except Exception:
        return False


def run_check_connection(config: Optional[CLIConfig] = None) -> bool:
    """Synchronous wrapper for check_connection."""
    return asyncio.run(check_connection(config))


async def list_unity_instances(
    config: Optional[CLIConfig] = None,
    *,
    target: dict | None = None,
    deadline: float | None = None,
    clock: Callable[[], float] | None = None,
) -> Dict[str, Any]:
    """Return a validated public inventory and, when supported, selection evidence."""
    cfg = config or get_config()
    url = _server_url(cfg, "/api/instances")
    from cli.utils.instance_inventory import InstanceInventory
    import httpx

    try:
        async with _http_client(cfg) as client:
            headers = {**_auth_headers(cfg), "Accept-Encoding": "identity"}
            for method in ("POST", "GET") if target is not None else ("GET",):
                request = client.build_request(
                    method,
                    url,
                    headers=headers,
                    json=target if method == "POST" else None,
                    timeout=min(cfg.timeout, 10),
                )
                if deadline is not None:
                    assert clock is not None
                    remaining = min(cfg.timeout, 10, deadline - clock())
                    if remaining <= 0:
                        raise TimeoutError
                    request.extensions["timeout"] = httpx.Timeout(remaining).as_dict()
                response = await client.send(request, stream=True)
                try:
                    if method == "POST" and response.status_code in (404, 405):
                        continue  # Older servers only support inventory listing.
                    if response.status_code in (401, 403):
                        raise InventoryError("instance_authentication_rejected")
                    response.raise_for_status()
                    try:
                        data = await InstanceInventory.read(response)
                    except ValueError:
                        raise InventoryError("invalid_instance_inventory") from None
                    if method == "GET":
                        data.pop("target_ready", None)
                        data.pop("selected_hash", None)
                        data.pop("selected_job_hash", None)
                    return data
                finally:
                    await response.aclose()
    except (TimeoutError, httpx.TimeoutException) as error:
        if deadline is not None and clock is not None and clock() >= deadline:
            raise TimeoutError from error
        raise InventoryError("instance_discovery_failed") from None
    except InventoryError:
        raise
    except (UnityConnectionError, httpx.HTTPError, OSError, ValueError):
        raise InventoryError("instance_discovery_failed") from None
    raise InventoryError("instance_discovery_failed")


def run_list_instances(config: Optional[CLIConfig] = None) -> Dict[str, Any]:
    """Synchronous wrapper for list_unity_instances."""
    return asyncio.run(list_unity_instances(config))


async def list_custom_tools(config: Optional[CLIConfig] = None) -> Dict[str, Any]:
    """List custom tools registered for the active Unity project."""
    cfg = config or get_config()
    url = _server_url(cfg, "/api/custom-tools")
    guarded = cfg.expected_project_root is not None
    target = None
    if guarded:
        from transport.local_project_context import project_root_digest

        digest = project_root_digest(cfg.expected_project_root)
        if not valid_project_target(cfg) or digest is None:
            raise CLIInputError(
                "invalid_project_target",
                "Project context requires a local server and a complete explicit instance hash.",
            )
        target = {"unity_instance": cfg.unity_instance, "expected_project_root_sha256": digest}
    params: Dict[str, Any] = {}
    if cfg.unity_instance:
        params["instance"] = cfg.unity_instance

    import httpx

    try:
        async with _http_client(cfg) as client:
            headers = _auth_headers(cfg)
            if target is None:
                response = await client.get(
                    url, params=params, headers=headers, timeout=cfg.timeout
                )
            else:
                response = await client.post(url, json=target, headers=headers, timeout=cfg.timeout)
            response.raise_for_status()
            result = response.json()
    except httpx.ConnectError as e:
        raise UnityConnectionError(
            f"Cannot connect to Unity MCP server at {cfg.host}:{cfg.port}. "
            f"Make sure the server is running and Unity is connected.\n"
            f"Error: {e}"
        )
    except httpx.TimeoutException:
        raise UnityConnectionError(
            f"Connection to Unity timed out after {cfg.timeout}s. "
            f"Unity may be busy or unresponsive."
        )
    except httpx.HTTPStatusError as e:
        _raise_structured_target_refusal(e.response)
        if guarded:
            raise UnityConnectionError(
                "Project context inventory request refused; verify the selected local server supports guarded inventory."
            ) from None
        _raise_known_no_editor(e.response)
        raise UnityConnectionError(
            f"HTTP error from server: {e.response.status_code} - {e.response.text}"
        )
    except Exception as e:
        if guarded:
            raise UnityConnectionError("Project context inventory request failed.") from None
        raise UnityConnectionError(f"Unexpected error: {e}")

    if guarded:
        if isinstance(result, dict) and result.get("success") is False:
            raise UnityCommandError(result)
        if (
            not isinstance(result, dict)
            or result.get("success") is not True
            or not isinstance(result.get("tools"), list)
        ):
            raise UnityConnectionError("Project context inventory returned an invalid response.")
    return result


def run_list_custom_tools(config: Optional[CLIConfig] = None) -> Dict[str, Any]:
    """Synchronous wrapper for list_custom_tools."""
    return asyncio.run(list_custom_tools(config))


def _auth_headers(config: CLIConfig) -> dict[str, str]:
    """Resolve the current launch credential immediately before each request."""
    # The doctor SDK uses its own HTTP client and resolves these headers in a worker.
    warn_if_remote_host(config)
    token = read_local_auth_token(config.host, config.port)
    if not token:
        raise UnityConnectionError(
            "Local authentication token not found. Start the local server first, or set "
            "UNITY_MCP_LOCAL_AUTH_TOKEN_FILE to its token file."
        )
    return {LOCAL_AUTH_HEADER: token}

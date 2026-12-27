from services.execution_receipt_context import (
    execution_owner,
    observe_native_result,
    own_future,
    submit_owned_executor,
)
from uuid import uuid4
from core.config import config
from core.server_build import RUNNING_SERVER
import contextlib
from concurrent.futures import ThreadPoolExecutor
from contextvars import Context, ContextVar
from dataclasses import dataclass, field, replace
from functools import partial
from hashlib import sha256
import errno
import json
import logging
import os
from pathlib import Path
from transport.legacy.port_discovery import (
    ConflictingProjectIdentity,
    PortDiscovery,
    checked_lock,
    discovery_checks,
    exact_project_instance,
    heartbeat_hash,
    heartbeat_time,
    match_bare_selector,
    matches_project_id,
    open_status_snapshot,
    stale_reload_is_ready,
)
import random
import re
import socket
import struct
import sys
import threading
import time
from typing import Any, Callable, Literal, TYPE_CHECKING, TypeVar
import weakref

from pydantic_core import from_json
from transport.json_decoder import decode_json
from transport.legacy.unframed_json import UnframedJsonBoundary
from models.response_limits import (
    MAX_RESPONSE_DEPTH,
    MAX_RESPONSE_NODES,
    ResponseOwner,
    bounded_json_profile,
)
from services.tools.shared_read_budget import SharedReadBudget

if TYPE_CHECKING:
    import asyncio
    from services.registry.operation_target import OperationTarget

_resync_pool: ContextVar["UnityConnectionPool | None"] = ContextVar(
    "stdio_resync_pool", default=None
)
_connection_selection: ContextVar["_ConnectionSelection | None"] = ContextVar(
    "stdio_connection_selection", default=None
)
_ConnectionResult = TypeVar("_ConnectionResult")


def run_with_connection_deadline(
    function: Callable[[], _ConnectionResult], deadline: float
) -> _ConnectionResult:
    """Carry a startup step's original budget into legacy selection and discovery."""
    selection = _ConnectionSelection(deadline)
    result = selection.run(function)
    selection.check()
    return result


def _discovery_deadline() -> float | None:
    from transport.command_timeout import stdio_request_deadline

    deadline = stdio_request_deadline.get()
    command_deadline = _command_deadline("discovery", {})
    if command_deadline is not None:
        deadline = min(deadline, command_deadline) if deadline is not None else command_deadline
    return deadline


async def run_discovery(
    function: Callable[..., _ConnectionResult],
    /,
    *args,
    owner_pool: "UnityConnectionPool | None" = None,
    **kwargs,
) -> _ConnectionResult:
    """Cancel only this metadata worker and retain existing receipt/operation ownership."""
    import asyncio

    deadline = _discovery_deadline()
    selection = _ConnectionSelection(deadline)
    bound = getattr(function, "__self__", None)
    pool = (
        owner_pool
        if isinstance(owner_pool, UnityConnectionPool)
        else bound
        if isinstance(bound, UnityConnectionPool)
        else None
    )
    if pool is not None:
        selection.pool_epoch = (pool, pool._selection_epoch)
    try:
        async with asyncio.timeout_at(deadline):
            # Close snapshots outstanding workers under this same admission fence.
            with pool._async_selection_lock if pool is not None else contextlib.nullcontext():
                selection.check()
                worker = submit_owned_executor(
                    asyncio.get_running_loop(),
                    None,
                    selection.run,
                    partial(function, *args, **kwargs),
                )
                if pool is not None:
                    pool._track_resync_worker(worker)
            worker.add_done_callback(_consume_async_exception, context=Context())
            result = await asyncio.shield(worker)
            selection.check()
            return result
    finally:
        selection.cancel()


from models.models import MCPResponse, UnityInstanceInfo
from models.capabilities import CapabilityConnection, WIRE_CAPABILITIES
from services.operation_permissions import JsonValue
from services.command_progress import (
    CAPABILITY,
    MAX_PROGRESS_BYTES,
    MAX_PROGRESS_FRAMES,
    CommandProgressUpdate,
    ProgressSink,
    ProgressSource,
)
from transport.blender_timeout import blender_command_timeout, SERVER_RESPONSE_GRACE
from transport.command_timeout import requested_command_timeout, configured_wait_timeout
from transport.legacy.stdio_port_registry import stdio_port_registry
from transport.legacy.stdio_auth import (
    StdioAdmissionRefused,
    StdioAuthentication,
    StdioAuthenticationError,
    StdioAuthenticatedSession,
    StdioLaunchMismatch,
    authenticate_stdio_session,
)
from transport.legacy.stdio_credentials import read_stdio_token
from transport.native_arbitration import (
    CAPABILITY as ARBITRATION_CAPABILITY,
    NativeArbitrationRequest,
    NativeArbitrationProtocolError,
    NativeNotStarted,
    claim_dispatch,
    track_dispatch,
    VerifiedNotDispatched,
    VerifiedQueueRefusal,
    decode_native_reply,
    valid_generation,
    may_retry_wire_attempt,
)
from transport.command_resume import (
    CAPABILITY as RESUME_CAPABILITY,
    CLOCK_CAPABILITY,
    ORIGIN_CAPABILITY,
    queued_origin,
    public_stdio_selection,
    CommandResumeProtocolError,
    CommandResumeInvocation,
    CommandResumeInterrupted,
    CommandResumeOwner,
    CommandResumeAbandoned,
    resume_eligible,
)

STDIO_CAPABILITIES = (
    CAPABILITY,
    ARBITRATION_CAPABILITY,
    RESUME_CAPABILITY,
    CLOCK_CAPABILITY,
    ORIGIN_CAPABILITY,
)

logger = logging.getLogger("mcp-for-unity-server")

# Module-level lock to guard global connection initialization
_connection_lock = threading.Lock()

# Maximum allowed framed payload size (128 MiB, including envelope overhead)
FRAMED_MAX = 128 * 1024 * 1024


@dataclass(frozen=True, slots=True)
class _StdioProgressAttempt:
    active: threading.Event
    sink: ProgressSink
    source: ProgressSource
    cancelled: threading.Event | None


class _ConnectionSelection:
    """Carry one caller's budget and cancellation through its blocking selection."""

    def __init__(self, deadline: float | None):
        self.deadline = deadline
        self.cancelled = threading.Event()
        self._publication_lock = threading.Lock()
        self.pool_epoch: tuple[UnityConnectionPool, int] | None = None
        self.inventory = None
        self.resolved = None
        self.project: tuple[str, str] | None = None
        self.allow_default_reselection = False

    def capture_inventory(self, inventory):
        # Pool publications replace the dictionary. Retain the snapshot used for the
        # initial selection even if a subsequent capacity check performs another scan.
        if self.inventory is None:
            self.inventory = inventory

    def cancel(self) -> None:
        with self._publication_lock:
            self.cancelled.set()

    @contextlib.contextmanager
    def publication(self):
        """Let cancellation and the brief publication transaction have one winner."""
        with self._publication_lock:
            self.check()
            yield

    def check(self) -> float | None:
        if self.cancelled.is_set():
            raise ConnectionError("Unity connection selection was cancelled")
        if self.pool_epoch is not None:
            pool, epoch = self.pool_epoch
            pool._check_selection_epoch(epoch)
        if self.deadline is not None and time.monotonic() >= self.deadline:
            raise TimeoutError("Unity command exceeded total deadline during connection selection")
        return self.deadline

    def wait_timeout(self) -> float:
        self.check()
        return (
            min(0.05, max(0.0, self.deadline - time.monotonic()))
            if self.deadline is not None
            else 0.05
        )

    def lock(self, lock):
        return checked_lock(lock, self.check)

    def run(
        self, function: Callable[..., _ConnectionResult], /, *args, **kwargs
    ) -> _ConnectionResult:
        token = _connection_selection.set(self)
        try:
            with discovery_checks(self.check):
                self.check()
                return function(*args, **kwargs)
        finally:
            _connection_selection.reset(token)


class _UnityProtocolError(ValueError):
    """A Unity greeting or response cannot be safely decoded or reused."""


class _StdioPreDispatchTimeout(TimeoutError):
    """This wire attempt expired before it could send a command payload."""


class _StdioTargetUnavailable(ConnectionError):
    """Selection failed before dispatch with a transport-owned reason."""

    def __init__(self, message: str, reason: str = "no_unity_session"):
        super().__init__(message)
        self.reason = reason


class _StdioProjectChanged(_StdioTargetUnavailable):
    """A previously selected project no longer owns the resolved endpoint."""


def _project_key(target: UnityInstanceInfo | None) -> tuple[str, str] | None:
    return (target.id, target.path) if target is not None else None


def _public_project() -> tuple[str, str] | None:
    selection = public_stdio_selection.get()
    return selection.project if selection is not None else None


def _remember_public_project(project: tuple[str, str] | None) -> None:
    # Publication is optional. Even a failed handshake can be followed by
    # another command in the same public callback.
    selection = public_stdio_selection.get()
    if selection is not None and selection.project is None:
        selection.project = project


def _require_project(expected: tuple[str, str] | None, target: UnityInstanceInfo | None) -> None:
    if expected is not None and _project_key(target) != expected:
        raise _StdioProjectChanged(
            f"Unity instance '{expected[0]}' is now advertised by another project",
            "stale_connection",
        )


def _bind_command_project(
    owner: CommandResumeOwner,
    target: UnityInstanceInfo | None,
    published: tuple[str, str] | None = None,
) -> None:
    _require_project(published, target)
    if owner.stdio_project is None:
        owner.stdio_project = _project_key(target)
        if owner.stdio_project is not None:
            owner.instance_id = owner.stdio_project[0]
    else:
        _require_project(owner.stdio_project, target)


class _AsyncAdmissionGate:
    """Track holders and waiters, including the release-to-resume handoff."""

    def __init__(self):
        import asyncio

        self._lock = asyncio.Lock()
        self._participants = 0

    async def acquire(self) -> bool:
        self._participants += 1
        acquired = False
        try:
            acquired = await self._lock.acquire()
            return acquired
        finally:
            if not acquired:
                self._participants -= 1

    def release(self) -> None:
        self._lock.release()
        self._participants -= 1

    def in_use(self) -> bool:
        return self._participants > 0

    def locked(self) -> bool:
        return self._lock.locked()


# Raw bytes and worst-case Unicode text coexist. Graph reservations use the
# existing process-wide retained ceiling, with proportional charges (not a fixed
# number of decoders). The sync worker alone owns and releases these reservations.
_stdio_decode_raw_budget = SharedReadBudget(max_bytes=5 * FRAMED_MAX + 4096)
_stdio_decode_graph_budget = SharedReadBudget()


def _decode_unity_response(data: bytes | bytearray, deadline: float | None = None) -> Any:
    """Bound structural work and graph allocation before invoking a JSON decoder."""
    raw_owner, graph_owner = ResponseOwner(), ResponseOwner()
    try:
        # Growing receive buffers retain spare allocation. Builtin descriptors
        # count that storage without invoking a subclass's __sizeof__ hook.
        raw_storage = (
            bytearray.__sizeof__(data) if isinstance(data, bytearray) else bytes.__sizeof__(data)
        )
        if not _stdio_decode_raw_budget.reserve(raw_owner, raw_storage + 4 * len(data) + 128):
            raise _UnityProtocolError("Unity response decode capacity unavailable")
        profile = bounded_json_profile(
            data, max_bytes=FRAMED_MAX, max_depth=MAX_RESPONSE_DEPTH, max_nodes=MAX_RESPONSE_NODES
        )
        if profile is None:
            raise _UnityProtocolError("Unity response exceeds structural limits")
        if deadline is not None and time.monotonic() >= deadline:
            raise TimeoutError("Unity command exceeded total deadline during response preparse")
        # Keys, scalar objects, containers and their slots fit the shared 512-byte
        # per-node estimate. Text's Unicode width bounds all decoded string data.
        text_charge = (
            4 * len(profile.text) + 128 if "\\u" in profile.text else sys.getsizeof(profile.text)
        )
        charge = 512 * profile.nodes + text_charge
        if not _stdio_decode_graph_budget.reserve(graph_owner, charge):
            raise _UnityProtocolError("Unity response decode capacity unavailable")
        try:
            return decode_json(data, fallback_text=profile.text, native_decoder=from_json)
        except ValueError as exc:
            # Decoder failures (including the process integer digit limit) make
            # this reply unobservable. Do not classify unrelated ValueErrors
            # from command handling as protocol failures.
            raise _UnityProtocolError(str(exc)) from exc
    finally:
        graph_owner.release()
        raw_owner.release()


def read_status_file(target_hash: str | None = None) -> dict | None:
    try:
        base_path = PortDiscovery.get_registry_dir()
        # Canonical hashes contain no glob/path syntax. Narrow enumeration to
        # their suffix, preserving newer legacy files that share that suffix.
        pattern = "unity-mcp-status-*.json"
        if target_hash and re.fullmatch(r"[0-9a-fA-F]{8}(?:[0-9a-fA-F]{8})?", target_hash):
            pattern = f"unity-mcp-status-*{target_hash}.json"
        status_files = [
            path
            for path in base_path.glob(pattern)
            if not target_hash or path.stem.endswith(target_hash)
        ]
        legacy_path = None
        if target_hash and re.fullmatch(r"[0-9a-f]{16}", target_hash):
            legacy_path = base_path / f"unity-mcp-status-{target_hash[:8]}.json"
            if legacy_path.is_file():
                status_files.append(legacy_path)
        # A single target needs no metadata stat; ambiguous suffixes and an
        # untargeted read retain the existing most-recent-file precedence.
        if len(status_files) > 1:
            status_files.sort(key=lambda path: path.stat().st_mtime, reverse=True)
        for path in status_files:
            with open_status_snapshot(path) as f:
                data = json.load(f)
            if path != legacy_path or heartbeat_hash(path, data)[0] == target_hash:
                return data
        return None
    except FileNotFoundError:
        logger.debug("Unity status file disappeared before it could be read")
        return None
    except json.JSONDecodeError as exc:
        logger.warning(f"Malformed Unity status file: {exc}")
        return None
    except OSError as exc:
        logger.warning(f"Failed to read Unity status file: {exc}")
        return None
    except Exception as exc:
        logger.debug(f"Preflight status check failed: {exc}")
        return None


@dataclass
class UnityConnection:
    """Manages the socket connection to the Unity Editor."""

    host: str = config.unity_host
    port: int = None  # Will be set dynamically
    sock: socket.socket = None  # Socket for Unity communication
    use_framing: bool = False  # Negotiated per-connection
    instance_id: str | None = None  # Instance identifier for reconnection
    auth_token_provider: Callable[[str], str | None] | None = field(default=None, repr=False)
    allow_legacy_auth: bool | None = None
    selected_target: UnityInstanceInfo | None = field(default=None, repr=False)
    session_generation: str | None = field(default=None, init=False)
    authenticated_session: StdioAuthenticatedSession | None = field(default=None, init=False)

    def __post_init__(self):
        """Set port from discovery if not explicitly provided"""
        if self.port is None:
            self.selected_target = get_unity_connection_pool().resolve_instance(self.instance_id)
            self.instance_id = self.selected_target.id
            self.port = self.selected_target.port
        self._io_lock = threading.RLock()
        self._active_commands = 0
        self._retired = False
        # Protected by the I/O lock. A missing snapshot cannot end an observed reload.
        self._reload_pending = False
        self._reload_observation_time: float | None = None
        self._pool_owner: weakref.ReferenceType[UnityConnectionPool] | None = None
        self._pool_epoch: int | None = None
        # Connection publication, liveness checks, close, and commands share one
        # lock. Lifecycle helpers are also called from a command transaction.
        self._conn_lock = self._io_lock
        self._resync_lock = threading.Lock()
        # Weak keys AND values avoid retaining a closed loop through a bound
        # asyncio.Lock. Active callers/completion callbacks retain their gate.
        self._async_admissions = weakref.WeakKeyDictionary()
        self._needs_tool_resync = False  # Set True after reconnection
        self._handshake_failure: (
            StdioAuthenticationError | _UnityProtocolError | TimeoutError | None
        ) = None
        self._progress_owner: _StdioProgressAttempt | None = None
        if self.allow_legacy_auth is None:
            self.allow_legacy_auth = os.environ.get("UNITY_MCP_STDIO_ALLOW_LEGACY") == "1"

    def _async_admission(self, loop: "asyncio.AbstractEventLoop") -> _AsyncAdmissionGate:
        """Share one worker admission per connection and event loop."""
        with self._resync_lock:
            reference = self._async_admissions.get(loop)
            gate = reference() if reference is not None else None
            if gate is None:
                gate = _AsyncAdmissionGate()
                self._async_admissions[loop] = weakref.ref(gate)
            return gate

    def claim_tool_resync(self) -> bool:
        """Claim reconnect metadata work without waiting for socket I/O."""
        with self._resync_lock:
            pending = self._needs_tool_resync
            self._needs_tool_resync = False
            return pending

    def _prepare_socket(self, sock: socket.socket) -> None:
        try:
            sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        except OSError as exc:
            logger.debug(f"Unable to set TCP_NODELAY: {exc}")

    def _detach_stdio_progress(self) -> None:
        """Release this wire attempt; the foreground invocation owns the sink."""
        owner, self._progress_owner = getattr(self, "_progress_owner", None), None
        if owner is not None:
            owner.active.clear()
            with contextlib.suppress(Exception):
                owner.sink.detach(owner.source)

    def _revoke_stdio_progress(self, cancelled: threading.Event) -> None:
        """Revoke only the cancelled attempt without taking its busy I/O lock."""
        owner = getattr(self, "_progress_owner", None)
        if owner is not None and owner.cancelled is cancelled:
            owner.active.clear()
            with contextlib.suppress(Exception):
                owner.sink.detach(owner.source)

    def _begin_stdio_progress(
        self,
        sink: ProgressSink | None,
        command_type: str,
        params: dict[str, Any],
        deadline: float | None,
        cancelled: threading.Event | None = None,
    ) -> tuple[str, bytes] | None:
        """Bind one opaque foreground sink while this command owns the I/O lock."""
        self._detach_stdio_progress()
        if sink is None or cancelled is not None and cancelled.is_set():
            return None
        session = self.authenticated_session
        commands = params.get("commands") if isinstance(params, dict) else None
        if (
            command_type != "batch_execute"
            or params.get("validate_only")
            or not isinstance(commands, list)
            or not 1 <= len(commands) <= 100
            or not self.use_framing
            or session is None
            or session.session_generation != self.session_generation
            or CAPABILITY not in session.capabilities
        ):
            return None
        command_id = str(uuid4())
        active = threading.Event()

        async def still_owned() -> bool:
            # The I/O owner clears this attempt-specific fence before response,
            # disconnect or reset. Never take its blocking lock on the SDK loop.
            return active.is_set() and (cancelled is None or not cancelled.is_set())

        source = ProgressSource(
            transport="stdio",
            command_id=command_id,
            session_id=session.session_id,
            generation=session.server_generation,
            user_id=None,
            expires_at=deadline,
            guard=still_owned,
        )
        try:
            bound = sink.bind(source)
        except Exception:
            bound = False
        if not bound:
            return None
        active.set()
        self._progress_owner = _StdioProgressAttempt(active, sink, source, cancelled)
        if cancelled is not None and cancelled.is_set():
            # Cancellation can win while bind runs on the worker, before its
            # source is published. Do not resurrect reporting during cleanup.
            self._revoke_stdio_progress(cancelled)
            return None
        prelude = json.dumps(
            {"type": "command_progress_begin", "version": 1, "id": command_id},
            separators=(",", ":"),
        ).encode("ascii")
        return command_id, prelude

    def connect(self, connect_timeout: float | None = None, deadline: float | None = None) -> bool:
        """Establish a connection to the Unity Editor."""
        if config.http_remote_hosted:
            raise RuntimeError("Legacy Unity connections are disabled in remote-hosted mode")
        selection = _connection_selection.get() or _ConnectionSelection(deadline)
        if selection.deadline is not None:
            deadline = (
                min(deadline, selection.deadline) if deadline is not None else selection.deadline
            )
        with selection.lock(self._conn_lock):
            self._handshake_failure = None
            if self._retired:
                return False
            if self.sock:
                return True
            self.session_generation = None
            self.authenticated_session = None
            self._detach_stdio_progress()
            caller_limited_io = False
            try:
                # Only an explicitly supplied address with no project selector is a raw dial.
                if self.instance_id is not None and self.selected_target is None:
                    try:
                        self.selected_target = get_unity_connection_pool().resolve_instance(
                            self.instance_id
                        )
                    except ConnectionError as exc:
                        raise StdioAuthenticationError(str(exc)) from exc
                    self.instance_id = self.selected_target.id
                if self.selected_target is not None and (
                    self.selected_target.id != self.instance_id
                    or self.selected_target.port != self.port
                ):
                    raise StdioAuthenticationError(
                        "Stdio endpoint does not match the selected project"
                    )
                # Bounded connect to avoid indefinite blocking
                if connect_timeout is None:
                    connect_timeout = float(getattr(config, "connection_timeout", 1.0))
                self._check_deadline(deadline)
                if deadline is not None:
                    remaining = max(0.0, deadline - time.monotonic())
                    caller_limited_io = remaining <= connect_timeout
                    connect_timeout = min(connect_timeout, remaining)
                # We trust config.unity_host (default 127.0.0.1) but future improvements
                # could dynamically prefer 'localhost' depending on OS resolver behavior.
                self.sock = socket.create_connection((self.host, self.port), connect_timeout)
                self._check_deadline(deadline)
                self._prepare_socket(self.sock)
                with self._resync_lock:
                    self._needs_tool_resync = True
                logger.debug(f"Connected to Unity at {self.host}:{self.port}")

                # Strict handshake: require FRAMING=1
                try:
                    require_framing = getattr(config, "require_framing", True)
                    handshake_timeout = float(getattr(config, "handshake_timeout", 1.0))
                    self.sock.settimeout(handshake_timeout)
                    buf = bytearray()
                    handshake_deadline = time.monotonic() + handshake_timeout
                    if deadline is not None:
                        caller_limited_io = deadline <= handshake_deadline
                        handshake_deadline = min(handshake_deadline, deadline)
                    while time.monotonic() < handshake_deadline and len(buf) < 512:
                        self._set_socket_deadline(self.sock, handshake_deadline)
                        # TCP can coalesce the greeting with the next frame.
                        # Consume only through LF, leaving framed bytes for
                        # their existing reader (including v2 authentication).
                        chunk = self.sock.recv(1)
                        self._check_deadline(handshake_deadline)
                        if not chunk:
                            raise ConnectionError(
                                "Connection closed before the stdio greeting was complete"
                            )
                        buf.extend(chunk)
                        if b"\n" in buf:
                            break
                    self._check_deadline(handshake_deadline)
                    if b"\n" not in buf:
                        raise _UnityProtocolError("Incomplete stdio greeting")
                    try:
                        text = bytes(buf).decode("ascii").strip()
                    except UnicodeDecodeError as error:
                        raise _UnityProtocolError("Stdio greeting must be ASCII") from error

                    expected = (
                        self.selected_target.listener_generation if self.selected_target else None
                    )
                    if text.startswith("WELCOME UNITY-MCP 2") or "AUTH=" in text:
                        if self.selected_target is not None and expected is None:
                            raise StdioLaunchMismatch(
                                "Selected Unity project has no authenticated listener generation"
                            )
                        session = authenticate_stdio_session(
                            self.sock,
                            text,
                            StdioAuthentication(
                                self.auth_token_provider or read_stdio_token,
                                handshake_deadline,
                                expected,
                            ),
                            capabilities=STDIO_CAPABILITIES,
                        )
                        self._check_deadline(handshake_deadline)
                        self.authenticated_session = session
                        self.session_generation = session.session_generation
                        self.use_framing = True
                        logger.debug("Authenticated stdio connection established")
                    else:
                        if expected is not None or (
                            self.selected_target is not None
                            and self.selected_target.status == "reloading"
                        ):
                            raise StdioLaunchMismatch(
                                "Selected Unity project has not advertised a ready legacy listener"
                            )
                        if not self.allow_legacy_auth:
                            raise StdioAuthenticationError(
                                "Unauthenticated legacy stdio requires explicit UNITY_MCP_STDIO_ALLOW_LEGACY=1"
                            )
                        if not re.fullmatch(r"WELCOME UNITY-MCP 1(?: FRAMING=1)?", text):
                            raise _UnityProtocolError("Unsupported stdio greeting")
                        if "FRAMING=1" in text:
                            self.use_framing = True
                            logger.warning(
                                "Unauthenticated legacy stdio enabled by explicit configuration"
                            )
                        elif require_framing:
                            # Best-effort plain-text advisory for legacy peers
                            with contextlib.suppress(Exception):
                                self._set_socket_deadline(self.sock, deadline)
                                self.sock.sendall(b"MCP for Unity requires FRAMING=1\n")
                                self._check_deadline(deadline)
                            raise _UnityProtocolError(
                                f"MCP for Unity requires FRAMING=1, got: {text!r}"
                            )
                        else:
                            self.use_framing = False
                            logger.warning(
                                "MCP for Unity handshake missing FRAMING=1; proceeding in legacy mode by configuration"
                            )
                finally:
                    self.sock.settimeout(config.connection_timeout)
                self._check_deadline(handshake_deadline)
                self._check_deadline(deadline)
                return True
            except Exception as e:
                # A socket timer can expire just before the monotonic clock reaches the
                # same bound. Preserve the cause when the caller supplied that bound.
                if isinstance(e, (StdioAuthenticationError, _UnityProtocolError)) or (
                    caller_limited_io and isinstance(e, TimeoutError)
                ):
                    self._handshake_failure = e
                logger.error(f"Failed to connect to Unity: {str(e)}")
                try:
                    if self.sock:
                        self.sock.close()
                except Exception:
                    pass
                self.sock = None
                self.session_generation = None
                self.authenticated_session = None
                self._detach_stdio_progress()
                return False

    def disconnect(self):
        """Close the connection to the Unity Editor."""
        with self._io_lock:
            self._detach_stdio_progress()
            self.authenticated_session = None
            self.session_generation = None
            if self.sock:
                try:
                    self.sock.close()
                except Exception as e:
                    logger.error(f"Error disconnecting from Unity: {str(e)}")
                finally:
                    self.sock = None
                    self.session_generation = None

    def _try_retire(self) -> bool:
        """Seal an idle pooled generation without interrupting running/queued I/O."""
        if not self._io_lock.acquire(blocking=False):
            return False
        try:
            # RLock is reentrant: discovery called from this command must not
            # mistake its own held lock for an idle connection.
            if self._active_commands:
                return False
            with self._resync_lock:
                for reference in self._async_admissions.values():
                    gate = reference()
                    if gate is not None and gate.in_use():
                        return False
                self._retired = True
            self.disconnect()
            return True
        finally:
            self._io_lock.release()

    def _ensure_live_connection(self) -> None:
        """Detect and discard cleanly-closed sockets before sending.

        A graceful domain reload closes the bridge's TCP connections (FIN), so a
        non-blocking peek sees EOF and lets send_command reconnect instead of
        writing to a dead socket. A half-open socket left without a FIN is not
        caught here; that case is bounded by the per-command deadline and the
        reloading-status preflight.
        """
        with self._io_lock:
            if not self.sock:
                return
            original_socket = self.sock
            original_timeout = original_socket.gettimeout()
            try:
                self.sock.setblocking(False)
                data = self.sock.recv(1, socket.MSG_PEEK)
                if not data:
                    raise ConnectionError("peer closed")
            except BlockingIOError:
                pass  # No data pending; socket is alive
            except Exception:
                logger.debug("Stale socket detected; will reconnect on next send")
                try:
                    self.sock.close()
                except Exception:
                    pass
                self.sock = None
                self.session_generation = None
                self.authenticated_session = None
                self._detach_stdio_progress()
            finally:
                if self.sock is original_socket:
                    original_socket.settimeout(original_timeout)

    def _read_exact(self, sock: socket.socket, count: int, deadline: float | None = None) -> bytes:
        return bytes(self._read_exact_buffer(sock, count, deadline))

    def _read_exact_buffer(
        self,
        sock: socket.socket,
        count: int,
        deadline: float | None = None,
        *,
        _prefix: bytearray | None = None,
    ) -> bytearray:
        """Grow only one receive slab ahead; keep the final payload buffer owned."""
        data = bytearray() if _prefix is None else _prefix
        received = len(data)
        receive_into = getattr(sock, "recv_into", None)
        while received < count:
            data.extend(b"\0" * min(65_536, count - received))
            with memoryview(data) as destination:
                while received < len(data):
                    self._set_socket_deadline(sock, deadline)
                    with destination[received:] as remaining:
                        if receive_into is not None:
                            size = receive_into(remaining)
                        else:
                            # Retain recv-only adapters used by legacy integrations.
                            chunk = sock.recv(len(remaining))
                            size = len(chunk)
                            remaining[:size] = chunk
                    self._check_deadline(deadline)
                    if not size:
                        raise ConnectionError("Connection closed before reading expected bytes")
                    received += size
        return data

    def _offer_stdio_progress(self, sink: ProgressSink, command_id: str, raw: bytearray) -> None:
        owner = getattr(self, "_progress_owner", None)
        if owner is None:
            return
        if (
            not owner.active.is_set()
            or owner.cancelled is not None
            and owner.cancelled.is_set()
            or owner.sink is not sink
            or owner.source.command_id != command_id
        ):
            return
        try:
            message = json.loads(raw)
        except (ValueError, UnicodeError):
            return
        if (
            not isinstance(message, dict)
            or set(message) != {"type", "id", "completed", "total", "stage"}
            or message["type"] != "command_progress"
            or message["id"] != command_id
            or type(message["completed"]) is not int
            or type(message["total"]) is not int
            or not 1 <= message["completed"] <= message["total"] <= 100
            or message["stage"] != "batch_items"
        ):
            return
        # The sink enforces the claimed total, monotonicity, foreground lifetime
        # and SDK-loop ownership. A notification failure never changes Unity work.
        with contextlib.suppress(Exception):
            sink.offer(
                CommandProgressUpdate(message["completed"], message["total"], "batch_items"),
                source=owner.source,
            )

    def receive_full_response(
        self,
        sock,
        buffer_size=config.buffer_size,
        deadline: float | None = None,
        *,
        _progress: ProgressSink | None = None,
        _progress_id: str | None = None,
    ) -> bytes | bytearray:
        """Receive a complete response from Unity, handling chunked data."""
        if self.use_framing:
            # Heartbeat semantics: the Unity editor emits zero-length frames while
            # a long-running command is still executing. We tolerate a bounded
            # number of these frames (or a small time window) before surfacing a
            # timeout to the caller so tools can retry or fail gracefully.
            heartbeat_limit = getattr(config, "max_heartbeat_frames", 16)
            heartbeat_window = getattr(config, "heartbeat_timeout", 2.0)
            heartbeat_started = time.monotonic()
            heartbeat_count = 0
            progress_frames = 0
            try:
                while True:
                    header = self._read_exact(sock, 8, deadline)
                    payload_len = struct.unpack(">Q", header)[0]
                    if payload_len == 0:
                        heartbeat_count += 1
                        logger.debug(f"Received heartbeat frame #{heartbeat_count}")
                        if (
                            heartbeat_count >= heartbeat_limit
                            or (time.monotonic() - heartbeat_started) > heartbeat_window
                        ):
                            raise TimeoutError(
                                "Unity sent heartbeat frames without payload within configured threshold"
                            )
                        continue
                    if payload_len > FRAMED_MAX:
                        raise _UnityProtocolError(f"Invalid framed length: {payload_len}")
                    if _progress is not None and _progress_id is not None:
                        prefix = self._read_exact_buffer(sock, min(4, payload_len), deadline)
                        if prefix == b"MCPG":
                            progress_frames += 1
                            remaining = payload_len - 4
                            if (
                                remaining > MAX_PROGRESS_BYTES
                                or progress_frames > MAX_PROGRESS_FRAMES
                            ):
                                while remaining:
                                    slab = min(4096, remaining)
                                    self._read_exact_buffer(sock, slab, deadline)
                                    remaining -= slab
                            else:
                                raw = self._read_exact_buffer(sock, remaining, deadline)
                                self._offer_stdio_progress(_progress, _progress_id, raw)
                            continue
                        # Reuse the peeked slab as the start of the final buffer.
                        return self._read_exact_buffer(sock, payload_len, deadline, _prefix=prefix)
                    payload = self._read_exact_buffer(sock, payload_len, deadline)
                    logger.debug(f"Received framed response ({len(payload)} bytes)")
                    return payload
            except socket.timeout as exc:
                logger.warning("Socket timeout during framed receive")
                raise TimeoutError("Timeout receiving Unity response") from exc
            except Exception as exc:
                logger.error(f"Error during framed receive: {exc}")
                raise

        data = bytearray()
        boundary = UnframedJsonBoundary(MAX_RESPONSE_DEPTH)
        # Respect the socket's currently configured timeout
        try:
            while True:
                self._set_socket_deadline(sock, deadline)
                chunk = sock.recv(buffer_size)
                self._check_deadline(deadline)
                if not chunk:
                    if not data:
                        raise ConnectionError("Connection closed before receiving data")
                    if boundary.at_eof():
                        return data
                    raise _UnityProtocolError(
                        "Connection closed with truncated unframed JSON response"
                    )
                data.extend(chunk)
                if len(data) > FRAMED_MAX:
                    raise _UnityProtocolError("Unframed response exceeds maximum size")
                try:
                    complete = boundary.feed(chunk)
                except ValueError as exc:
                    raise _UnityProtocolError(str(exc)) from exc
                if complete:
                    # Structural framing only. The command decodes/validates the
                    # complete bytes once under its response-work reservation.
                    return data
        except socket.timeout:
            logger.warning("Socket timeout during receive")
            if deadline is not None:
                raise TimeoutError("Timeout receiving Unity response")
            raise Exception("Timeout receiving Unity response")
        except Exception as e:
            logger.error(f"Error during receive: {str(e)}")
            raise

    def _check_deadline(self, deadline: float | None) -> None:
        """Reject blocking I/O or completed responses after the command budget."""
        if deadline is not None and time.monotonic() >= deadline:
            raise TimeoutError("Unity command exceeded total deadline")

    def _set_socket_deadline(self, sock: socket.socket, deadline: float | None) -> None:
        """Cap the next socket operation to the remaining absolute budget."""
        if deadline is not None:
            self._check_deadline(deadline)
            remaining = deadline - time.monotonic()
            timeout = sock.gettimeout()
            sock.settimeout(remaining if timeout is None else min(timeout, remaining))

    def _cap_to_deadline(self, timeout: float, deadline: float | None, floor: float = 0.0) -> float:
        """Shrink a blocking timeout to whatever budget remains before the deadline."""
        if deadline is None:
            return timeout
        return max(floor, min(timeout, deadline - time.monotonic()))

    @contextlib.contextmanager
    def _command_lock(self, deadline: float | None, cancelled: threading.Event | None = None):
        """Include time queued behind another command in the total budget."""

        def check():
            if cancelled is not None and cancelled.is_set():
                raise CommandResumeAbandoned()
            if deadline is not None and time.monotonic() >= deadline:
                raise _StdioPreDispatchTimeout(
                    "Unity command exceeded total deadline waiting for connection"
                )
            return deadline

        with checked_lock(self._io_lock, check):
            if self._retired:
                raise ConnectionError("Unity connection was retired; select the instance again")
            self._active_commands += 1
            try:
                yield
            finally:
                self._active_commands -= 1

    def _reload_blocks_dispatch(
        self, target_hash: str | None, check: Callable[[], float | None]
    ) -> bool:
        selected = self.selected_target
        if getattr(selected, "status", None) == "reloading" or getattr(
            selected, "reload_heartbeat", False
        ):
            last_heartbeat = getattr(selected, "last_heartbeat", None)
            selected_at = last_heartbeat.timestamp() if last_heartbeat else 0.0
            if self._reload_observation_time is None or selected_at > self._reload_observation_time:
                self._reload_pending = True
                self._reload_observation_time = selected_at

        status = read_status_file(target_hash)
        if not isinstance(status, dict):
            return self._reload_pending
        reloading = status.get("reloading") or status.get("reason") == "reloading"
        if not reloading and not self._reload_pending:
            return False
        if (
            selected is None
            or selected.id != self.instance_id
            or self.port != selected.port
            or self.port != status.get("unity_port")
            or selected.path != status.get("project_path")
            or selected.listener_generation != status.get("listener_generation")
        ):
            return True
        if reloading:
            self._reload_pending = True
        session = self.authenticated_session
        if self.sock is not None:
            if session is None and selected.listener_generation is not None:
                return True
            if session is not None and (
                session.server_generation != selected.listener_generation
                or self.session_generation != session.session_generation
            ):
                return True
        heartbeat = heartbeat_time(status)
        stamp = heartbeat.timestamp() if heartbeat else 0.0
        last = self._reload_observation_time or 0.0
        if reloading:
            if stamp < last:
                return True
            self._reload_observation_time = stamp
            with discovery_checks(check):
                ready = stale_reload_is_ready(status, selected.hash)
            check()
            # A newly published reload takes precedence over the old record we proved stale.
            return not ready or read_status_file(target_hash) != status
        if (
            status.get("reloading") is not False
            or status.get("reason") not in (None, "ready")
            or (selected.listener_generation is not None or last > 0.0)
            and stamp <= last
        ):
            return True

        self._reload_observation_time = stamp
        self._reload_pending = False
        return False

    def send_command(
        self,
        command_type: str,
        params: dict[str, Any] | None = None,
        max_attempts: int | None = None,
        deadline: float | None = None,
        _expected_generation: str | None = None,
        _catalog_guard=None,
        _operation_guard=None,
        _progress: ProgressSink | None = None,
        _resume: CommandResumeInvocation | None = None,
        _cancelled: threading.Event | None = None,
        _structured_blender_loss: bool = False,
        _expected_project: tuple[str, str] | None = None,
    ) -> dict[str, Any]:
        """Send a command with retry/backoff and port rediscovery. Pings only when requested.

        Args:
            command_type: The Unity command to send
            params: Command parameters
            max_attempts: Maximum retry attempts (None = use config default, 0 = no retries)
            deadline: Shared monotonic() ceiling across retries (None = derive from command_total_timeout)
        """
        if config.http_remote_hosted:
            raise RuntimeError("Legacy Unity connections are disabled in remote-hosted mode")
        # Defensive guard: catch empty/placeholder invocations early
        if not command_type:
            raise ValueError("MCP call missing command_type")
        if params is None:
            return MCPResponse(
                success=False, error="MCP call received with no parameters (client placeholder?)"
            )
        attempts = max(0, config.max_retries if max_attempts is None else max_attempts)
        base_backoff = max(0.0, config.retry_delay)
        blender_timeout = (
            blender_command_timeout(params) if command_type == "blender_bridge" else None
        )
        requested_timeout = requested_command_timeout(params)
        command_sent = False
        launch_followed = False
        # Snapshot values before waiting for a busy wire, including for direct senders.
        public_project = _public_project()
        project = _expected_project or public_project or _project_key(self.selected_target)

        def check_cancelled():
            if _cancelled is not None and _cancelled.is_set():
                raise CommandResumeAbandoned()

        check_cancelled()
        receipt_owner = execution_owner.get()
        if receipt_owner is not None:
            deadline = (
                min(deadline, receipt_owner.expires_at)
                if deadline is not None
                else receipt_owner.expires_at
            )

        # Cap total time across all retries so a wedged socket can't block unbounded.
        total_timeout = max(0.0, float(getattr(config, "command_total_timeout", 90.0)))
        if blender_timeout is not None:
            total_timeout = blender_timeout + SERVER_RESPONSE_GRACE
        elif requested_timeout is not None:
            total_timeout = max(total_timeout, requested_timeout + SERVER_RESPONSE_GRACE)
        if deadline is None and total_timeout > 0:
            deadline = time.monotonic() + total_timeout

        def check_retry() -> float | None:
            check_cancelled()
            if self._retired:
                raise ConnectionError("Unity connection was retired; select the instance again")
            if deadline is not None and time.monotonic() >= deadline:
                raise _StdioPreDispatchTimeout("Unity command exceeded total deadline")
            return deadline

        def admission_refusal(*, connected: bool):
            # A continuation may change wires only after its first body was sent.
            # The original selection still owns every pre-dispatch wait.
            _require_project(public_project, self.selected_target)
            _require_project(project, self.selected_target)
            reason = None
            if self._retired or (_operation_guard is not None and not _operation_guard()):
                reason = "operation_target_changed"
            elif _expected_generation is not None and (
                not self.sock or self.session_generation != _expected_generation
            ):
                reason = "observation_generation_changed"
            if reason is not None:
                if _resume is not None and _resume.dispatched:
                    raise CommandResumeInterrupted()
                return MCPResponse(
                    success=False,
                    error=reason,
                    data={"reason": reason, "dispatch": "not_dispatched"},
                ).model_dump()
            if connected and _catalog_guard is not None and not _catalog_guard.check_stdio(self):
                from transport.command_budget import catalog_rejection

                return catalog_rejection(
                    command_type, dispatched=bool(_resume and _resume.dispatched)
                )
            return None

        # Canonical IDs end in the hash; older IDs may be just the hash.
        target_hash: str | None = None
        if self.instance_id:
            maybe_hash = self.instance_id.rsplit("@", 1)[-1].strip()
            if maybe_hash:
                target_hash = maybe_hash

        for attempt in range(attempts + 1):
            check_cancelled()
            if deadline is not None and time.monotonic() >= deadline:
                logger.warning(
                    "Command '%s' exceeded total deadline of %.1fs after %d attempt(s); giving up",
                    command_type,
                    total_timeout,
                    attempt,
                )
                raise _StdioPreDispatchTimeout(
                    f"Command '{command_type}' exceeded total deadline of "
                    f"{total_timeout:.1f}s (connection wedged or Unity unresponsive)"
                )
            response_received = False
            frame_started = False
            with self._command_lock(deadline, _cancelled):
                try:
                    check_cancelled()
                    _require_project(project, self.selected_target)
                    # A dispatched continuation owns its negotiated wire. For new work,
                    # verify a stale reload against this exact target before any write.
                    continuing = _resume is not None and (
                        _resume.dispatched or _resume.cancelled.is_set()
                    )
                    if not continuing and self._reload_blocks_dispatch(target_hash, check_retry):
                        self.disconnect()
                        return MCPResponse(
                            success=False,
                            error="Unity is reloading; please retry",
                            hint="retry",
                            data={"reason": "reloading"},
                        )
                    # Discard stale sockets left over from a previous domain reload
                    # so we reconnect instead of writing to a dead connection.
                    self._ensure_live_connection()
                    if (refusal := admission_refusal(connected=False)) is not None:
                        return refusal
                    # Ensure connected (handshake occurs within connect())
                    t_conn_start = time.time()
                    connected = bool(self.sock) or self.connect(
                        self._cap_to_deadline(config.connection_timeout, deadline),
                        deadline=deadline,
                    )
                    # An explicit port with a selector resolves its project inside connect().
                    project = project or _project_key(self.selected_target)
                    pool = None if connected or self._pool_owner is None else self._pool_owner()
                    if (
                        pool is not None
                        and self._pool_epoch is not None
                        and not launch_followed
                        and isinstance(self._handshake_failure, StdioLaunchMismatch)
                    ):
                        # Selection could not own this wire and kept an endpoint that the
                        # listener has since replaced. Observe the project once per command.
                        launch_followed = True
                        selection = _ConnectionSelection(deadline)
                        # A reset may already have reopened this pool for another generation.
                        selection.pool_epoch = (pool, self._pool_epoch)
                        if _cancelled is not None:
                            selection.cancelled = _cancelled
                        target = selection.run(pool._follow_launch, self.selected_target, selection)
                        _require_project(project, target)
                        self.port = target.port
                        self.selected_target = target
                        connected = self.connect(
                            self._cap_to_deadline(config.connection_timeout, deadline),
                            deadline=deadline,
                        )
                    if not connected:
                        failure = self._handshake_failure
                        if isinstance(failure, StdioAdmissionRefused):
                            raise _StdioTargetUnavailable(str(failure), failure.reason) from failure
                        if pool is not None and isinstance(failure, StdioLaunchMismatch):
                            raise _StdioTargetUnavailable(
                                str(failure), "stale_connection"
                            ) from failure
                        if failure is not None:
                            raise failure
                        raise ConnectionError("Could not connect to Unity")
                    logger.info(
                        "[TIMING-STDIO] connect took %.3fs command=%s",
                        time.time() - t_conn_start,
                        command_type,
                    )
                    if (refusal := admission_refusal(connected=True)) is not None:
                        return refusal

                    receipt = execution_owner.get()
                    receipt_attempt = uuid4().hex if receipt is not None else None
                    receipt_project = (
                        self.instance_id.rsplit("@", 1)[-1].lower()
                        if receipt is not None and self.instance_id is not None
                        else None
                    )
                    session = self.authenticated_session
                    if _resume is not None and (
                        session is None
                        or RESUME_CAPABILITY not in session.capabilities
                        or session.resume_generation != _resume.editor_session_id
                        or _resume.origin_generation is not None
                        and ORIGIN_CAPABILITY not in session.capabilities
                    ):
                        return _stdio_continuation_unavailable(command_type)
                    if queued_origin.get() is not None and _resume is None:
                        raise CommandResumeProtocolError()
                    if receipt is not None:
                        receipt.native(
                            command_type,
                            params,
                            custom=_catalog_guard is not None,
                            kind="stdio",
                            attempt_id=receipt_attempt,
                            session_id="stdio:" + receipt_project,
                            generation=self.session_generation,
                            project_hash=receipt_project,
                            resume=_resume,
                        )
                    # Build payload
                    arbitration = (
                        NativeArbitrationRequest.create(session.arbitration_generation)
                        if session is not None
                        and ARBITRATION_CAPABILITY in session.capabilities
                        and valid_generation(session.arbitration_generation)
                        else None
                    )
                    if command_type == "ping" and arbitration is None:
                        payload = b"ping"
                    else:
                        payload = json.dumps(
                            {
                                "type": command_type,
                                "params": params,
                                "server_info": RUNNING_SERVER.command_metadata(),
                                **(
                                    {"arbitration": arbitration.to_wire()}
                                    if arbitration is not None
                                    else {}
                                ),
                                **({"resume": _resume.to_wire()} if _resume is not None else {}),
                            }
                        ).encode("utf-8")

                    # The lifetime lock also protects timeout restoration.
                    mode = "framed" if self.use_framing else "legacy"
                    with contextlib.suppress(Exception):
                        logger.debug(
                            f"send {len(payload)} bytes; mode={mode}; head={payload[:32].decode('utf-8', 'ignore')}"
                        )
                    restore_timeout = self.sock.gettimeout()
                    try:
                        if blender_timeout is not None:
                            self.sock.settimeout(blender_timeout)
                        t_send_start = time.time()
                        association = self._begin_stdio_progress(
                            _progress, command_type, params, deadline, _cancelled
                        )
                        if association is not None:
                            _, prelude = association
                            # Association is not native dispatch. Keep the business
                            # payload byte-identical and both writes in this lock.
                            self._set_socket_deadline(self.sock, deadline)
                            check_cancelled()
                            frame_started = True
                            self.sock.sendall(struct.pack(">Q", len(prelude)))
                            self._check_deadline(deadline)
                            self._set_socket_deadline(self.sock, deadline)
                            check_cancelled()
                            self.sock.sendall(prelude)
                            self._check_deadline(deadline)
                        check_cancelled()
                        if self.use_framing:
                            header = struct.pack(">Q", len(payload))
                            self._set_socket_deadline(self.sock, deadline)
                            check_cancelled()
                            frame_started = True
                            self.sock.sendall(header)
                        # Headers, progress association and receipt preparation may
                        # block. Revalidate before committing the executable body.
                        if (refusal := admission_refusal(connected=True)) is not None:
                            return refusal
                        self._check_deadline(deadline)
                        self._set_socket_deadline(self.sock, deadline)
                        check_cancelled()
                        # Neither a progress association nor a frame header contains
                        # an executable request. Commit dispatch at the body write.
                        if not claim_dispatch(command_type):
                            raise CommandResumeAbandoned()
                        if receipt is not None:
                            receipt.dispatch_started(
                                kind="stdio",
                                attempt_id=receipt_attempt,
                                session_id="stdio:" + receipt_project,
                                generation=self.session_generation,
                            )
                        from transport.command_budget import record_status_dispatch

                        record_status_dispatch(command_type)
                        if _resume is not None:
                            _resume.dispatch()
                        command_sent = True
                        self.sock.sendall(payload)
                        self._check_deadline(deadline)
                        logger.info(
                            "[TIMING-STDIO] sendall took %.3fs command=%s",
                            time.time() - t_send_start,
                            command_type,
                        )

                        recv_timeout = (
                            blender_timeout if blender_timeout is not None else restore_timeout
                        )
                        if requested_timeout is not None and blender_timeout is None:
                            recv_timeout = max(
                                recv_timeout or 0, requested_timeout + SERVER_RESPONSE_GRACE
                            )
                        if deadline is not None:
                            recv_timeout = self._cap_to_deadline(
                                recv_timeout or config.connection_timeout, deadline
                            )
                        self.sock.settimeout(recv_timeout)
                        t_recv_start = time.time()
                        progress_options = (
                            {"_progress": _progress, "_progress_id": association[0]}
                            if association is not None
                            else {}
                        )
                        response_data = self.receive_full_response(
                            self.sock, deadline=deadline, **progress_options
                        )
                        self._check_deadline(deadline)
                        logger.info(
                            "[TIMING-STDIO] receive took %.3fs command=%s len=%d",
                            time.time() - t_recv_start,
                            command_type,
                            len(response_data),
                        )
                        with contextlib.suppress(Exception):
                            logger.debug(f"recv {len(response_data)} bytes; mode={mode}")
                    finally:
                        if frame_started and not command_sent:
                            # Never let a later request finish a discarded frame.
                            self.disconnect()
                        else:
                            self._detach_stdio_progress()
                            self.sock.settimeout(restore_timeout)

                    # Parse
                    self._check_deadline(deadline)
                    resp = _decode_unity_response(response_data, deadline)
                    self._check_deadline(deadline)
                    if not isinstance(resp, dict):
                        raise _UnityProtocolError("Unity response must be a JSON object")
                    if _resume is not None:
                        resp = _resume.unwrap(resp)
                    reply = decode_native_reply(resp, arbitration)
                    if reply.payload.get("status") not in ("success", "error"):
                        raise _UnityProtocolError("Unity response status must be success or error")
                    # Public resume normalization can replace contradictory business fields.
                    # Only the original bound frame supplies the internal settlement witness.
                    fresh_queue_refusal = reply.proves_fresh_queue_refusal(_resume)
                    wire_reply = reply
                    if _resume is not None:
                        _resume.validate_reply(reply)
                        if _resume.action == "cancel":
                            # A bound control acknowledgement may contain the native
                            # cancellation error or the original handler's terminal result.
                            return reply.payload
                        reply = _resume.normalize_reply(command_type, reply)
                    response_received = True
                    if receipt is not None:
                        receipt.observe(
                            kind="stdio",
                            attempt_id=receipt_attempt,
                            session_id="stdio:" + receipt_project,
                            generation=self.session_generation,
                            dispatched=True,
                            observed=True,
                            cause="observed",
                            not_started=reply.not_started,
                        )
                    if reply.not_started:
                        raise NativeNotStarted(
                            reply,
                            transport_generation=self.session_generation,
                            params=json.loads(payload)["params"],
                            fresh_queue_refusal=fresh_queue_refusal,
                        )
                    resp = reply.payload
                    if command_type == "ping":
                        if (
                            resp.get("status") == "success"
                            and resp.get("result", {}).get("message") == "pong"
                        ):
                            return {"message": "pong"}
                        raise Exception("Ping unsuccessful")

                    if command_type == "run_tests" and reply is wire_reply:
                        from services.test_selectors import (
                            is_test_cleanup,
                            normalize_test_start_envelope,
                        )

                        if not is_test_cleanup(params):
                            # Generic stdio errors retain just their text. A contradictory
                            # refusal must not become a bare pre-start error in that step.
                            checked = normalize_test_start_envelope(resp)
                            if isinstance(resp.get("result"), dict) or checked is not resp:
                                return checked
                    if wire_reply.payload.get("status") == "success" and command_type in {
                        "get_test_job",
                        "cancel_test_job",
                        "run_tests",
                        "get_editor_state",
                    }:
                        from services.test_selectors import (
                            completed_envelope,
                            confirmed_job_observation,
                            confirmed_test_dispatch,
                        )

                        handler = wire_reply.payload.get("result")
                        if command_type == "get_editor_state":
                            check = completed_envelope
                        elif isinstance(handler, dict) and handler.get("success") is False:
                            # Keep the handler's failure and retry evidence on a clean wire.
                            check = confirmed_test_dispatch
                        else:
                            check = confirmed_job_observation
                        if not check(wire_reply.payload):
                            return {"success": False, "error": "invalid_job_observation_response"}
                    if reply is not wire_reply:
                        return resp
                    from models.unity_response import JOB_COMMANDS, delivery_failure

                    if command_type.lower() == "get_tool_states":
                        from models.unity_response import normalize_unity_response

                        return normalize_unity_response(
                            resp, command=("get_tool_states", params or {})
                        )
                    if command_type.lower() in JOB_COMMANDS:
                        failure = delivery_failure(command_type.lower(), resp)
                        if failure is not None:
                            return failure
                    if command_type.lower() == "manage_script":
                        from models.unity_response import normalize_script_response

                        # The generic stdio unwrap below discards the delivery receipt.
                        return normalize_script_response(resp, params or {})
                    if (
                        command_type in {"batch_execute", "batch_apply_preview"}
                        and isinstance(resp.get("result"), dict)
                        and (
                            resp.get("status") != "success"
                            or resp.keys() - {"status", "result"}
                            or "data" in resp["result"]
                            and "success" not in resp["result"]
                        )
                    ):
                        # A legacy handler may rely on this status for its only success
                        # claim. Unrelated plain result objects still unwrap below.
                        return resp
                    if command_type == "refresh_unity":
                        from services.compile_projection import (
                            bind_compile_envelope,
                            bind_refresh_dispatch,
                        )

                        # Preserve a refusal on the outer frame before generic error handling.
                        result = (
                            {**resp, "success": False}
                            if resp.get("status") == "error"
                            else resp.get("result", {})
                        )
                        result = bind_refresh_dispatch(result, resp)
                        return bind_compile_envelope(result, resp, self.instance_id)
                    if resp.get("status") == "error":
                        err = resp.get("error") or resp.get("message", "Unknown Unity error")
                        raise Exception(err)
                    result = resp.get("result", {})
                    if command_type == "get_compile_job":
                        from services.compile_projection import (
                            bind_compile_envelope,
                            checked_compile_observation,
                        )

                        result = checked_compile_observation(result, resp)
                        return bind_compile_envelope(result, resp, self.instance_id)
                    return result
                except (CommandResumeAbandoned, CommandResumeInterrupted, _StdioTargetUnavailable):
                    raise
                except Exception as e:
                    logger.warning(
                        "Unity communication attempt %d failed (%s)", attempt + 1, type(e).__name__
                    )
                    if response_received:
                        # Unity answered: an application error is not a reconnect signal.
                        raise
                    protocol_error = command_sent and isinstance(
                        e,
                        (
                            _UnityProtocolError,
                            NativeArbitrationProtocolError,
                            CommandResumeProtocolError,
                            json.JSONDecodeError,
                            UnicodeDecodeError,
                        ),
                    )
                    if not isinstance(e, (OSError, ConnectionError)) and not protocol_error:
                        raise
                    self.disconnect()
                    # Losing a continuation header does not undo a previous
                    # body write. Return to the same invocation's reconnect
                    # loop, preserving queued proof until another body starts.
                    if command_sent or (_resume is not None and _resume.dispatched):
                        if (
                            _resume is not None
                            and not _resume.cancelled.is_set()
                            and not protocol_error
                        ):
                            raise CommandResumeInterrupted() from e
                        if blender_timeout is not None and not _structured_blender_loss:
                            # Direct synchronous Blender callers consume the socket exception.
                            raise
                        # A lost reply cannot prove whether Unity applied a mutation.
                        # Do not silently dispatch the payload a second time.
                        return MCPResponse(
                            success=False,
                            error=str(e),
                            hint="inspect_state_before_retry",
                            data={
                                "reason": "outcome_unknown",
                                "command": command_type,
                                **({"cause": "timeout"} if isinstance(e, TimeoutError) else {}),
                            },
                        )
                    last_error = e

            check_retry()
            if attempt == attempts:
                raise last_error

            # Refresh a selected project's complete endpoint. A raw dial stays at its address.
            try:
                if self.instance_id is not None:
                    with discovery_checks(check_retry):
                        instances = stdio_port_registry.get_instances(force_refresh=True)
                    target = exact_project_instance(self.instance_id, instances)
                    if target is not None:
                        with self._command_lock(deadline, _cancelled):
                            _require_project(project, self.selected_target)
                            _require_project(project, target)
                            previous = getattr(self.selected_target, "listener_generation", None)
                            if previous and target.listener_generation is None:
                                raise StdioLaunchMismatch(
                                    "Authenticated project lost its listener generation"
                                )
                            if self.port != target.port or previous != target.listener_generation:
                                self.disconnect()
                            self.port = target.port
                            self.selected_target = target
            except (
                CommandResumeAbandoned,
                ConflictingProjectIdentity,
                _StdioTargetUnavailable,
                StdioAuthenticationError,
                TimeoutError,
            ):
                raise
            except Exception as de:
                logger.debug(f"Port discovery failed: {de}")

            # Heartbeat-aware, jittered backoff
            check_retry()
            status = read_status_file(target_hash)
            fast_error = isinstance(
                last_error, (ConnectionRefusedError, ConnectionResetError, TimeoutError)
            ) or getattr(last_error, "errno", None) in (
                errno.ECONNREFUSED,
                errno.ECONNRESET,
                errno.ETIMEDOUT,
            )
            if status and status.get("reloading"):
                # Domain reload can take 10-20s; use longer waits
                cap = 5.0
            elif fast_error:
                cap = 0.25
            else:
                cap = 3.0

            sleep_s = min(cap, random.uniform(0.1, 0.3) * base_backoff * (2**attempt))
            sleep_s = self._cap_to_deadline(sleep_s, deadline)
            if _cancelled is None:
                time.sleep(sleep_s)
            elif _cancelled.wait(sleep_s):
                raise CommandResumeAbandoned()


# -----------------------------
# Connection Pool for Multiple Unity Instances
# -----------------------------


async def _after_pool_publication(published, operation, *args):
    """Start owned I/O only after registration and release of the pool lock."""
    await published
    return await operation(*args)


class UnityConnectionPool:
    """Manages connections to multiple Unity Editor instances"""

    MAX_CONNECTIONS = 64
    MISSING_GRACE_SECONDS = 60.0

    def __init__(self):
        self._connections: dict[str, UnityConnection] = {}
        self._known_instances: dict[str, UnityInstanceInfo] = {}
        self._complete_inventory = None
        self._exact_inventory = None
        self._last_full_scan: float | None = None
        self._target_refreshes: dict[str, float] = {}
        self._scan_interval: float = 5.0  # Cache for 5 seconds
        self._pool_lock = threading.Lock()
        self._scan_lock = threading.Lock()
        self._selection_owners: dict[str, threading.Event] = {}
        self._selection_epoch = 0
        self._async_selection_groups = weakref.WeakKeyDictionary()
        self._async_selection_lock = threading.Lock()
        self._async_selection_owners: set[_SharedConnectionSelection] = set()
        self._default_instance_id: str | None = None
        self._last_used: dict[str, float] = {}
        self._missing_since: dict[str, float] = {}
        self._retired = False
        self._resync_tasks: set[asyncio.Task] = set()
        self._resync_workers: set[asyncio.Future] = set()
        self._close_task: asyncio.Task | None = None
        # Business readers can occupy every default worker while waiting for
        # cancellation. Bound both independent control threads and queued work.
        self._control_executor = ThreadPoolExecutor(
            max_workers=4, thread_name_prefix="unity-stdio-control"
        )
        self._control_capacity = threading.BoundedSemaphore(self.MAX_CONNECTIONS)
        self._control_cancelled = threading.Event()

        # Check for default instance from environment
        env_default = os.environ.get("UNITY_MCP_DEFAULT_INSTANCE", "").strip()
        if env_default:
            self._default_instance_id = env_default
            logger.info(f"Default Unity instance set from environment: {env_default}")

    @property
    def default_instance_id(self) -> str | None:
        """The configured stdio selector, which may be a name, hash, port or path."""
        return self._default_instance_id

    def catalog_session_for(self, instance_id: str) -> StdioAuthenticatedSession | None:
        """Read retained v2 identity without contacting a busy Editor."""
        target = self._known_instances.get(instance_id)
        connection = self._connections.get(instance_id)
        if self._retired or target is None or connection is None or connection._retired:
            return None
        selected, session = connection.selected_target, connection.authenticated_session
        if (
            selected is None
            or session is None
            or connection.sock is None
            or target.path != selected.path
            or target.port != selected.port
            or target.listener_generation != selected.listener_generation
            or target.listener_generation != session.server_generation
            or connection.session_generation != session.session_generation
        ):
            return None
        return session

    def _retire_missing_locked(self, now: float) -> None:
        """Reclaim proven-missing, unused generations while holding the pool lock."""
        for instance_id, missing_at in list(self._missing_since.items()):
            if (
                instance_id in self._selection_owners
                or now - missing_at < self.MISSING_GRACE_SECONDS
                or now - self._last_used.get(instance_id, missing_at) < self.MISSING_GRACE_SECONDS
            ):
                continue
            connection = self._connections.get(instance_id)
            if connection is None or not connection._try_retire():
                continue
            del self._connections[instance_id]
            self._missing_since.pop(instance_id, None)
            self._last_used.pop(instance_id, None)
            self._target_refreshes.pop(instance_id, None)
            if instance_id in self._known_instances:
                self._known_instances = {
                    key: value for key, value in self._known_instances.items() if key != instance_id
                }
            logger.debug("Retired an idle Unity connection absent from discovery")

    def discover_all_instances(
        self, force_refresh: bool = False, *, confirm_sole: bool = True
    ) -> list[UnityInstanceInfo]:
        """
        Discover all running Unity Editor instances.

        Args:
            force_refresh: If True, bypass cache and scan immediately
            confirm_sole: Check a transition to a sole Editor before callers can auto-select it.

        Returns:
            List of UnityInstanceInfo objects
        """
        selection = _connection_selection.get() or _ConnectionSelection(None)
        with selection.lock(self._scan_lock):
            now = time.monotonic()

            # Return cached results if valid. A reload ends inside the cache window, so a
            # reloading record is observed again.
            if (
                not force_refresh
                and self._last_full_scan is not None
                and (now - self._last_full_scan) < self._scan_interval
                and not any(
                    getattr(item, "status", None) == "reloading"
                    for item in self._known_instances.values()
                )
            ):
                logger.debug(
                    f"Returning cached Unity instances (age: {now - self._last_full_scan:.1f}s)"
                )
                selection.capture_inventory(self._known_instances)
                return list(self._known_instances.values())

            # Scan for instances
            logger.debug("Scanning for Unity instances...")
            instances = PortDiscovery.discover_all_unity_instances()
            selection.check()
            if (
                confirm_sole
                and len(instances) == 1
                and self._known_instances.keys() - {instances[0].id}
            ):
                # A full listing can immediately become an unbound selection.
                # Recheck a new singleton once before giving it that authority.
                instances = PortDiscovery.discover_all_unity_instances()
                selection.check()

            # Update cache
            with selection.lock(self._pool_lock):
                known = {}
                conflicting = set()
                for instance in instances:
                    newest = known.setdefault(instance.id, instance)
                    if newest is not instance and newest.path != instance.path:
                        conflicting.add(instance.id)
                for identifier in conflicting:
                    del known[identifier]
                # A heartbeat rewrite can hide only one of several Editors. A
                # reduced inventory must not certify its survivors as sole targets
                # for later calls until a second scan confirms the disappearance.
                removed = not self._known_instances.keys() <= known.keys()
                self._known_instances = known
                selection.capture_inventory(known)
                # An ID-keyed cache cannot represent every responding port when
                # duplicate status variants exist. Keep unbound selection ambiguous.
                cacheable = not removed and len(known) == len(instances)
                self._complete_inventory = known if cacheable else None
                self._last_full_scan = time.monotonic() if cacheable else None
                self._target_refreshes.clear()
                now_monotonic = time.monotonic()
                for instance_id in self._connections:
                    if instance_id in self._known_instances:
                        self._missing_since.pop(instance_id, None)
                    else:
                        self._missing_since.setdefault(instance_id, now_monotonic)
                self._retire_missing_locked(now_monotonic)

            logger.info(
                f"Found {len(instances)} Unity instances: {[inst.id for inst in instances]}"
            )
            return instances

    @staticmethod
    def is_exact_instance_id(identifier: str | None) -> bool:
        """Only canonical full IDs can avoid global selection discovery."""
        if not isinstance(identifier, str):
            return False
        name, _, project_hash = identifier.strip().rpartition("@")
        return bool(
            name
            and "/" not in name
            and "\\" not in name
            and re.fullmatch(r"[0-9a-fA-F]{8}(?:[0-9a-fA-F]{8})?", project_hash)
        )

    def resolve_instance(
        self, instance_identifier: str | None = None, force_refresh: bool = False
    ) -> UnityInstanceInfo:
        """Resolve metadata without connecting or mistaking a target for a full scan."""
        instances = self._discover_instance_candidates(instance_identifier, force_refresh)
        return self._resolve_instance_id(instance_identifier, instances)

    async def resolve_fresh_instance(self, identifier: str) -> UnityInstanceInfo:
        """Apply the pool's default-selector semantics to a fresh metadata observation."""
        if self.is_exact_instance_id(identifier):
            return await run_discovery(self.resolve_instance, identifier, force_refresh=True)
        return self._resolve_instance_id(identifier, await self.discover_fresh_inventory())

    async def discover_exact_instance(self, identifier: str) -> list[UnityInstanceInfo]:
        """Share one fresh metadata observation among overlapping explicit selectors."""
        return await _shared_selection(
            self,
            self._observe_exact_instance,
            identifier,
            _discovery_deadline(),
            metadata=True,
        )

    async def discover_fresh_inventory(self) -> list[UnityInstanceInfo]:
        """Share one in-flight full scan; each caller resolves its own selector afterwards."""
        return await _shared_selection(
            self,
            partial(self._discover_instance_candidates, force_refresh=True),
            None,
            _discovery_deadline(),
            metadata=True,
        )

    def _observe_exact_instance(self, identifier: str) -> list[UnityInstanceInfo]:
        previous = self._known_instances.get(identifier)
        instances = self._discover_instance_candidates(
            identifier, force_refresh=True, exact_metadata=True
        )
        if (
            exact_project_instance(identifier, instances) is not None
            or previous is None
            or previous.status != "running"
            or not previous.listener_generation
            or any(instance.port == previous.port for instance in instances)
        ):
            return instances

        # Both observations of the target can fall inside the same discovery gap.
        # Only a previously observed v2 launch gets one more metadata observation.
        # Release all pool/scan locks during the normal selection polling interval.
        selection = _connection_selection.get() or _ConnectionSelection(None)
        selection.cancelled.wait(selection.wait_timeout())
        selection.check()
        recovered = self._discover_instance_candidates(
            identifier, force_refresh=True, live_project_path=previous.path, exact_metadata=True
        )
        return recovered or instances

    def _discover_instance_candidates(
        self,
        instance_identifier: str | None,
        force_refresh: bool,
        *,
        live_project_path: str | None = None,
        exact_metadata: bool = False,
    ) -> list[UnityInstanceInfo]:
        if config.http_remote_hosted:
            raise RuntimeError("Legacy Unity connections are disabled in remote-hosted mode")
        if self.is_exact_instance_id(instance_identifier):
            identifier = instance_identifier.strip()
            selection = _connection_selection.get() or _ConnectionSelection(None)
            with selection.lock(self._scan_lock):
                now = time.monotonic()
                if any(
                    getattr(item, "status", None) == "reloading"
                    and matches_project_id(identifier, item)
                    for item in self._known_instances.values()
                ):
                    force_refresh = True
                if (
                    not force_refresh
                    and self._last_full_scan is not None
                    and now - self._last_full_scan < self._scan_interval
                ):
                    selection.capture_inventory(self._known_instances)
                    return list(self._known_instances.values())
                refreshed = self._target_refreshes.get(identifier)
                if (
                    not force_refresh
                    and refreshed is not None
                    and now - refreshed < self._scan_interval
                ):
                    selection.capture_inventory(self._known_instances)
                    return [self._known_instances[identifier]]
                candidates = []
                try:
                    target = PortDiscovery.discover_unity_instance(identifier)
                    if target is None and exact_metadata and live_project_path is None:
                        previous = self._known_instances.get(identifier)
                        candidates = PortDiscovery.discover_target_candidates(
                            identifier, previous.port if previous is not None else None
                        )
                        target = exact_project_instance(identifier, candidates)
                except ConflictingProjectIdentity:
                    self._forget_exact_metadata(identifier, selection)
                    raise
                selection.check()
                if target is None and exact_metadata:
                    self._forget_exact_metadata(identifier, selection)
                    return candidates
                if live_project_path is not None and (
                    target is None
                    or target.path != live_project_path
                    or target.status != "running"
                    or not target.listener_generation
                ):
                    return []
                if target is not None:
                    with selection.lock(self._pool_lock):
                        # A refreshed port owner displaces stale metadata, while
                        # retaining the proven target root for editor resources.
                        displaced = [
                            key
                            for key, instance in self._known_instances.items()
                            if instance.port == target.port or key == target.id
                        ]
                        known_instances = {
                            key: instance
                            for key, instance in self._known_instances.items()
                            if key not in displaced
                        }
                        for key in displaced:
                            self._target_refreshes.pop(key, None)
                            if key != target.id and key in self._connections:
                                self._missing_since.setdefault(key, time.monotonic())
                        known_instances[target.id] = target
                        # Publish atomically for resource readers that iterate
                        # metadata without holding the pool's internal locks.
                        self._known_instances = known_instances
                        self._exact_inventory = (identifier, known_instances, target)
                        selection.capture_inventory(known_instances)
                        self._target_refreshes[target.id] = time.monotonic()
                        self._missing_since.pop(target.id, None)
                        # A partial refresh cannot certify a global inventory.
                        self._last_full_scan = None
                    return [target]
            # Only this exact ID can satisfy the caller, regardless of the
            # number of neighbors reported by the full fallback.
            return self.discover_all_instances(force_refresh=force_refresh, confirm_sole=False)
        # Noncanonical selectors and unbound callers need the complete inventory.
        return self.discover_all_instances(force_refresh=force_refresh)

    def _forget_exact_metadata(self, identifier: str, selection: _ConnectionSelection) -> None:
        # An exact miss invalidates positive observations only for this identity.
        with selection.lock(self._pool_lock):
            invalid = {
                key
                for key, item in self._known_instances.items()
                if matches_project_id(identifier, item)
            }
            if invalid:
                self._known_instances = {
                    key: item for key, item in self._known_instances.items() if key not in invalid
                }
                for key in invalid:
                    self._target_refreshes.pop(key, None)
                    if key in self._connections:
                        self._missing_since.setdefault(key, time.monotonic())
            self._last_full_scan = None

    def _follow_launch(
        self, stale: UnityInstanceInfo, selection: _ConnectionSelection
    ) -> UnityInstanceInfo:
        """Replace discovery evidence a listener disproved with one fresh look at that project."""
        # Bind a new snapshot and target together, as every resolution attempt does.
        project = _project_key(stale)
        selection.resolved = None
        selection.inventory = None
        fresh = self.resolve_instance(stale.id, force_refresh=True)
        _require_project(project, fresh)
        if fresh.status != "running" or (
            stale.listener_generation and not fresh.listener_generation
        ):
            raise _StdioTargetUnavailable(
                f"Unity instance '{stale.id}' has not published a ready listener"
            )
        selection.resolved = fresh
        return fresh

    def _resolve_instance_id(
        self, instance_identifier: str | None, instances: list[UnityInstanceInfo]
    ) -> UnityInstanceInfo:
        """
        Resolve an instance identifier to a specific Unity instance.

        Args:
            instance_identifier: User-provided identifier (name, hash, name@hash, path, port, or None)
            instances: List of available instances

        Returns:
            Resolved UnityInstanceInfo

        Raises:
            ConnectionError: If instance cannot be resolved
        """
        if not instances:
            raise _StdioTargetUnavailable(
                "No Unity Editor instances found. Please ensure Unity is running with MCP for Unity bridge."
            )

        # Use default instance if no identifier provided
        if instance_identifier is None:
            if self._default_instance_id:
                instance_identifier = self._default_instance_id
                logger.debug(f"Using default instance: {instance_identifier}")
            elif len(instances) == 1:
                # Sole instance: unambiguous, select it without requiring a hint.
                return instances[0]
            else:
                # 2+ instances connected and nothing pinned. Refuse to guess —
                # silently routing to the most-recently-heartbeated editor lets
                # an unbound session retarget another project's Unity (#1023).
                # Mirror the HTTP "multiple connected, no active set" guard.
                available_ids = [inst.id for inst in instances]
                raise ConnectionError(
                    "Multiple Unity instances are connected and none is selected. "
                    "Pass unity_instance on the call or use set_active_instance "
                    f"with one of: {available_ids}. "
                    "Read mcpforunity://instances for current sessions."
                )

        identifier = instance_identifier.strip()
        if not identifier:
            raise _StdioTargetUnavailable("Unity instance selector is empty")

        # Try exact ID match first
        exact = exact_project_instance(identifier, instances)
        if exact is not None:
            return exact

        # Only an exact match above can satisfy a full ID. A stale ID must not
        # become a different project's name, hash prefix, port or path.
        if not self.is_exact_instance_id(identifier):
            try:
                selected = match_bare_selector(identifier, instances, stdio=True)
            except ValueError as error:
                raise ConnectionError(str(error)) from error
            if selected is not None:
                return selected

            if "@" in identifier:
                name, _, hint = identifier.rpartition("@")
                matches = [
                    inst
                    for inst in instances
                    if hint
                    and inst.name == name
                    and (str(inst.port) == hint or inst.hash.startswith(hint))
                ]
                if len(matches) > 1:
                    raise ConnectionError(
                        f"Selector '{identifier}' is ambiguous. Use the full Name@hash from mcpforunity://instances."
                    )
                if len(matches) == 1:
                    return matches[0]

            path_matches = [inst for inst in instances if inst.path == identifier]
            if len(path_matches) == 1:
                return path_matches[0]

        # Nothing matched
        available_ids = [inst.id for inst in instances]
        raise _StdioTargetUnavailable(
            f"Unity instance '{identifier}' not found. "
            f"Available instances: {available_ids}. "
            f"Check mcpforunity://instances resource for all instances."
        )

    def get_connection(self, instance_identifier: str | None = None) -> UnityConnection:
        """
        Get or create a connection to a Unity instance.

        Args:
            instance_identifier: Optional identifier (name, hash, name@hash, etc.)
                                If None, uses default or most recent instance

        Returns:
            UnityConnection to the specified instance

        Raises:
            ConnectionError: If instance cannot be found or connected
        """
        selection = _connection_selection.get()
        if selection is None:
            # Direct synchronous callers need the same context during nested discovery.
            selection = _ConnectionSelection(None)
            return selection.run(self._acquire_connection, instance_identifier, selection)
        return self._acquire_connection(instance_identifier, selection)

    def _acquire_connection(
        self, instance_identifier: str | None, selection: _ConnectionSelection
    ) -> UnityConnection:
        selection.check()
        with selection.lock(self._pool_lock):
            epoch = self._selection_epoch
            if selection.pool_epoch is not None and selection.pool_epoch != (self, epoch):
                raise ConnectionError("Unity connection pool generation was retired")
            self._check_selection_epoch(epoch)
            selection.pool_epoch = (self, epoch)
        target = self.resolve_instance(instance_identifier)
        _require_project(_public_project(), target)
        _require_project(selection.project, target)
        # Even a failed connect supplies the identity for a longer shared waiter.
        selection.project = (target.id, target.path)
        selection.resolved = target
        selection.check()

        # At capacity, certify missing targets with a complete inventory before
        # admission. Pending connects reserve capacity just like published ones.
        with selection.lock(self._pool_lock):
            occupied = self._connections.keys() | self._selection_owners.keys()
            needs_scan = target.id not in occupied and len(occupied) >= self.MAX_CONNECTIONS
        if needs_scan:
            self.discover_all_instances(force_refresh=True)

        while True:
            with selection.lock(self._pool_lock):
                self._check_selection_epoch(epoch)
                pending = self._selection_owners.get(target.id)
                if pending is None:
                    self._missing_since.pop(target.id, None)
                    self._retire_missing_locked(time.monotonic())
                    conn = self._connections.get(target.id)
                    created = conn is None
                    if created:
                        occupied = self._connections.keys() | self._selection_owners.keys()
                        if len(occupied) >= self.MAX_CONNECTIONS:
                            raise _StdioTargetUnavailable(
                                "Unity connection pool capacity reached; close unused editors and "
                                "retry after discovery's idle grace period",
                                "operation_capacity",
                            )
                        conn = UnityConnection(
                            port=target.port, instance_id=target.id, selected_target=target
                        )
                    owner = threading.Event()
                    self._selection_owners[target.id] = owner
                    break
            # A cancelled waiter never removes the actual owner's reservation.
            while not pending.wait(selection.wait_timeout()):
                self._check_selection_epoch(epoch)
            selection.check()
            # Bind a new snapshot and target together on every resolution attempt.
            selection.resolved = None
            selection.inventory = None
            target = self.resolve_instance(instance_identifier)
            if selection.allow_default_reselection and target.id != selection.project[0]:
                # A standalone lookup of the current default can track a new sole Editor.
                # A command, or a different path advertised under the same ID, cannot.
                selection.project = (target.id, target.path)
            else:
                _require_project(selection.project, target)
            selection.resolved = target

        published = False
        try:
            changing_endpoint = (
                conn.port != target.port
                or getattr(conn.selected_target, "listener_generation", None)
                != getattr(target, "listener_generation", None)
                or conn.selected_target is not None
                and conn.selected_target.path != target.path
            )
            # Stable busy connections retain their existing wire generation. A
            # changed port or launch must wait for that generation's command to settle.
            with contextlib.ExitStack() as ownership:
                acquired = conn._io_lock.acquire(blocking=False)
                if acquired:
                    ownership.callback(conn._io_lock.release)
                elif created or changing_endpoint:
                    ownership.enter_context(selection.lock(conn._io_lock))
                reconnecting = False
                try:
                    if created or changing_endpoint or acquired:
                        selection.check()
                        self._check_selection_epoch(epoch)
                        if conn._retired:
                            raise ConnectionError("Unity connection was retired")
                        if changing_endpoint:
                            logger.info("Updating cached stdio endpoint for %s", target.id)
                            conn.disconnect()
                            conn.port = target.port
                        conn.selected_target = target
                        conn._ensure_live_connection()
                        reconnecting = not conn.sock
                        limit = (
                            {"deadline": selection.deadline}
                            if selection.deadline is not None
                            else {}
                        )
                        connected = not reconnecting or conn.connect(**limit)
                        if not connected and isinstance(
                            conn._handshake_failure, StdioLaunchMismatch
                        ):
                            # Discovery named a launch that the listener has since replaced.
                            selection.check()
                            target = self._follow_launch(target, selection)
                            conn.port = target.port
                            conn.selected_target = target
                            connected = conn.connect(**limit)
                        if not connected:
                            selection.check()
                            message = (
                                f"Failed to connect to Unity instance '{target.id}' "
                                f"on port {target.port}. Ensure the Unity Editor is running."
                            )
                            failure = conn._handshake_failure
                            if isinstance(failure, TimeoutError):
                                raise failure
                            if isinstance(failure, StdioAdmissionRefused):
                                raise _StdioTargetUnavailable(
                                    str(failure), failure.reason
                                ) from failure
                            if failure is not None:
                                raise _StdioTargetUnavailable(
                                    message,
                                    "stale_connection"
                                    if isinstance(failure, StdioLaunchMismatch)
                                    else "auth_required"
                                    if isinstance(failure, StdioAuthenticationError)
                                    else "stdio_protocol_error",
                                ) from failure
                            raise _StdioTargetUnavailable(message)
                    # Retain I/O ownership until a newly opened socket is
                    # published or disposed, including cancellation at this lock.
                    with selection.lock(self._pool_lock), selection.publication():
                        self._check_selection_epoch(epoch)
                        if conn._retired:
                            raise ConnectionError("Unity connection was retired")
                        _require_project(selection.project, target)
                        conn.instance_id = target.id
                        self._connections[target.id] = conn
                        self._last_used[target.id] = time.monotonic()
                        conn._pool_epoch = epoch
                        conn._pool_owner = weakref.ref(self)
                        published = True
                        return conn
                finally:
                    if reconnecting and not created and not published:
                        conn.disconnect()
        finally:
            if created and not published:
                conn._retired = True
                conn.disconnect()
            with self._pool_lock:
                if self._selection_owners.get(target.id) is owner:
                    del self._selection_owners[target.id]
                owner.set()

    def _check_selection_epoch(self, epoch: int) -> None:
        """Fence selectors admitted before reset or retirement, including pending I/O."""
        if self._retired or epoch != self._selection_epoch:
            # Resume retries may wait for a listener, but never for a different pool lifetime.
            raise _StdioTargetUnavailable(
                "Unity connection pool generation was retired", "stale_connection"
            )

    def _track_resync_worker(self, future):
        if not future.done():
            self._resync_workers.add(future)
            future.add_done_callback(self._resync_workers.discard, context=Context())

    def schedule_tool_resync(self, connection: UnityConnection) -> bool:
        """Own reconnect metadata in the selected pool's event-loop lifetime."""
        import asyncio  # noqa: ANYIO_OK -- transport task ownership uses the existing loop.

        with self._async_selection_lock:
            if self._retired or self._connections.get(connection.instance_id) is not connection:
                return False
            context = Context()
            context.run(_resync_pool.set, self)
            published = asyncio.get_running_loop().create_future()
            task = asyncio.create_task(
                _after_pool_publication(
                    published, _resync_tools_after_reconnect, connection.instance_id
                ),
                context=context,
            )
            self._resync_tasks.add(task)
        published.set_result(None)

        def completed(future):
            with self._async_selection_lock:
                self._resync_tasks.discard(future)
            _consume_async_exception(future)

        task.add_done_callback(completed, context=Context())
        return True

    async def aclose(self) -> None:
        """Retire resync admission and drain actual work before disposing sockets."""
        import asyncio  # noqa: ANYIO_OK -- retire the existing asyncio transport generation.
        from services.reference_graph.reconcile import drained_task

        published = None
        with self._async_selection_lock:
            self._retired = True
            self._control_cancelled.set()
            if self._close_task is None:
                published = asyncio.get_running_loop().create_future()
                self._close_task = asyncio.create_task(
                    _after_pool_publication(published, self._close_generation), context=Context()
                )
            close_task = self._close_task
        if published is not None:
            published.set_result(None)
        for connection in tuple(self._connections.values()):
            # Never wait on a threading lock in the loop. Final disposal seals
            # any publication that passed its final check before retirement.
            connection._retired = True
        if close_task.get_loop() is asyncio.get_running_loop():
            await drained_task(close_task)
        else:
            bridge = asyncio.create_task(_await_owned_future(close_task), context=Context())
            await drained_task(bridge)

    async def _close_generation(self) -> None:
        """Keep one cleanup owner even when close waiters cancel or overlap."""
        import asyncio  # noqa: ANYIO_OK -- drain existing transport tasks and executor futures.

        global _unity_connection_pool
        with self._async_selection_lock:
            tasks = tuple(self._resync_tasks)
        for task in tasks:
            _cancel_owned_future(task)
        await asyncio.gather(*(_await_owned_future(task) for task in tasks), return_exceptions=True)
        with self._async_selection_lock:
            selections = tuple(self._async_selection_owners)
        for selection in selections:
            selection.abandon()
        await asyncio.gather(
            *(_await_owned_future(selection.task) for selection in selections),
            return_exceptions=True,
        )
        # A cancelled task may have left shielded executor I/O running. The
        # future remains owned until actual completion, including queued work.
        await asyncio.gather(
            *(_await_owned_future(worker) for worker in tuple(self._resync_workers)),
            return_exceptions=True,
        )
        await asyncio.to_thread(self.disconnect_all)
        with _pool_init_lock:
            if _unity_connection_pool is self:
                _unity_connection_pool = None

    def disconnect_all(self):
        """Disconnect all active connections and release this pool's discovery generation."""
        with self._async_selection_lock:
            self._control_cancelled.set()
        if self._retired:
            self._control_executor.shutdown(wait=True)
        # Async retirement owns pending selectors through their actual exit.
        # A reusable synchronous reset instead fences them with a new epoch.
        if self._retired:
            with self._pool_lock:
                pending = tuple(self._selection_owners.values())
            for owner in pending:
                owner.wait()
        # Discovery publishes under scan -> pool locks. Teardown uses the same
        # order so a scan already in progress cannot repopulate closed metadata.
        with self._scan_lock, self._pool_lock:
            self._selection_epoch += 1
            connections = tuple(self._connections.items())
            for _, conn in connections:
                conn._retired = True
            self._connections.clear()
            for owner in self._selection_owners.values():
                owner.set()
            self._selection_owners.clear()
            self._last_used.clear()
            self._missing_since.clear()
            # Replace metadata rather than mutating an existing resource reader's snapshot.
            self._known_instances = {}
            self._complete_inventory = None
            self._exact_inventory = None
            self._target_refreshes.clear()
            self._last_full_scan = None
        with self._async_selection_lock:
            if not self._retired:
                # Reopen only after old connections lose authority. Pending
                # controls retain the previous generation's retired fence.
                self._control_cancelled = threading.Event()
        # Disposal can wait for a command. Never hold pool/scan coordination
        # while an individual connection's owner settles its I/O.
        for instance_id, conn in connections:
            try:
                logger.info(f"Disconnecting from Unity instance: {instance_id}")
                conn.disconnect()
            except Exception:
                logger.exception(f"Error disconnecting from {instance_id}")


# Global Unity connection pool
_unity_connection_pool: UnityConnectionPool | None = None
_pool_init_lock = threading.Lock()


def get_unity_connection_pool() -> UnityConnectionPool:
    """Get or create the global Unity connection pool"""
    if config.http_remote_hosted:
        raise RuntimeError("Legacy Unity connections are disabled in remote-hosted mode")
    global _unity_connection_pool

    active = _connection_selection.get()
    if active is not None and active.pool_epoch is not None:
        active.check()
        return active.pool_epoch[0]
    if _unity_connection_pool is not None:
        return _unity_connection_pool

    selection = _connection_selection.get() or _ConnectionSelection(None)
    with selection.lock(_pool_init_lock):
        if _unity_connection_pool is not None:
            return _unity_connection_pool

        logger.info("Initializing Unity connection pool")
        _unity_connection_pool = UnityConnectionPool()
        return _unity_connection_pool


# Backwards compatibility: keep old single-connection function
def get_unity_connection(instance_identifier: str | None = None) -> UnityConnection:
    """Retrieve or establish a Unity connection.

    Args:
        instance_identifier: Optional identifier for specific Unity instance.
                           If None, uses default or most recent instance.

    Returns:
        UnityConnection to the specified or default Unity instance

    Note: This function now uses the connection pool internally.
    """
    pool = get_unity_connection_pool()
    return pool.get_connection(instance_identifier)


def _commit_stdio_catalog(connection, generation, publish):
    """Publish only while the cached authenticated socket still owns its source.

    Never wait on blocking transport locks from the server loop. The caller can
    retry a busy refresh; ordinary commands retain their existing lock policy.
    """
    pool = _unity_connection_pool
    if pool is None or not pool._pool_lock.acquire(blocking=False):
        raise ValueError("Unity catalog connection ownership unavailable")
    try:
        if pool._retired or pool._connections.get(connection.instance_id) is not connection:
            raise ValueError("Unity catalog connection ownership changed")
        if not connection._io_lock.acquire(blocking=False):
            raise ValueError("Unity catalog connection is busy")
        try:
            if (
                not generation
                or connection.sock is None
                or connection.session_generation != generation
            ):
                raise ValueError("Unity catalog generation changed before publication")
            return publish()
        finally:
            connection._io_lock.release()
    finally:
        pool._pool_lock.release()


def current_stdio_catalog_pool() -> UnityConnectionPool | None:
    """Inspect only an existing local transport owner, without discovery or connection."""
    pool = _unity_connection_pool
    if (
        config.http_remote_hosted
        or config.transport_mode != "stdio"
        or pool is None
        or pool._retired
    ):
        return None
    return pool


def get_stdio_capability_snapshot(instance_id: str | None) -> CapabilityConnection:
    """Read one retained authenticated session without discovery, I/O or lock waiting.

    This is negotiated metadata, not a socket-liveness probe. Busy, retired or
    mismatched generations remain unknown; the ordinary command path owns recovery.
    """
    known = WIRE_CAPABILITIES.intersection(STDIO_CAPABILITIES)
    base = {"transport": "stdio", "server_advertised": sorted(known)}
    unknown = CapabilityConnection(
        **base,
        status="unknown",
        instance_id=instance_id,
        reason="authenticated_generation_unavailable",
        next_action="establish_authenticated_unity_connection",
    )
    pool = _unity_connection_pool
    if not instance_id or config.http_remote_hosted or pool is None:
        return unknown
    if not pool._pool_lock.acquire(blocking=False):
        return unknown
    try:
        if pool is not _unity_connection_pool or pool._retired:
            return unknown
        connection = pool._connections.get(instance_id)
        target = pool._known_instances.get(instance_id)
        if connection is None or target is None or not connection._io_lock.acquire(blocking=False):
            return unknown
        try:
            session = connection.authenticated_session
            selected = connection.selected_target
            if (
                connection._retired
                or connection._active_commands
                or session is None
                or connection.sock is None
                or connection.sock.fileno() < 0
                or selected is None
                or selected.id != instance_id
                or connection.instance_id != instance_id
                or selected.port != target.port
                or connection.port != target.port
                or selected.path != target.path
                or selected.hash != target.hash
                or selected.listener_generation != target.listener_generation
                or target.listener_generation != session.server_generation
                or connection.session_generation != session.session_generation
                or not valid_generation(session.server_generation)
                or not valid_generation(session.session_id)
            ):
                return unknown
            accepted = known.intersection(session.capabilities)
            if (
                ARBITRATION_CAPABILITY in accepted
                and not valid_generation(session.arbitration_generation)
                or RESUME_CAPABILITY in accepted
                and (
                    ARBITRATION_CAPABILITY not in accepted
                    or not valid_generation(session.resume_generation)
                )
                or (ORIGIN_CAPABILITY in accepted or CLOCK_CAPABILITY in accepted)
                and RESUME_CAPABILITY not in accepted
                or CLOCK_CAPABILITY in accepted
                and session.resume_clock is None
            ):
                return unknown
            return CapabilityConnection(
                **base,
                status="connected",
                instance_id=target.id,
                project_hash=target.hash,
                generation=sha256(session.session_generation.encode()).hexdigest(),
                negotiated=sorted(accepted),
            )
        finally:
            connection._io_lock.release()
    finally:
        pool._pool_lock.release()


@dataclass(frozen=True)
class StdioResourceConnection:
    pool: "UnityConnectionPool"
    connection: UnityConnection
    socket: object
    generation: str | None

    def matches_endpoint(self, selected):
        conn = self.connection
        return (
            selected is not None
            and conn.port == selected.port
            and (
                getattr(conn.selected_target, "listener_generation", None)
                == getattr(selected, "listener_generation", None)
                and (conn.selected_target is None or conn.selected_target.path == selected.path)
            )
        )

    def current(self):
        conn = self.connection
        return (
            self.matches_endpoint(self.pool._known_instances.get(conn.instance_id))
            and self.pool is _unity_connection_pool
            and not conn._retired
            and self.pool._connections.get(conn.instance_id) is conn
            and conn.sock is self.socket
            and conn.session_generation == self.generation
        )


async def capture_stdio_resource(instance, original=None):
    """Borrow the selected socket, authenticating a cold connection once before the resource read."""
    import asyncio

    if not instance or config.http_remote_hosted:
        return None
    pool = get_unity_connection_pool()
    deadline = _command_deadline("get_gameobject", {})

    def snapshot():
        with pool._pool_lock:
            selected = pool._resolve_instance_id(instance, list(pool._known_instances.values()))
            conn = pool._connections.get(selected.id)
            borrowed = (
                StdioResourceConnection(pool, conn, conn.sock, conn.session_generation)
                if conn and conn.sock is not None
                else None
            )
            return selected, borrowed if borrowed is None or borrowed.matches_endpoint(
                selected
            ) else None

    try:
        async with asyncio.timeout_at(deadline):
            try:
                lookup = submit_owned_executor(asyncio.get_running_loop(), None, snapshot)
                lookup.add_done_callback(_consume_async_exception, context=Context())
                selected, borrowed = await asyncio.shield(lookup)
            except ConnectionError:
                selected, borrowed = None, None
            if original is not None and (
                selected is None
                or (
                    selected.id,
                    selected.port,
                    selected.path,
                    getattr(selected, "listener_generation", None),
                )
                != (
                    original.id,
                    original.port,
                    original.path,
                    getattr(original, "listener_generation", None),
                )
            ):
                return None
            if borrowed is None:
                conn = await _select_connection(instance, deadline, pool)
                borrowed = StdioResourceConnection(pool, conn, conn.sock, conn.session_generation)
                if selected is not None and (
                    conn.instance_id != selected.id
                    or not borrowed.matches_endpoint(selected)
                    or getattr(selected, "listener_generation", None)
                    != getattr(conn.authenticated_session, "server_generation", None)
                ):
                    return None
            if (
                borrowed.socket is not None
                and (borrowed.generation or borrowed.connection.allow_legacy_auth)
                and borrowed.current()
            ):
                return borrowed
    except (ConnectionError, TimeoutError, OSError, ValueError):
        return None
    return None


async def get_authenticated_stdio_generation(
    instance_id: str | None, *, deadline: float | None = None, original=None
) -> str | None:
    """Verify the selected socket before permitting an authenticated cache hit.

    Inspect only an already-selected connection using registered metadata. No
    discovery, connection, ping or command is sent. A clean FIN discards the old generation; the
    next RPC establishes a new authenticated session. Half-open connections are
    still bounded by command deadlines and resource freshness (at most 1s).
    """
    import asyncio

    if not instance_id or config.http_remote_hosted:
        return None
    pool = _unity_connection_pool
    if pool is None:
        return None
    loop = asyncio.get_running_loop()

    pinned = None

    def inspect() -> str | None | Literal[False]:
        nonlocal pinned
        if pinned is None:
            if not pool._pool_lock.acquire(timeout=0.1 if deadline is None else 0):
                return False
            try:
                target = pool._resolve_instance_id(
                    instance_id, list(pool._known_instances.values())
                )
                conn = pool._connections.get(target.id)
                if conn is None or conn.sock is None or conn.session_generation is None:
                    return None
                if original is not None:
                    captured = StdioResourceConnection(
                        pool, conn, conn.sock, conn.session_generation
                    )
                    if (
                        original.id != target.id
                        or not captured.matches_endpoint(original)
                        or not captured.matches_endpoint(target)
                        or getattr(original, "listener_generation", None)
                        != getattr(conn.authenticated_session, "server_generation", None)
                    ):
                        return None
                pinned = (target.id, conn, conn.sock, conn.session_generation)
            except ConnectionError:
                return None
            finally:
                pool._pool_lock.release()
        target_id, conn, sock, generation = pinned
        if not conn._io_lock.acquire(timeout=0.1 if deadline is None else 0):
            return False  # Busy: only timed observations can wait for the same socket.
        try:
            if (
                pool is not _unity_connection_pool
                or pool._connections.get(target_id) is not conn
                or target_id not in pool._known_instances
                or conn.sock is not sock
                or conn.session_generation != generation
            ):
                return None
            conn._ensure_live_connection()
            return generation if conn.sock is sock else None
        finally:
            conn._io_lock.release()

    try:
        async with asyncio.timeout_at(deadline if deadline is not None else loop.time() + 1):
            while True:
                future = submit_owned_executor(loop, None, inspect)
                future.add_done_callback(_consume_async_exception, context=Context())
                generation = await asyncio.shield(future)
                if generation is not False:
                    return generation
                if deadline is None:
                    return None
                await asyncio.sleep(0.05)
    except TimeoutError:
        if deadline is not None:
            raise
        return None
    except (OSError, RuntimeError):
        return None


async def get_stdio_catalog_generation(instance_id: str | None) -> str | None:
    """Retain availability during active work without authorizing cached reads.

    An RPC may own the socket throughout a long Unity operation. The stricter
    cache probe cannot inspect that socket, but its authenticated catalog still
    caps discovery. Only the exact retained connection/session may supply this
    fallback; an idle FIN, retirement or replacement invalidates it.
    """
    if not instance_id or config.http_remote_hosted:
        return None
    pool = _unity_connection_pool
    connection = pool._connections.get(instance_id) if pool is not None else None
    session = connection.authenticated_session if connection is not None else None
    sock = connection.sock if connection is not None else None
    generation = await get_authenticated_stdio_generation(instance_id)
    selected = connection.selected_target if connection is not None else None
    target = pool._known_instances.get(instance_id) if pool is not None else None
    if (target is not None and getattr(target, "listener_generation", None)) or (
        selected is not None and selected.listener_generation
    ):
        if (
            session is None
            or pool is not _unity_connection_pool
            or pool.catalog_session_for(instance_id) is not session
        ):
            return None
    if generation is not None:
        return generation
    if (
        session is not None
        and sock is not None
        and pool is _unity_connection_pool
        and pool._connections.get(instance_id) is connection
        and instance_id in pool._known_instances
        and not connection._retired
        and connection.authenticated_session is session
        and connection.sock is sock
        and connection.session_generation == session.session_generation
    ):
        return session.session_generation
    return None


# -----------------------------
# Centralized retry helpers
# -----------------------------


def _is_reload_preflight(resp: object) -> bool:
    """Only the local preflight can prove that reloading prevented dispatch."""
    return (
        isinstance(resp, MCPResponse)
        and isinstance(resp.data, dict)
        and resp.data.get("reason") == "reloading"
    )


def _select_stdio_sync(
    instance_id: str | None, deadline: float | None, owner: CommandResumeOwner | None
) -> UnityConnection:
    selection = _ConnectionSelection(deadline)
    if owner is not None:
        selection.pool_epoch = owner.stdio_pool_epoch
    selection.project = (owner.stdio_project if owner is not None else None) or _public_project()
    try:
        connection = selection.run(get_unity_connection, instance_id)
    finally:
        if owner is not None:
            owner.stdio_pool_epoch = selection.pool_epoch
        _remember_public_project(selection.project)
    if owner is not None:
        _bind_command_project(owner, connection.selected_target, selection.project)
    return connection


def _stdio_continuation_unavailable(command: str) -> MCPResponse:
    return MCPResponse(
        success=False,
        error="Original Editor continuation is unavailable",
        hint="inspect_state_before_retry",
        data={"reason": "outcome_unknown", "command": command},
    )


def send_command_with_retry(
    command_type: str,
    params: dict[str, Any],
    *,
    instance_id: str | None = None,
    max_retries: int | None = None,
    retry_ms: int | None = None,
    retry_on_reload: bool = True,
    _progress: ProgressSink | None = None,
    deadline: float | None = None,
) -> dict[str, Any] | MCPResponse:
    """Send a command to a Unity instance, waiting politely through Unity reloads.

    Args:
        command_type: The command type to send
        params: Command parameters
        instance_id: Optional Unity instance identifier (name, hash, name@hash, etc.)
        max_retries: Maximum number of retries for reload states
        retry_ms: Delay between retries in milliseconds
        retry_on_reload: If False, don't retry when Unity is reloading (for commands
            that trigger compilation/reload and shouldn't be re-sent)

    Returns:
        Response dictionary or MCPResponse from Unity

    Uses config.reload_retry_ms and config.reload_max_retries by default. Preserves the
    structured failure if retries are exhausted.
    """
    policy_deadline = _command_deadline(command_type, params)
    if policy_deadline is not None:
        deadline = policy_deadline if deadline is None else min(deadline, policy_deadline)
    connection = None
    expected_generation = None
    resume_owner = CommandResumeOwner(deadline)
    try:
        while True:
            try:
                response, _ = _send_command_with_retry(
                    command_type,
                    params,
                    instance_id=instance_id,
                    max_retries=max_retries,
                    retry_ms=retry_ms,
                    retry_on_reload=retry_on_reload,
                    _deadline=deadline,
                    _resume_owner=resume_owner,
                    **({"_connection": connection} if connection is not None else {}),
                    **(
                        {"_expected_generation": expected_generation}
                        if expected_generation is not None
                        else {}
                    ),
                    **({"_progress": _progress} if _progress is not None else {}),
                )
                return response
            except NativeNotStarted as refusal:
                resume = resume_owner.invocation
                if not (
                    resume is not None
                    and resume.waiting
                    or may_retry_wire_attempt(command_type, refusal.reply)
                ):
                    return refusal.reply.payload
                if connection is None:
                    connection = _select_stdio_sync(
                        resume_owner.instance_id or instance_id, deadline, resume_owner
                    )
                expected_generation = refusal.transport_generation
                params = refusal.params
                if deadline is not None and time.monotonic() >= deadline:
                    raise TimeoutError("Unity command deadline expired before dispatch") from None
                # send_command has released the exact transaction lock.
                time.sleep(
                    min(0.1, max(0.0, deadline - time.monotonic())) if deadline is not None else 0.1
                )
            except CommandResumeInterrupted:
                resume = resume_owner.invocation
                if resume is None:
                    raise
                resume.interrupted()
                if deadline is not None and time.monotonic() >= deadline:
                    raise TimeoutError("Unity command deadline expired during reload") from None
                connection = _resume_stdio_sync(
                    resume_owner.instance_id or instance_id, resume_owner
                )
                expected_generation = None
    except _StdioTargetUnavailable:
        if resume_owner.invocation is not None and resume_owner.invocation.dispatched:
            return _stdio_continuation_unavailable(command_type)
        raise
    except TimeoutError:
        if resume_owner.invocation is None:
            raise
        return _stdio_deadline_response(command_type, resume_owner.invocation)


def _stdio_deadline_response(command: str, resume: CommandResumeInvocation | None) -> MCPResponse:
    if resume is not None and resume.dispatched and resume.state != "queued":
        return MCPResponse(
            success=False,
            error="Unity command deadline expired while observing its original invocation",
            hint="inspect_state_before_retry",
            data={"reason": "outcome_unknown", "command": command, "cause": "timeout"},
        )
    return MCPResponse(
        success=False,
        error="Unity command deadline expired before dispatch",
        data={"reason": "command_deadline_exceeded", "dispatch": "not_dispatched"},
    )


def _command_deadline(command_type: str, params: dict[str, Any]) -> float | None:
    """Use the existing command/Blender budget across selection and admission."""
    total_timeout = max(0.0, float(getattr(config, "command_total_timeout", 90.0)))
    if command_type == "blender_bridge":
        total_timeout = blender_command_timeout(params) + SERVER_RESPONSE_GRACE
    elif (requested := requested_command_timeout(params)) is not None:
        total_timeout = max(total_timeout, requested + SERVER_RESPONSE_GRACE)
    deadline = time.monotonic() + total_timeout if total_timeout > 0 else None
    from services.registry.operation_context import active_operation

    owner = active_operation()
    if owner is not None and owner.request.expires_at is not None:
        deadline = (
            min(deadline, owner.request.expires_at)
            if deadline is not None
            else owner.request.expires_at
        )
    receipt = execution_owner.get()
    if receipt is not None:
        deadline = min(deadline, receipt.expires_at) if deadline is not None else receipt.expires_at
    return deadline


def _send_command_with_retry(
    command_type: str,
    params: dict[str, Any],
    *,
    instance_id: str | None = None,
    max_retries: int | None = None,
    retry_ms: int | None = None,
    retry_on_reload: bool = True,
    _connection: UnityConnection | None = None,
    _deadline: float | None = None,
    _expected_generation: str | None = None,
    _catalog_guard=None,
    _operation_guard=None,
    _progress: ProgressSink | None = None,
    _resume_owner: CommandResumeOwner | None = None,
    _cancelled: threading.Event | None = None,
    _structured_blender_loss: bool = False,
) -> tuple[dict[str, Any] | MCPResponse, UnityConnection]:
    """Retain dispatch provenance for async completion without another lookup.

    The public sync helper returns only the response and leaves reconnect work
    pending. Async callers receive the exact connection used by this command.
    """
    t_retry_start = time.time()
    logger.info("[TIMING-STDIO] send_command_with_retry START command=%s", command_type)
    t_get_conn = time.time()
    deadline = _deadline if _deadline is not None else _command_deadline(command_type, params)
    conn = (
        _connection
        if _connection is not None
        else _select_stdio_sync(instance_id, deadline, _resume_owner)
    )
    if _resume_owner is not None:
        _bind_command_project(_resume_owner, conn.selected_target)
    project = _resume_owner.stdio_project if _resume_owner else _project_key(conn.selected_target)
    logger.info(
        "[TIMING-STDIO] get_unity_connection took %.3fs command=%s",
        time.time() - t_get_conn,
        command_type,
    )
    selected_generation = conn.session_generation
    session = conn.authenticated_session
    resume = (
        _resume_owner.bind(session.resume_generation, session.resume_clock)
        if _resume_owner is not None
        and session is not None
        and RESUME_CAPABILITY in session.capabilities
        and (
            queued_origin.get() is not None
            or resume_eligible(command_type, params, custom=_catalog_guard is not None)
        )
        else _resume_owner.invocation
        if _resume_owner is not None
        else None
    )
    if (
        resume is not None
        and not resume.dispatched
        and _operation_guard is None
        and _expected_generation is None
    ):
        # The public synchronous path has no operation session. Bind its
        # initial negotiated wire before the I/O lock or a liveness check.
        _expected_generation = selected_generation
    if _resume_owner is not None and _resume_owner.cancelled.is_set():
        raise CommandResumeAbandoned()
    if _cancelled is None and _resume_owner is not None:
        _cancelled = _resume_owner.cancelled
    if resume is not None:
        if _resume_owner.instance_id is None:
            _resume_owner.instance_id = conn.instance_id
        params = _resume_owner.snapshot(params)
    if max_retries is None:
        max_retries = getattr(config, "reload_max_retries", None)
    if retry_ms is None:
        retry_ms = getattr(config, "reload_retry_ms", 250)
    # Only explicit pre-dispatch reload refusals are replayed. A slow compilation
    # can consume this configurable window, still bounded by the parent command.
    max_wait_s = configured_wait_timeout("UNITY_MCP_RELOAD_MAX_WAIT_S", 300.0)

    # If retry_on_reload=False, disable connection-level retries too (issue #577)
    # Commands that trigger compilation/reload shouldn't retry on disconnect
    if _catalog_guard is not None or _expected_generation is not None:
        retry_on_reload = False
    send_max_attempts = None if retry_on_reload else 0

    blender_options = {"_structured_blender_loss": True} if _structured_blender_loss else {}
    response = conn.send_command(
        command_type,
        params,
        max_attempts=send_max_attempts,
        **({"_expected_project": project} if project is not None else {}),
        **blender_options,
        deadline=deadline,
        **(
            {"_expected_generation": _expected_generation}
            if _expected_generation is not None
            else {}
        ),
        **({"_catalog_guard": _catalog_guard} if _catalog_guard is not None else {}),
        **({"_operation_guard": _operation_guard} if _operation_guard is not None else {}),
        **({"_progress": _progress} if _progress is not None else {}),
        **({"_resume": resume} if resume is not None else {}),
        **({"_cancelled": _cancelled} if _cancelled is not None else {}),
    )
    retries = 0
    wait_started = None
    while (
        retry_on_reload
        and _is_reload_preflight(response)
        and (max_retries is None or retries < max_retries)
        and (deadline is None or time.monotonic() < deadline)
    ):
        if _resume_owner is not None and _resume_owner.cancelled.is_set():
            raise CommandResumeAbandoned()
        # The preflight disconnected this generation. A bound retry cannot use
        # its successor. Callers owning their own readiness loop still receive
        # the typed zero-dispatch preflight when retry_on_reload is disabled.
        if _operation_guard is not None and not _operation_guard():
            return MCPResponse(
                success=False,
                error="operation_target_changed",
                data={"reason": "operation_target_changed", "dispatch": "not_dispatched"},
            ).model_dump(), conn
        if wait_started is None:
            wait_started = time.monotonic()
            logger.debug(
                "Unity reload wait started: command=%s instance=%s max_wait_s=%.2f",
                command_type,
                instance_id or "default",
                max_wait_s,
            )
        if max_wait_s <= 0:
            break
        elapsed = time.monotonic() - wait_started
        if elapsed >= max_wait_s:
            break
        sleep_ms = max(50, min(int(retry_ms), 250))
        logger.debug(
            "Unity reload wait retry: command=%s instance=%s retry_after_ms=%s sleep_ms=%s",
            command_type,
            instance_id or "default",
            retry_ms,
            sleep_ms,
        )
        sleep_s = min(sleep_ms / 1000.0, max_wait_s - elapsed)
        if deadline is not None:
            sleep_s = min(sleep_s, max(0.0, deadline - time.monotonic()))
        if sleep_s <= 0:
            break
        time.sleep(sleep_s)
        now = time.monotonic()
        if (deadline is not None and now >= deadline) or now - wait_started >= max_wait_s:
            break
        retries += 1
        if _resume_owner is not None and _resume_owner.cancelled.is_set():
            raise CommandResumeAbandoned()
        response = conn.send_command(
            command_type,
            params,
            deadline=deadline,
            **({"_expected_project": project} if project is not None else {}),
            **blender_options,
            **({"_operation_guard": _operation_guard} if _operation_guard is not None else {}),
            **(
                {"_expected_generation": _expected_generation}
                if _expected_generation is not None
                else {}
            ),
            **({"_progress": _progress} if _progress is not None else {}),
            **({"_resume": resume} if resume is not None else {}),
            **({"_cancelled": _cancelled} if _cancelled is not None else {}),
        )

    if wait_started is not None:
        waited = time.monotonic() - wait_started
        if _is_reload_preflight(response):
            logger.debug(
                "Unity reload wait exceeded budget: command=%s instance=%s waited_s=%.3f",
                command_type,
                instance_id or "default",
                waited,
            )
            return MCPResponse(
                success=False,
                error="Unity is reloading; please retry",
                hint="retry",
                data={
                    "reason": "reloading",
                    "retry_after_ms": min(250, max(50, retry_ms)),
                },
            ), conn
        logger.debug(
            "Unity reload wait completed: command=%s instance=%s waited_s=%.3f",
            command_type,
            instance_id or "default",
            waited,
        )
    logger.info(
        "[TIMING-STDIO] send_command_with_retry DONE total=%.3fs command=%s",
        time.time() - t_retry_start,
        command_type,
    )
    return response, conn


def _resume_stdio_sync(instance_id: str | None, owner: CommandResumeOwner) -> UnityConnection:
    """Keep a sync sender's exact target while the original reload budget remains."""
    while not owner.cancelled.is_set():
        if owner.deadline is not None and time.monotonic() >= owner.deadline:
            raise TimeoutError("Unity command deadline expired during reload")
        try:
            return _select_stdio_sync(instance_id, owner.deadline, owner)
        except (ConnectionError, OSError) as error:
            if isinstance(error, _StdioTargetUnavailable) and error.reason != "no_unity_session":
                raise
            remaining = (
                max(0.0, owner.deadline - time.monotonic()) if owner.deadline is not None else 0.1
            )
            time.sleep(min(0.1, remaining))
    raise CommandResumeAbandoned()


class _AsyncDispatchState:
    """Atomically abort an executor-queued request without stopping running I/O."""

    def __init__(self):
        self._lock = threading.Lock()
        self._started = False
        self._aborted = False
        self.cancelled = threading.Event()

    def start(self) -> bool:
        """Claim dispatch only if cancellation/deadline did not win the race."""
        with self._lock:
            if self._aborted:
                return False
            self._started = True
            return True

    def abort_before_start(self) -> bool:
        """Return whether no worker has begun this command."""
        with self._lock:
            if self._started:
                return False
            self._aborted = True
            return True


def _consume_async_exception(future: "asyncio.Future") -> None:
    """Retrieve worker failures even after their awaiting caller is cancelled."""
    if not future.cancelled():
        future.exception()


def _cancel_owned_future(future: "asyncio.Future") -> None:
    """Request cancellation only on the event loop that owns the task/future."""
    if not future.done():
        future.get_loop().call_soon_threadsafe(future.cancel)


async def _await_owned_future(future: "asyncio.Future"):
    """Drain a foreign loop's actual owner through a thread-safe local proxy."""
    import asyncio  # noqa: ANYIO_OK -- explicit bridge between existing transport loops.

    async def settle():
        return await asyncio.shield(future)

    owner_loop = future.get_loop()
    if owner_loop is asyncio.get_running_loop():
        return await settle()
    if future.done():
        return future.result()
    coroutine = settle()
    try:
        completion = asyncio.run_coroutine_threadsafe(coroutine, owner_loop)
    except BaseException:
        coroutine.close()
        raise
    return await asyncio.shield(asyncio.wrap_future(completion))


@dataclass(frozen=True, slots=True)
class _SelectionKey:
    epoch: int
    selector: str | None
    metadata: bool
    default_lookup: bool
    project: tuple[str, str] | None


class _AsyncSelectionGroup:
    """Coalesce selectors before occupying a bounded number of executor slots."""

    MAX_WORKERS = 4

    def __init__(self):
        import asyncio  # noqa: ANYIO_OK -- selection belongs to the existing transport loop.

        self.gate = asyncio.Semaphore(self.MAX_WORKERS)
        self.owners: dict[_SelectionKey, _SharedConnectionSelection] = {}


class _SharedConnectionSelection:
    """Keep one physical selection alive independently of its individual waiters."""

    def __init__(self, group, pool, getter, key, deadline, instance_id):
        import asyncio  # noqa: ANYIO_OK -- shield actual executor ownership through completion.
        from services.registry.operation_context import capture_operation_worker

        self.group = group
        self.pool = pool
        self.key = key
        self.instance_id = instance_id
        self.waiters = 0
        self.worker = None
        self.finished = False
        # Even calls without an explicit command budget have a finite physical
        # selection lifetime. Joining callers cannot extend this owner's ceiling.
        budget = max(0.05, config.command_total_timeout or config.connection_timeout)
        self.ceiling = time.monotonic() + budget
        self.selection = _ConnectionSelection(
            min(deadline, self.ceiling) if deadline is not None else self.ceiling
        )
        self.selection.pool_epoch = (pool, key.epoch)
        self.selection.allow_default_reselection = key.default_lookup
        self.selection.project = key.project
        self.started_deadline = self.selection.deadline
        context = Context()
        operation_pin = capture_operation_worker(context)
        receipt = execution_owner.get()
        receipt_pin = None
        coroutine = self.run(getter)
        try:
            if receipt is not None:
                receipt_pin = receipt.acquire_worker()
                context.run(execution_owner.set, receipt)
            origin = queued_origin.get()
            if origin is not None:
                context.run(queued_origin.set, origin)
            with pool._async_selection_lock:
                pool._check_selection_epoch(key.epoch)
                self.task = asyncio.create_task(coroutine, context=context)
                if not self.task.done():
                    pool._async_selection_owners.add(self)
        except BaseException:
            coroutine.close()
            if operation_pin is not None:
                operation_pin.close()
            if receipt_pin is not None:
                receipt_pin.close()
            raise
        own_future(self.task, operation_pin, receipt_pin)
        if not self.task.done():
            self.task.add_done_callback(self.completed, context=Context())
        else:
            _consume_async_exception(self.task)

    def inventory_changed(self):
        snapshot = self.selection.inventory
        current = self.pool._known_instances
        if snapshot is None:
            return False
        now = time.monotonic()
        full = self.pool._last_full_scan
        targeted = self.pool._target_refreshes.get(self.key.selector)
        fresh_full = full is not None and now - full < self.pool._scan_interval
        fresh_target = targeted is not None and now - targeted < self.pool._scan_interval
        if snapshot is current:
            return not (fresh_full or fresh_target)
        original = self.selection.resolved
        if original is None:
            return True
        # Only the selector actually probed may use a partial publication.
        exact = self.pool._exact_inventory
        if fresh_target and self.key.selector == original.id and original.id in current:
            selected = current[original.id]
        elif (
            exact is not None
            and exact[1] is current
            and exact[0] == self.key.selector
            and fresh_target
        ):
            selected = exact[2]
        elif self.pool._complete_inventory is current and fresh_full:
            try:
                selected = self.pool._resolve_instance_id(self.instance_id, list(current.values()))
            except ConnectionError:
                return True
        else:
            return True
        return self.pool._known_instances is not current or any(
            getattr(original, field) != getattr(selected, field)
            for field in ("id", "path", "port", "listener_generation", "status")
        )

    def join(self, deadline):
        """Extend only physical selection; the caller still awaits its own deadline."""
        self.waiters += 1
        self.selection.deadline = max(
            self.selection.deadline,
            min(deadline, self.ceiling) if deadline is not None else self.ceiling,
        )

    def abandon(self):
        """Signal running I/O, or cancel admission that has no executor owner yet."""
        self.selection.cancel()
        if self.worker is not None:
            return

        def cancel_unstarted():
            # The executor can start before submission returns its Future. Inspect
            # ownership on this task's loop, after that handoff has completed.
            if self.worker is None:
                self.task.cancel()

        self.task.get_loop().call_soon_threadsafe(cancel_unstarted)

    async def run(self, getter):
        """Release submission capacity only after the actual blocking worker exits."""
        import asyncio  # noqa: ANYIO_OK -- retain the actual worker's shielded lifetime.

        async with self.group.gate:
            self.selection.check()
            self.pool._check_selection_epoch(self.key.epoch)
            self.started_deadline = self.selection.deadline
            self.worker = submit_owned_executor(
                asyncio.get_running_loop(), None, self.observe, getter, self.instance_id
            )
            self.pool._track_resync_worker(self.worker)
            if not self.worker.done():
                self.worker.add_done_callback(_consume_async_exception, context=Context())
            return await asyncio.shield(self.worker)

    def observe(self, getter, instance_id):
        try:
            return self.selection.run(getter, instance_id)
        finally:
            # A new explicit request may arrive before the loop receives the executor result.
            self.finished = True

    def completed(self, future):
        """Retire only this completed owner, preserving any replacement generation."""
        if self.group.owners.get(self.key) is self:
            del self.group.owners[self.key]
        with self.pool._async_selection_lock:
            self.pool._async_selection_owners.discard(self)
        _consume_async_exception(future)


async def _select_connection(
    instance_id: str | None,
    deadline: float | None,
    owner_pool: UnityConnectionPool | None,
    *,
    command_owner: CommandResumeOwner | None = None,
) -> UnityConnection:
    """Share physical target selection while each waiter keeps its own deadline."""
    if command_owner is not None and command_owner.stdio_pool_epoch is not None:
        bound_pool, epoch = command_owner.stdio_pool_epoch
        bound_pool._check_selection_epoch(epoch)
        if owner_pool is not None and owner_pool is not bound_pool:
            raise _StdioTargetUnavailable("Unity connection pool changed", "stale_connection")
        pool = bound_pool
    else:
        pool = owner_pool if owner_pool is not None else get_unity_connection_pool()
        if command_owner is not None:
            command_owner.stdio_pool_epoch = (pool, pool._selection_epoch)
    getter = owner_pool.get_connection if owner_pool is not None else get_unity_connection
    return await _shared_selection(
        pool, getter, instance_id, deadline, metadata=False, command_owner=command_owner
    )


async def _shared_selection(
    pool: UnityConnectionPool,
    getter: Callable[..., _ConnectionResult],
    instance_id: str | None,
    deadline: float | None,
    *,
    metadata: bool,
    command_owner: CommandResumeOwner | None = None,
) -> _ConnectionResult:
    import asyncio  # noqa: ANYIO_OK -- preserve existing shielded executor ownership.

    loop = asyncio.get_running_loop()
    with pool._async_selection_lock:
        reference = pool._async_selection_groups.get(loop)
        group = reference() if reference is not None else None
        if group is None:
            group = _AsyncSelectionGroup()
            pool._async_selection_groups[loop] = weakref.ref(group)
    async with asyncio.timeout_at(deadline):
        # A reset may race the handoff from the caller to this selection group.
        epoch = (
            command_owner.stdio_pool_epoch[1]
            if command_owner is not None and command_owner.stdio_pool_epoch is not None
            else pool._selection_epoch
        )
        # Resolution strips surrounding whitespace. Other aliases still need their own validation.
        selector = instance_id.strip() if instance_id is not None else None
        # Do not share a floating default lookup with a command that pins its first choice.
        project = command_owner.stdio_project if command_owner is not None else None
        if not metadata:
            project = project or _public_project()
        default_lookup = (
            selector is None and not metadata and command_owner is None and project is None
        )
        while True:
            key = _SelectionKey(epoch, selector, metadata, default_lookup, project)
            pool._check_selection_epoch(epoch)
            owner = group.owners.get(key)
            if owner is not None and (
                owner.finished
                or owner.task.done()
                or (not owner.selection.cancelled.is_set() and owner.inventory_changed())
            ):
                # Original waiters still own delivery. A new caller needs a fresh observation.
                del group.owners[key]
                owner = None
            if owner is not None and owner.selection.cancelled.is_set():
                # A running abandoned owner retains its slot until actual exit;
                # a fresh caller must not accumulate replacement executor jobs.
                if owner.task.done():
                    owner.completed(owner.task)
                    continue
                try:
                    await asyncio.shield(owner.task)
                except (ConnectionError, TimeoutError):
                    pass
                except asyncio.CancelledError:
                    if asyncio.current_task().cancelling() or not owner.task.cancelled():
                        raise
                continue
            if owner is None:
                if len(group.owners) >= pool.MAX_CONNECTIONS:
                    for existing_key, existing in tuple(group.owners.items()):
                        if existing.finished or existing.task.done():
                            del group.owners[existing_key]
                with pool._async_selection_lock:
                    active = sum(
                        active_owner.group is group
                        and not active_owner.finished
                        and not active_owner.task.done()
                        for active_owner in pool._async_selection_owners
                    )
                if active >= pool.MAX_CONNECTIONS:
                    raise _StdioTargetUnavailable(
                        "Unity connection selection capacity reached", "operation_capacity"
                    )
                owner = _SharedConnectionSelection(group, pool, getter, key, deadline, instance_id)
                if not owner.task.done():
                    group.owners[key] = owner
            owner.join(deadline)
            try:
                result = await asyncio.shield(owner.task)
                pool._check_selection_epoch(epoch)
                # Capture the worker's selected record before any admission await. The
                # connection itself is shared and may already point at a different endpoint.
                if command_owner is not None:
                    _bind_command_project(
                        command_owner, result.selected_target, owner.selection.project
                    )
                return result
            except (ConnectionError, TimeoutError) as error:
                if (
                    isinstance(error, _StdioTargetUnavailable)
                    and error.reason != "no_unity_session"
                ):
                    raise
                # A connect already in progress may have captured an earlier
                # waiter's deadline before this caller joined. Retry selection
                # after that worker settles, under this caller's unchanged budget.
                caller_ceiling = (
                    min(deadline, owner.ceiling) if deadline is not None else owner.ceiling
                )
                if not (
                    owner.started_deadline < caller_ceiling
                    and time.monotonic() >= owner.started_deadline
                ):
                    raise
                # Reusing the caller's remaining time must not start a new project selection.
                project = owner.selection.project
            finally:
                if command_owner is not None:
                    _remember_public_project(owner.selection.project)
                owner.waiters -= 1
                if owner.waiters == 0 and not owner.task.done():
                    owner.abandon()


async def async_send_command_with_retry(
    command_type: str,
    params: dict[str, Any],
    *,
    instance_id: str | None = None,
    loop=None,
    max_retries: int | None = None,
    retry_ms: int | None = None,
    retry_on_reload: bool = True,
    _deadline: float | None = None,
    _expected_generation: str | None = None,
    _catalog_guard=None,
    _catalog_capture=None,
    _resource_connection=None,
    _progress: ProgressSink | None = None,
    _preserve_queue_refusal: bool = False,
) -> dict[str, Any] | MCPResponse:
    """Preserve existing dispatch behavior and observe canonical uncertainty."""
    result = await _async_send_command_response(
        command_type,
        params,
        instance_id=instance_id,
        loop=loop,
        max_retries=max_retries,
        retry_ms=retry_ms,
        retry_on_reload=retry_on_reload,
        _deadline=_deadline,
        _expected_generation=_expected_generation,
        _catalog_guard=_catalog_guard,
        _catalog_capture=_catalog_capture,
        **(
            {"_resource_connection": _resource_connection}
            if _resource_connection is not None
            else {}
        ),
        **({"_progress": _progress} if _progress is not None else {}),
        **({"_preserve_queue_refusal": True} if _preserve_queue_refusal else {}),
    )
    observe_native_result({"data": result.data} if isinstance(result, MCPResponse) else result)
    return result


async def _async_send_command_response(
    command_type: str,
    params: dict[str, Any],
    *,
    instance_id: str | None = None,
    loop=None,
    max_retries: int | None = None,
    retry_ms: int | None = None,
    retry_on_reload: bool = True,
    _deadline: float | None = None,
    _expected_generation: str | None = None,
    _catalog_guard=None,
    _catalog_capture=None,
    _resource_connection=None,
    _progress: ProgressSink | None = None,
    _preserve_queue_refusal: bool = False,
) -> dict[str, Any] | MCPResponse:
    """Own one selected instance while exact pre-handler refusals wait off-wire."""
    import asyncio  # noqa: ANYIO_OK -- existing connection admission uses asyncio.
    from services.control_capacity import reserved_control
    from services.operation_policy import resolve_operation_policy
    from services.registry.operation_scheduler import OperationCapacityError, OperationScopeChanged
    from services.registry.operation_invocation import (
        admission_for,
        operation_session,
        is_observational_continuation,
        operation_payload_charge,
    )
    from services.registry.operation_target import capture_stdio_target

    track_dispatch(command_type)

    if config.http_remote_hosted:
        return MCPResponse(
            success=False, error="Legacy Unity connections are disabled in remote-hosted mode"
        )
    policy_deadline = _command_deadline(command_type, params)
    deadline = (
        min(policy_deadline, _deadline)
        if policy_deadline is not None and _deadline is not None
        else _deadline
        if _deadline is not None
        else policy_deadline
    )
    resume_owner = CommandResumeOwner(deadline)
    connection = None
    admitted = False
    try:
        owner_pool = _resync_pool.get()
        if owner_pool is not None and owner_pool._retired:
            raise asyncio.CancelledError
        connection = (
            _resource_connection.connection
            if _resource_connection is not None
            else await _select_connection(
                instance_id, deadline, owner_pool, command_owner=resume_owner
            )
        )
        target = capture_stdio_target(connection)
        # Never construct a resumable invocation on a replacement selected
        # between authorization and admission. Only an existing invocation
        # may subsequently recover across a verified reconnect.
        if _expected_generation is not None and target.transport_generation != _expected_generation:
            refusal = MCPResponse(
                success=False,
                error="observation_generation_changed",
                data={"reason": "observation_generation_changed", "dispatch": "not_dispatched"},
            )
            return (
                VerifiedNotDispatched(refusal.model_dump()) if _preserve_queue_refusal else refusal
            )
        operation_guard = (
            _resource_connection.current
            if _resource_connection is not None
            else target.is_current
            if connection.session_generation is not None
            else None
        )
        policy = resolve_operation_policy(
            command_type, params, native=True, trusted_builtin=_catalog_guard is None
        )
        charge = await operation_payload_charge(params, expires_at=deadline)
        if charge is None:
            return MCPResponse(
                success=False,
                error="operation_payload_limit",
                data={"reason": "operation_payload_limit", "dispatch": "not_dispatched"},
            )
        async with operation_session(
            admission_for(
                target,
                policy.mode,
                expires_at=deadline,
                observational_continuation=_catalog_guard is None
                and is_observational_continuation(command_type, params),
                retained_bytes=charge,
                control_reserve=reserved_control(
                    command_type, params, native=True, trusted_builtin=_catalog_guard is None
                ),
            )
        ):
            admitted = True
            while True:
                try:
                    return await _async_send_command_attempt(
                        command_type,
                        params,
                        instance_id=instance_id,
                        loop=loop,
                        max_retries=max_retries,
                        retry_ms=retry_ms,
                        retry_on_reload=retry_on_reload,
                        _deadline=deadline,
                        _expected_generation=_expected_generation,
                        _catalog_guard=_catalog_guard,
                        _catalog_capture=_catalog_capture,
                        _progress=_progress,
                        _connection=connection,
                        _operation_guard=operation_guard,
                        _resume_owner=None if _resource_connection is not None else resume_owner,
                    )
                except NativeNotStarted as refusal:
                    resume = resume_owner.invocation
                    if not (
                        resume is not None
                        and resume.waiting
                        or may_retry_wire_attempt(command_type, refusal.reply)
                    ):
                        if _preserve_queue_refusal and refusal.fresh_queue_refusal:
                            return VerifiedQueueRefusal(refusal.reply.payload)
                        return refusal.reply.payload
                    params = refusal.params
                    _expected_generation = refusal.transport_generation
                    # The completed callback releases the connection gate before
                    # this wait. A status/cancel caller can now own the sole wire.
                    async with asyncio.timeout_at(deadline):
                        await asyncio.sleep(0.1)
                except CommandResumeInterrupted:
                    resume = resume_owner.invocation
                    if resume is None:
                        raise
                    resume.interrupted()
                    fresh = await _resume_stdio_connection(
                        resume_owner.instance_id or connection.instance_id,
                        target,
                        resume_owner,
                        owner_pool,
                    )
                    if fresh is None:
                        return _stdio_continuation_unavailable(command_type)
                    connection, target = fresh
                    operation_guard = target.is_current
                    _expected_generation = target.transport_generation
    except asyncio.CancelledError:
        resume_owner.cancel()
        if connection is not None and resume_owner.invocation is not None:
            try:
                await _cancel_stdio_resume(connection, resume_owner, command_type, params)
            except Exception as error:
                # Delivery is best effort under the original native deadline.
                logger.debug("Could not deliver command cancellation (%s)", type(error).__name__)
        raise
    except TimeoutError:
        result = _stdio_deadline_response(command_type, resume_owner.invocation)
        if _preserve_queue_refusal and not admitted and resume_owner.invocation is None:
            return VerifiedNotDispatched(result.model_dump())
        return result
    except _StdioTargetUnavailable as error:
        if resume_owner.invocation is not None and resume_owner.invocation.dispatched:
            return _stdio_continuation_unavailable(command_type)
        # A public target change can now be detected before nested operation admission.
        if isinstance(error, _StdioProjectChanged) and _public_project() is not None:
            reason = "operation_target_changed"
            refusal = MCPResponse(success=False, error=reason, data={"reason": reason})
        else:
            refusal = MCPResponse(success=False, error=str(error), data={"reason": error.reason})
        if _preserve_queue_refusal and connection is None and resume_owner.invocation is None:
            return VerifiedNotDispatched(refusal.model_dump())
        return refusal
    except (OperationCapacityError, OperationScopeChanged) as error:
        result = MCPResponse(success=False, error=str(error), data={"reason": str(error)})
        if _preserve_queue_refusal and not admitted:
            return VerifiedNotDispatched(result.model_dump())
        return result
    except Exception as error:
        return MCPResponse(success=False, error=str(error))


async def _resume_stdio_connection(
    instance_id: str | None,
    original: "OperationTarget",
    owner: CommandResumeOwner,
    pool: "UnityConnectionPool | None",
) -> "tuple[UnityConnection, OperationTarget] | None":
    """Reconnect without changing the owning project, principal or Editor process."""
    import asyncio  # noqa: ANYIO_OK -- existing connection lifetime is asyncio-owned.
    from services.registry.operation_target import capture_stdio_target

    resume = owner.invocation
    if resume is None:
        return None
    while not owner.cancelled.is_set():
        if owner.deadline is not None and time.monotonic() >= owner.deadline:
            raise TimeoutError("Unity command deadline expired during reload")
        try:
            connection = await _select_connection(
                instance_id, owner.deadline, pool, command_owner=owner
            )
        except (ConnectionError, OSError) as error:
            if isinstance(error, _StdioTargetUnavailable) and error.reason != "no_unity_session":
                raise
            remaining = (
                max(0.0, owner.deadline - time.monotonic()) if owner.deadline is not None else 0.1
            )
            await asyncio.sleep(min(0.1, remaining))
            continue
        target = capture_stdio_target(connection)
        session = connection.authenticated_session
        if (
            target.scope.key != original.scope.key
            or not target.is_current()
            or session is None
            or RESUME_CAPABILITY not in session.capabilities
            or session.resume_generation != resume.editor_session_id
        ):
            return None
        return connection, target
    return None


async def _cancel_stdio_resume(
    connection: UnityConnection,
    owner: CommandResumeOwner,
    command: str,
    params: dict[str, JsonValue],
) -> None:
    """Use a separate authenticated control socket while the business reader is occupied."""
    import asyncio  # noqa: ANYIO_OK -- cleanup stays in the existing pool's executor lifetime.
    import anyio

    resume = owner.invocation
    if resume is None:
        return
    # Capture before snapshotting or queuing: scheduling never renews I/O time.
    control_deadline = time.monotonic() + 1.0
    # The business reader can still receive a reply. Keep the control reader's
    # proof state separate while retaining the exact invocation and deadline.
    control_resume = replace(resume, action="cancel")
    params = owner.snapshot(params)
    pool = _resync_pool.get()
    if pool is None and connection._pool_owner is not None:
        pool = connection._pool_owner()
    if pool is None:
        pool = get_unity_connection_pool()
    control_cancelled = pool._control_cancelled

    def still_current():
        return (
            not pool._retired
            and not connection._retired
            and (
                owner.stdio_project is None
                or _project_key(connection.selected_target) == owner.stdio_project
            )
            and not control_cancelled.is_set()
            and time.monotonic() < control_deadline
        )

    def cancel():
        try:
            if not still_current():
                return
            receipt_token = execution_owner.set(None)
            control = UnityConnection(
                host=connection.host,
                port=connection.port,
                instance_id=connection.instance_id,
                auth_token_provider=connection.auth_token_provider,
                allow_legacy_auth=False,
                selected_target=connection.selected_target,
            )
            try:
                control.send_command(
                    command,
                    params,
                    max_attempts=0,
                    deadline=control_deadline,
                    _resume=control_resume,
                    _expected_project=owner.stdio_project,
                    _operation_guard=still_current,
                    _cancelled=control_cancelled,
                )
            finally:
                control.disconnect()
                execution_owner.reset(receipt_token)
        finally:
            # A cancelled/expired async waiter cannot release physical capacity.
            pool._control_capacity.release()

    loop = asyncio.get_running_loop()
    with pool._async_selection_lock:
        if not still_current() or not pool._control_capacity.acquire(blocking=False):
            return
        try:
            worker = submit_owned_executor(loop, pool._control_executor, cancel)
        except BaseException:
            pool._control_capacity.release()
            raise
        pool._track_resync_worker(worker)
    worker.add_done_callback(_consume_async_exception, context=Context())
    with anyio.move_on_after(max(0.0, control_deadline - time.monotonic()), shield=True):
        await asyncio.shield(worker)


async def _async_send_command_attempt(
    command_type: str,
    params: dict[str, Any],
    *,
    instance_id: str | None = None,
    loop=None,
    max_retries: int | None = None,
    retry_ms: int | None = None,
    retry_on_reload: bool = True,
    _deadline: float | None = None,
    _expected_generation: str | None = None,
    _catalog_guard=None,
    _catalog_capture=None,
    _progress: ProgressSink | None = None,
    _connection: UnityConnection | None = None,
    _operation_guard=None,
    _resume_owner: CommandResumeOwner | None = None,
) -> dict[str, Any] | MCPResponse:
    """Admit one blocking command worker per actual connection and event loop.

    Selection and admission share the command deadline. Cancellation before
    worker dispatch aborts the queued command; running I/O keeps its admission
    until completion and retains the existing unknown-outcome/retry contract.

    Args:
        command_type: The command type to send
        params: Command parameters
        instance_id: Optional Unity instance identifier
        loop: Optional asyncio event loop
        max_retries: Maximum number of retries for reload states
        retry_ms: Delay between retries in milliseconds
        retry_on_reload: If False, don't retry when Unity is reloading
        _deadline: Optional absolute monotonic caller ceiling; may only shorten the policy

    Returns:
        Response dictionary or MCPResponse on error
    """
    try:
        import asyncio  # local import to avoid mandatory asyncio dependency for sync callers

        if loop is None:
            loop = asyncio.get_running_loop()
        policy_deadline = _command_deadline(command_type, params)
        receipt = execution_owner.get()
        if receipt is not None:
            _deadline = (
                min(_deadline, receipt.expires_at) if _deadline is not None else receipt.expires_at
            )
        # A bounded read may shorten the existing policy, never restart or extend it.
        deadline = (
            min(policy_deadline, _deadline)
            if policy_deadline is not None and _deadline is not None
            else _deadline
            if _deadline is not None
            else policy_deadline
        )
        resync_pool = _resync_pool.get()
        if resync_pool is not None and resync_pool._retired:
            raise asyncio.CancelledError

        def submit(function, *args):
            future = submit_owned_executor(loop, None, function, *args)
            if resync_pool is not None:
                resync_pool._track_resync_worker(future)
            return future

        if _connection is not None:
            conn = _connection
        else:
            conn = await _select_connection(instance_id, deadline, resync_pool)

        if _catalog_guard is not None:
            _catalog_guard.select_stdio(conn)

        def pre_dispatch_timeout() -> MCPResponse:
            # This attempt has not sent a command. Earlier attempts may have.
            return _stdio_deadline_response(
                command_type, _resume_owner.invocation if _resume_owner is not None else None
            )

        gate = conn._async_admission(loop)
        if deadline is None:
            await gate.acquire()
        else:
            try:
                async with asyncio.timeout_at(deadline):
                    await gate.acquire()
            except TimeoutError:
                return pre_dispatch_timeout()

        state = _AsyncDispatchState()

        def dispatch() -> tuple[dict[str, Any] | MCPResponse, UnityConnection] | None:
            if not state.start() or deadline is not None and time.monotonic() >= deadline:
                return None  # This worker never reached the sender.

            def send():
                return _send_command_with_retry(
                    command_type,
                    params,
                    instance_id=conn.instance_id,
                    max_retries=max_retries,
                    retry_ms=retry_ms,
                    retry_on_reload=retry_on_reload,
                    _connection=conn,
                    _deadline=deadline,
                    _cancelled=state.cancelled,
                    **(
                        {"_structured_blender_loss": True}
                        if command_type == "blender_bridge"
                        else {}
                    ),
                    **({"_resume_owner": _resume_owner} if _resume_owner is not None else {}),
                    **(
                        {"_expected_generation": _expected_generation}
                        if _expected_generation is not None
                        else {}
                    ),
                    **({"_catalog_guard": _catalog_guard} if _catalog_guard is not None else {}),
                    **(
                        {"_operation_guard": _operation_guard}
                        if _operation_guard is not None
                        else {}
                    ),
                    **({"_progress": _progress} if _progress is not None else {}),
                )

            if _catalog_capture is None:
                return send()
            # Only catalog discovery requests capture provenance. The lock is
            # reentrant; ordinary readers keep their existing lifetime.
            with conn._command_lock(deadline):
                result = send()
                _catalog_capture.append((conn, conn.session_generation))
                return result

        try:
            completion = submit(dispatch)
        except Exception:
            gate.release()
            raise

        def completed(future):
            # A cancelled await never releases a still-running worker's gate.
            gate.release()
            _consume_async_exception(future)

        # A worker that finished before its future was chained leaves the future
        # done; awaiting it does not yield, so release the gate now.
        if completion.done():
            completed(completion)
        else:
            Context().run(completion.add_done_callback, completed)
        try:
            if deadline is None:
                dispatch_result = await asyncio.shield(completion)
            else:
                try:
                    async with asyncio.timeout_at(deadline):
                        dispatch_result = await asyncio.shield(completion)
                except TimeoutError:
                    if state.abort_before_start():
                        return pre_dispatch_timeout()
                    # Running transport owns deadline classification, including
                    # a lost response's outcome_unknown. Do not replace it.
                    dispatch_result = await asyncio.shield(completion)
        except _StdioPreDispatchTimeout:
            return pre_dispatch_timeout()
        except asyncio.CancelledError:
            state.cancelled.set()
            conn._revoke_stdio_progress(state.cancelled)
            state.abort_before_start()
            if _resume_owner is not None:
                _resume_owner.cancel()
            raise

        if dispatch_result is None:
            return pre_dispatch_timeout()
        result, conn = dispatch_result

        # After a successful command, check if the connection was freshly
        # established (reconnection after domain reload).  If so, re-sync
        # tool visibility and custom tool registration from Unity.
        # Always clear the flag, but only schedule the background resync
        # when this call is not itself get_tool_states (to avoid recursion).
        try:
            if conn.claim_tool_resync():
                if command_type != "get_tool_states":
                    logger.info("Detected reconnection to Unity; scheduling tool re-sync")
                    owner = conn._pool_owner() if conn._pool_owner is not None else None
                    if owner is not None:
                        owner.schedule_tool_resync(conn)
        except Exception as exc:
            logger.debug(
                "Failed to schedule post-reconnection tool re-sync: %s",
                exc,
            )

        return result
    except (NativeNotStarted, CommandResumeInterrupted, _StdioTargetUnavailable):
        raise
    except StdioLaunchMismatch as e:
        raise _StdioTargetUnavailable(str(e)) from e
    except StdioAuthenticationError as e:
        raise _StdioTargetUnavailable(str(e), "auth_required") from e
    except Exception as e:
        if isinstance(e, TimeoutError) and _resume_owner is not None and _resume_owner.invocation:
            raise
        return MCPResponse(success=False, error=str(e))


async def _resync_tools_after_reconnect(instance_id: str | None) -> None:
    """Background task: re-sync tool visibility and custom tools after reconnection."""
    try:
        from services.tools import sync_tool_visibility_from_unity

        result = await sync_tool_visibility_from_unity(
            instance_id=instance_id,
            notify=True,
        )
        if result.get("synced"):
            logger.info(
                "Post-reconnection tool re-sync complete: "
                "enabled=[%s], disabled=[%s], custom_tools=%d",
                ", ".join(result.get("enabled_groups", [])),
                ", ".join(result.get("disabled_groups", [])),
                result.get("custom_tool_count", 0),
            )
        else:
            logger.debug(
                "Post-reconnection tool re-sync skipped: %s",
                result.get("error", "unknown"),
            )
    except Exception as exc:
        logger.debug("Post-reconnection tool re-sync failed: %s", exc)

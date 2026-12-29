"""WebSocket hub for Unity plugin communication."""

from __future__ import annotations

import asyncio
import json
import logging
import os
import threading
import time
import uuid
import weakref
from hashlib import sha256
from collections.abc import Coroutine, Mapping
from concurrent.futures import Future as ThreadFuture
from dataclasses import dataclass, field, replace
from contextlib import AsyncExitStack, asynccontextmanager, nullcontext, suppress
from contextvars import ContextVar
from typing import TYPE_CHECKING, Any, ClassVar, Literal
from collections.abc import Callable

import anyio
from pydantic import ValidationError
from starlette.endpoints import WebSocketEndpoint
from starlette.websockets import WebSocket, WebSocketDisconnect, WebSocketState

from services.execution_receipt_context import execution_owner, observe_native_result, own_future
from services.execution_receipt_identity import ReceiptUnavailable
from services.command_progress import (
    CAPABILITY as PROGRESS_CAPABILITY,
    MAX_PROGRESS_BYTES,
    MAX_PROGRESS_FRAMES,
    CommandProgressUpdate,
    ProgressSink,
    ProgressSource,
)
from core import phase_diagnostics
from core.config import config
from core.constants import API_KEY_HEADER
from models.models import MCPResponse
from models.tool_diagnostics import catalog_error_message, safe_tool_name
from models.capabilities import CapabilityConnection, WIRE_CAPABILITIES
from models.response_limits import (
    MAX_RESPONSE_BYTES,
    MAX_RESPONSE_DEPTH,
    MAX_RESPONSE_NODES,
    MAX_RESPONSE_RETAINED_BYTES,
    bounded_json_text,
    response_limit_error,
    response_size,
    ResponseOwner,
    response_owner,
)
from transport.plugin_registry import (
    EditorSelectorConflict,
    NoUnitySessionError as NoUnitySessionError,
    PluginRegistry,
    PluginSession,
    ToolSettingsConflict,
)
from transport.local_project_context import (
    local_project_context,
    full_hash,
    normalized_root,
    project_root_digest,
    selected_project,
    selected_project_matches,
    ProjectSelection,
    LocalProjectContext,
)
from transport.local_http_target import configured_default, select_local_session
from transport.tool_list_notifier import ToolListNotifier
from transport.charge_ledger import ChargeLedger
from transport.json_decoder import decode_json
from transport.editor_state_store import EditorStateClock, EditorStateStore
from transport.large_result_assembler import (
    CAPABILITY as LARGE_RESULT_CAPABILITY,
    MAGIC,
    MAX_FRAME_BYTES,
    COMPRESSION_CAPABILITY,
    LargeResultAssembler,
    CompletedLargeResult,
    LargeResultProtocolError,
)
from transport.blender_timeout import blender_command_timeout, SERVER_RESPONSE_GRACE
from transport.command_timeout import (
    requested_command_timeout,
    configured_wait_timeout,
    MAX_COMMAND_TIMEOUT,
)
from transport.command_payload import CommandPreparationBusy, prepare_command
from transport.payload_processing import command_envelope, encode_command, decode_large_result
from transport.command_dispatch import (
    CommandDispatch,
    CommandNotDispatchedError as CommandNotDispatchedError,
)

# Compatibility facade: all callers share the same ContextVar and evidence types.
from transport.command_budget import (
    console_readiness_refusal,
    _CommandBudget as _CommandBudget,
    _HttpRequestBudget as _HttpRequestBudget,
    CommandEvidenceSnapshot as CommandEvidenceSnapshot,
    HttpBudgetSnapshot as HttpBudgetSnapshot,
    http_request_budget as http_request_budget,
    command_outcome_unknown as command_outcome_unknown,
    capture_http_request_budget as capture_http_request_budget,
    detached_http_request_budget as detached_http_request_budget,
    extend_http_request_deadline as extend_http_request_deadline,
)
from services.api_key_service import ApiKeyService
from services.control_capacity import (
    CONTROL_BYTES,
    CONTROL_BYTES_PER_INSTANCE,
    CONTROL_BYTES_PER_PRINCIPAL,
    CONTROL_PARTICIPANTS,
    CONTROL_PER_INSTANCE,
    CONTROL_PER_PRINCIPAL,
    CONTROL_RESULT_BYTES,
    reserved_control,
)
from services.operation_permissions import (
    JsonValue,
    OperationPermissionError,
    authorize_operation,
    required_permissions,
)
from services.credential_lease import (
    CredentialLease,
    CredentialLeaseError,
    require_credential_lease,
)
from transport.remote_auth_middleware import AUTHENTICATED_LEASE_STATE, RemoteControlAuthMiddleware
from transport.socket_write_guard import (
    SOCKET_SEND_BOUNDARY_STATE,
    SocketSendBoundary,
    socket_write_guard,
)
from services.tools.shared_tool_reads import SharedReadCapacityError, SharedToolReads
from services.tools.response_work import needs_response_worker, response_work
from services.registry.operation_context import operation_task
from transport.native_arbitration import (
    CAPABILITY as ARBITRATION_CAPABILITY,
    NativeArbitrationRequest,
    NativeNotStarted,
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
    CommandResumeClock,
    ORIGIN_CAPABILITY,
    queued_origin,
    CommandResumeProtocolError,
    CommandResumeInvocation,
    CommandResumeInterrupted,
    completed_delivery_error,
    resume_eligible,
)

if TYPE_CHECKING:
    from fastmcp import FastMCP
from transport.models import (
    WelcomeMessage,
    RegisteredMessage,
    CancelCommandMessage,
    PingMessage,
    RegisterMessage,
    RegisterToolsMessage,
    ToolSettingsCorrelation,
    ToolSettingsResult,
    TOOL_SETTINGS_CAPABILITY,
    HEARTBEAT_CAPABILITY,
    PongMessage,
    CommandResultMessage,
    CommandProgressMessage,
    CommandProgressRequest,
    ResultStartMessage,
    SessionList,
    SessionDetails,
)

logger = logging.getLogger(__name__)


def _reject_result(entry: dict, reason: str, *, observed: bool = False) -> None:
    # Only this transport-owned settlement can supply result-delivery evidence.
    # A handler can return the same public reason in its own business response.
    entry["rejected_result_observed"] = observed
    entry["future"].set_result(response_limit_error(reason))


def _result_limit_response(
    reason: str,
    *,
    phase: str,
    command_id: str | None = None,
    observed: bool | None = None,
    may_mutate: bool = False,
    completed_command: str | None = None,
) -> dict[str, Any]:
    response = (
        completed_delivery_error(completed_command, reason)
        if completed_command is not None
        else response_limit_error(reason)
    )
    data = response["data"]
    data["phase"] = phase
    data["dispatch"] = "dispatched" if command_id is not None else "not_dispatched"
    if command_id is not None:
        data["command_id"] = command_id
    if observed is not None:
        data["observed"] = observed
    if command_id is not None and may_mutate and completed_command is None:
        data.update(outcome="unknown", retry_safe=False)
        response["hint"] = "inspect_state_before_retry"
        response["error"] = (
            "The command result could not be delivered. "
            "Unity may have applied the command. Inspect its target before retrying."
        )
    return response


@dataclass(frozen=True, slots=True)
class _EditorStatePublication:
    """Registry-derived routing captured during the authenticated registration."""

    user_id: str | None
    project_hash: str
    session_id: str
    generation: str


def _read_bounded_wait_env(name: str, default_s: float, max_s: float) -> float:
    """Read a finite observation window without accepting NaN or infinity."""
    return configured_wait_timeout(name, default_s, max_s)


# ---------- MCP session tracking ----------
# Track stable SDK connections, rather than SDK v2's per-request sessions.
_active_mcp_sessions: weakref.WeakSet = weakref.WeakSet()


def _install_session_tracking(mcp: "FastMCP") -> None:
    """Observe client connections through FastMCP's middleware lifecycle."""
    from transport.session_tracking import SessionTrackingMiddleware

    if not any(isinstance(item, SessionTrackingMiddleware) for item in mcp.middleware):
        mcp.add_middleware(SessionTrackingMiddleware(_active_mcp_sessions))


class _SelectedProjectChanged(NoUnitySessionError):
    """A different local project now answers this request's selector."""


class PluginDisconnectedError(RuntimeError):
    """Raised when a plugin WebSocket disconnects while commands are in flight."""


@dataclass(frozen=True, slots=True)
class _SessionRoute:
    registry: PluginRegistry
    session_id: str
    project_hash: str
    user_id: str | None
    project_name: str | None = None
    project_path: str | None = field(default=None, repr=False)


class _SyncWaitInterrupted(RuntimeError):
    def __init__(self, detail: str, *, started: bool) -> None:
        super().__init__(detail)
        self.started = started


@dataclass(frozen=True, slots=True)
class _ConnectionReadIdentity:
    """Pin a read to one registered principal, socket and admission epoch."""

    session_id: str
    user_id: str | None
    socket_id: int
    generation: str
    command_epoch: int | None
    state_epoch: int


@dataclass(frozen=True, slots=True)
class _PendingResult:
    entry_id: int
    future: weakref.ReferenceType[asyncio.Future]

    @classmethod
    def capture(cls, entry):
        return cls(id(entry), weakref.ref(entry["future"]))

    def matches(self, entry) -> bool:
        return entry is not None and id(entry) == self.entry_id and self.future() is entry["future"]


@dataclass(frozen=True, slots=True)
class _ResultWork:
    """Captured pending identity and capacity held through actual response work."""

    command_id: str
    entry: dict[str, Any]  # The Hub's existing pending-entry boundary.
    pending: _PendingResult
    generation: str | None
    lock: asyncio.Lock
    owner: ResponseOwner
    max_retained_bytes: int
    credential: CredentialLease | None
    ingress: _IngressWork | None = None


@dataclass(frozen=True, slots=True)
class _LargeResultFailure:
    """Expected decode failure without a payload-owning exception traceback."""

    reason: str
    command_id: str


@dataclass(frozen=True, slots=True)
class _IngressWork:
    """One raw frame and decoded graph, owned through dispatch's frame cleanup."""

    websocket: WebSocket
    session_id: str | None
    admission: tuple[WebSocket, str | None] | None
    generation: str | None
    lock: asyncio.Lock | None
    credential: CredentialLease | None
    raw_owner: ResponseOwner
    graph_owner: ResponseOwner
    max_retained_bytes: int
    pending: dict[str, _PendingResult]

    def release(self) -> None:
        self.raw_owner.release()
        self.graph_owner.release()


@dataclass(slots=True)
class _IngressScope:
    """Mutable frame handoff: decode attaches ownership; dispatch clears it."""

    work: _IngressWork | None = None
    discarded: bool = False
    background_results: bool = False


_ingress_scope: ContextVar[_IngressScope | None] = ContextVar("plugin_ingress_scope", default=None)


class _PluginMessageLimitError(ValueError):
    """The existing preparse byte, depth or node ceiling was exceeded."""


class InstanceSelectionRequiredError(RuntimeError):
    """Raised when the caller must explicitly select a Unity instance."""

    _SELECTION_REQUIRED = (
        "Unity instance selection is required. "
        "Call set_active_instance with Name@hash from mcpforunity://instances."
    )
    _MULTIPLE_INSTANCES = (
        "Multiple Unity instances are connected. "
        "Call set_active_instance with Name@hash from mcpforunity://instances."
    )

    def __init__(self, message: str | None = None, available_instances: list[str] | None = None):
        # Carried structurally so the transport layer can surface the ids without
        # parsing the message; also appended to the text for parity with the stdio
        # guard, which lists the ids inline.
        self.available_instances = available_instances or []
        text = message or self._SELECTION_REQUIRED
        if self.available_instances:
            text = f"{text} Available instances: {self.available_instances}."
        super().__init__(text)


class _ControlReservation:
    """One scalar reserve charge pinned by real work and response delivery owners."""

    def __init__(self, ledger, key, record):
        self._ledger, self._key = ledger, key
        self._references = 1
        self._closed = False
        ledger[key] = record

    def _release(self):
        self._references -= 1
        if self._references == 0:
            self._ledger.pop(self._key, None)

    def retain(self):
        self._references += 1
        released = False

        def release():
            nonlocal released
            if not released:
                released = True
                self._release()

        return release

    def close(self):
        if not self._closed:
            self._closed = True
            self._release()


class PluginHub(WebSocketEndpoint):
    """Manages persistent WebSocket connections to Unity plugins."""

    _shutdown_reservation: object | None = None

    # configure() creates the lock and entry points guard its lifecycle. Pylint
    # only infers the class attribute's initial None value in async-with blocks.
    # pylint: disable=not-async-context-manager

    encoding = None  # Application bounds must precede JSON decoding.
    KEEP_ALIVE_INTERVAL = 15
    SERVER_TIMEOUT = 30
    COMMAND_TIMEOUT = 300
    # Server-side ping interval (seconds) - how often to send pings to Unity
    PING_INTERVAL = 10
    # Max time (seconds) to wait for pong before considering connection dead
    PING_TIMEOUT = 20
    # Timeout (seconds) for fast-fail commands like ping/read_console/get_editor_state.
    # Keep short so MCP clients aren't blocked during Unity compilation/reload/unfocused throttling.
    FAST_FAIL_TIMEOUT = 2.0
    # Fast-path commands should never block the client for long; return a retry hint instead.
    # This helps avoid the Cursor-side ~30s tool-call timeout when Unity is compiling/reloading
    # or is throttled while unfocused.
    _FAST_FAIL_COMMANDS: set[str] = {"read_console", "get_editor_state", "ping"}

    _registry: PluginRegistry | None = None
    _mcp: FastMCP | None = None
    # Index into mcp._transforms where Unity's server-level overrides start.
    # Transforms before this index are startup defaults; at and after are Unity syncs.
    _connections: dict[str, WebSocket] = {}
    # command_id -> {"future": Future, "session_id": str}
    _pending: dict[str, dict[str, Any]] = {}
    # Unlike routing entries, these survive cancellation while actual workers or
    # response delivery still own the command. Records contain only scalar charges.
    _control_reservations: ClassVar[dict[str, dict[str, Any]]] = {}
    _lock: asyncio.Lock | None = None
    _loop: asyncio.AbstractEventLoop | None = None
    # session_id -> last pong timestamp (monotonic)
    _last_pong: ClassVar[dict[str, float]] = {}
    # session_id -> ping task
    _ping_tasks: ClassVar[dict[str, asyncio.Task]] = {}
    # Recovery callers may expire before eviction finishes. Keep one owned task
    # per registry/session/socket until completion, and drain it during shutdown.
    _eviction_tasks: ClassVar[dict[tuple[int, str, int], asyncio.Task]] = {}
    _active_sends: ClassVar[dict[asyncio.Task, tuple[str, dict[str, Any]]]] = {}
    # Accepted results outlive socket/caller cancellation. Keep their actual
    # owners across configure(), with both task counts and byte reservations.
    _result_tasks: ClassVar[dict[asyncio.Task, _ResultWork]] = {}
    CLOSE_TIMEOUT = 5.0
    CANCEL_TIMEOUT = 1.0
    # Bound both retained tasks and their request/model/JSON working set. These
    # ceilings are independent of execution deadlines for legitimate long jobs.
    MAX_PENDING_COMMANDS = 256
    MAX_PENDING_PER_USER = 32
    MAX_PENDING_PER_SESSION = 16
    MAX_PENDING_PAYLOAD_BYTES = 1024 * 1024 * 1024
    MAX_PENDING_PAYLOAD_BYTES_PER_USER = 512 * 1024 * 1024
    MAX_PENDING_PAYLOAD_BYTES_PER_SESSION = 256 * 1024 * 1024
    MAX_CONTROL_COMMANDS = CONTROL_PARTICIPANTS
    MAX_CONTROL_PER_USER = CONTROL_PER_PRINCIPAL
    MAX_CONTROL_PER_SESSION = CONTROL_PER_INSTANCE
    MAX_CONTROL_PAYLOAD_BYTES = CONTROL_BYTES
    MAX_CONTROL_PAYLOAD_BYTES_PER_USER = CONTROL_BYTES_PER_PRINCIPAL
    MAX_CONTROL_PAYLOAD_BYTES_PER_SESSION = CONTROL_BYTES_PER_INSTANCE
    MAX_CONTROL_RESULT_BYTES = CONTROL_RESULT_BYTES
    MAX_COMMAND_PAYLOAD_BYTES = 32 * 1024 * 1024
    MAX_COMMAND_PAYLOAD_NODES = 1_000_000
    MAX_COMMAND_RETAINED_BYTES = 256 * 1024 * 1024
    MAX_COMMAND_PAYLOAD_DEPTH = 64
    MAX_RAW_MESSAGE_BYTES = MAX_RESPONSE_BYTES
    MAX_RESULT_BYTES = MAX_RESPONSE_BYTES
    MAX_RESULT_DEPTH = MAX_RESPONSE_DEPTH
    MAX_RESULT_NODES = MAX_RESPONSE_NODES
    MAX_RESULT_RETAINED_BYTES = MAX_RESPONSE_RETAINED_BYTES
    MAX_RETAINED_RESULT_BYTES_PER_SESSION = 1024 * 1024 * 1024
    MAX_RETAINED_RESULT_BYTES_PER_USER = 1536 * 1024 * 1024
    MAX_RETAINED_RESULT_BYTES = 2048 * 1024 * 1024
    REGISTRATION_TIMEOUT = 10.0
    _admitted: ClassVar[dict[int, tuple[WebSocket, str | None]]] = {}
    _shutdown_requested: ClassVar[bool] = False
    _catalog_notifications: ClassVar[ToolListNotifier] = ToolListNotifier()
    # Independent of routing/pending maps: disconnect must not release a result
    # still owned by the command coroutine during cancellation-sensitive cleanup.
    _retained_results: ClassVar[ChargeLedger] = ChargeLedger()
    CANCELLATION_CAPABILITY = "command_cancel_v1"
    CAPABILITIES = frozenset(
        {
            "editor_state_v1",
            LARGE_RESULT_CAPABILITY,
            COMPRESSION_CAPABILITY,
            CANCELLATION_CAPABILITY,
            TOOL_SETTINGS_CAPABILITY,
            HEARTBEAT_CAPABILITY,
            PROGRESS_CAPABILITY,
            phase_diagnostics.CAPABILITY,
            ARBITRATION_CAPABILITY,
            RESUME_CAPABILITY,
            CLOCK_CAPABILITY,
            ORIGIN_CAPABILITY,
        }
    )
    _editor_states: ClassVar[EditorStateStore] = EditorStateStore()
    # No completed-result TTL: only callers overlapping an actual RPC share it.
    _readiness_reads: ClassVar[SharedToolReads[dict[str, Any]]] = SharedToolReads()
    _ordinary_state_reads: ClassVar[SharedToolReads[dict[str, Any]]] = SharedToolReads()
    _ordinary_state_flights: ClassVar[weakref.WeakKeyDictionary[asyncio.Task, _CommandBudget]] = (
        weakref.WeakKeyDictionary()
    )
    _NON_MUTATING_COMMANDS = frozenset(
        {
            "ping",
            "get_editor_state",
            "get_test_job",
            "get_compile_job",
            "get_tool_states",
            "get_selection",
            "get_active_tool",
            "get_tags",
            "get_layers",
            "get_prefab_stage",
        }
    )
    _large_results: ClassVar[LargeResultAssembler | None] = None
    _raw_results: ClassVar[ChargeLedger] = ChargeLedger()
    # Detached generations still retain graphs until their CPU workers settle.
    _outbound_payloads: ClassVar[dict[str, dict[str, Any]]] = {}

    @classmethod
    def _supports(cls, websocket: WebSocket, capability: str) -> bool:
        features = getattr(websocket.state, "plugin_features", ())
        return isinstance(features, (set, frozenset)) and capability in features

    @classmethod
    def _transfer_pending(cls, generation: str, command_id: str) -> bool:
        entry = cls._pending.get(command_id)
        if entry is None or entry["future"].done() or entry.get("result_work") is not None:
            return False
        websocket = cls._connections.get(entry["session_id"])
        return (
            websocket is not None
            and getattr(websocket.state, "plugin_generation", None) == generation
        )

    @classmethod
    def _has_result_capacity(cls, entry: Mapping[str, Any], charge: int) -> bool:
        return charge <= cls._available_result_capacity(entry)

    @classmethod
    def _available_result_capacity(cls, entry: Mapping[str, Any]) -> int:
        user_id, session_id = entry.get("user_id"), entry["session_id"]
        total = cls._retained_results.total_bytes + cls._raw_results.total_bytes
        user_total = cls._retained_results.user_bytes(user_id) + cls._raw_results.user_bytes(
            user_id
        )
        session_total = cls._retained_results.session_bytes(
            session_id
        ) + cls._raw_results.session_bytes(session_id)
        available = min(
            cls.MAX_RETAINED_RESULT_BYTES - total,
            cls.MAX_RETAINED_RESULT_BYTES_PER_USER - user_total,
            cls.MAX_RETAINED_RESULT_BYTES_PER_SESSION - session_total,
        )
        return (
            min(available, cls.MAX_CONTROL_RESULT_BYTES)
            if entry.get("control_reserve") is True
            else available
        )

    @classmethod
    def _reserve_transfer(cls, generation: str, command_id: str, size: int) -> bool:
        return cls._reserve_compressed_transfer(generation, command_id, size, 0)

    @classmethod
    def _reserve_compressed_transfer(
        cls,
        generation: str,
        command_id: str,
        size: int,
        working_bytes: int,
        *,
        ledger: ChargeLedger | None = None,
    ) -> bool:
        ledger = cls._raw_results if ledger is None else ledger
        if ledger is not cls._raw_results:
            return False
        entry = cls._pending.get(command_id)
        # The bytearray and its decoded Unicode text coexist during validation.
        # Inflation reserves its bounded native/output working set before allocation.
        charge = 5 * size + 4096 + working_bytes
        if entry is None or not cls._has_result_capacity(entry, charge):
            return False
        ledger[generation, command_id] = {
            "bytes": charge,
            "user_id": entry.get("user_id"),
            "session_id": entry["session_id"],
        }
        return True

    @classmethod
    def _release_transfer(cls, generation: str, command_id: str) -> None:
        cls._raw_results.pop((generation, command_id), None)

    @classmethod
    def _detach_socket_progress(cls, websocket: WebSocket) -> None:
        """Fence only this socket's captured producers without yielding."""
        for entry in cls._pending.values():
            progress = entry.get("progress_owner")
            if entry.get("result_socket") is websocket and progress is not None:
                progress.detach(entry["progress_source"])

    @classmethod
    def _discard_socket_state(cls, websocket: WebSocket) -> None:
        # Fence progress before waking failed attempts: an old guard can resume
        # before the command owner has had a turn to detach its binding.
        cls._detach_socket_progress(websocket)
        session_id = getattr(websocket.state, "plugin_session_id", None)
        if isinstance(session_id, str):
            revision = cls._editor_states.change_token(session_id)
            cls._editor_states.remove_session(session_id)
            cls._publish_editor_state(websocket, (revision or 0) + 1)
            websocket.state.plugin_editor_state_publication = None
        generation = getattr(websocket.state, "plugin_generation", None)
        if cls._large_results is not None and isinstance(generation, str):
            cls._large_results.discard_owner(generation)

    @classmethod
    def _expire_large_results(cls) -> None:
        if cls._large_results is None:
            return
        for generation, command_id in cls._large_results.expire():
            if cls._transfer_pending(generation, command_id):
                _reject_result(cls._pending[command_id], "result_transfer_timeout")

    @staticmethod
    def _socket_lease(websocket: WebSocket) -> CredentialLease | None:
        if not config.http_remote_hosted:
            return None
        lease = getattr(websocket.state, AUTHENTICATED_LEASE_STATE, None)
        if (
            not isinstance(lease, CredentialLease)
            or getattr(websocket.state, "plugin_auth_retired", False)
            or lease.user_id != getattr(websocket.state, "user_id", None)
        ):
            raise CredentialLeaseError()
        return lease

    @classmethod
    @asynccontextmanager
    async def _authorized_socket_lock(cls, websocket, lock, requester=None):
        """Renew outside the Hub lock; check both exact generations without yielding inside."""
        plugin = cls._socket_lease(websocket)
        leases = tuple(lease for lease in (requester, plugin) if lease is not None)
        while True:
            for lease in leases:
                await lease.check()
            async with lock:
                try:
                    for lease in leases:
                        lease.check_now()
                except CredentialLeaseError:
                    if any(lease.retired for lease in leases):
                        raise
                    continue
                yield
                return

    @classmethod
    def _fence_plugin_owners(cls) -> None:
        """Retire old socket ownership before reconfiguration/cleanup can suspend."""
        sockets = {id(ws): ws for ws in cls._connections.values()}
        sockets.update({key: value[0] for key, value in cls._admitted.items()})
        for websocket in sockets.values():
            websocket.state.plugin_auth_retired = True
            scope = getattr(websocket.state, "plugin_auth_scope", None)
            if scope is not None:
                scope.cancel()

    async def dispatch(self) -> None:
        """Own admission through connect failures, registration and disconnect."""
        websocket = None

        async def guarded_send(message):
            lease = (
                getattr(websocket.state, AUTHENTICATED_LEASE_STATE, None)
                if websocket is not None
                else None
            )
            if isinstance(lease, CredentialLease):
                await lease.check()
                lease.check_now()
            writer = socket_write_guard.get()
            bound = writer.bind_frame(websocket, message) if writer is not None else None
            token = socket_write_guard.set(bound)
            try:
                if bound is not None and not isinstance(
                    websocket.scope.get("state", {}).get(SOCKET_SEND_BOUNDARY_STATE),
                    SocketSendBoundary,
                ):
                    # Standalone sockets have no outer renewing auth sender.
                    if not await bound.authorize():
                        return
                    bound.dispatch()
                # Wrapped sockets defer final admission to the outermost auth
                # sender, after every credential-renewal checkpoint in the chain.
                await self.send(message)
            finally:
                socket_write_guard.reset(token)
            if isinstance(lease, CredentialLease):
                await lease.check()

        websocket = WebSocket(self.scope, receive=self.receive, send=guarded_send)
        websocket.state.plugin_guarded_send = True
        close_code = 1000
        # Owner exit follows every close path and the actual captured disconnect cleanup.
        async with AsyncExitStack() as lifetime:
            self._credential_lifetime = lifetime
            lifetime.callback(setattr, self, "_credential_lifetime", None)
            # Retirement cancels this dispatch without cancelling the ASGI host's task.
            websocket.state.plugin_auth_scope = lifetime.enter_context(anyio.CancelScope())
            try:
                # Include welcome write in the registration deadline.
                deadline = asyncio.get_running_loop().time() + self.REGISTRATION_TIMEOUT
                # Connect and cleanup must belong to the same actual owner task and
                # Context. A wait_for child cannot transfer its ContextVar token here.
                async with asyncio.timeout_at(deadline):
                    await self.on_connect(websocket)
                if websocket.application_state != WebSocketState.CONNECTED:
                    return
                lease = type(self)._socket_lease(websocket)
                while websocket.application_state == WebSocketState.CONNECTED:
                    registered = getattr(websocket.state, "plugin_registered", False)
                    message = data = None
                    frame = _IngressScope(background_results=True)
                    frame_token = _ingress_scope.set(frame)
                    try:
                        if registered:
                            if lease is not None:
                                await lease.check()
                            message = await websocket.receive()
                            if lease is not None:
                                await lease.check()
                        else:
                            remaining = max(0.0, deadline - asyncio.get_running_loop().time())
                            if lease is not None:
                                await lease.check()
                            message = await asyncio.wait_for(websocket.receive(), remaining)
                            if lease is not None:
                                await lease.check()
                        if message["type"] == "websocket.disconnect":
                            close_code = int(message.get("code") or 1000)
                            break
                        if message["type"] == "websocket.receive":
                            data = await self.decode(websocket, message)
                            if (
                                not frame.discarded
                                and websocket.application_state == WebSocketState.CONNECTED
                            ):
                                if registered:
                                    await self.on_receive(websocket, data)
                                else:
                                    remaining = max(
                                        0.0, deadline - asyncio.get_running_loop().time()
                                    )
                                    await asyncio.wait_for(
                                        self.on_receive(websocket, data), remaining
                                    )
                    finally:
                        # Delivery owns accepted results; idle dispatch must not
                        # retain an uncharged raw frame or its decoded graph.
                        message = data = None
                        if frame.work is not None:
                            frame.work.release()
                        _ingress_scope.reset(frame_token)
            except CredentialLeaseError as error:
                close_code = 1013 if error.overloaded else 4403
                if websocket.application_state in (
                    WebSocketState.CONNECTING,
                    WebSocketState.CONNECTED,
                ):
                    with anyio.move_on_after(self.CLOSE_TIMEOUT, shield=True):
                        if (
                            error.overloaded
                            and websocket.application_state == WebSocketState.CONNECTING
                        ):
                            await RemoteControlAuthMiddleware.reject_socket_capacity(
                                self.scope, self.send
                            )
                        else:
                            await self.send({"type": "websocket.close", "code": close_code})
            except asyncio.CancelledError:
                lease = getattr(websocket.state, AUTHENTICATED_LEASE_STATE, None)
                if not (isinstance(lease, CredentialLease) and lease.retired) and not getattr(
                    websocket.state, "plugin_auth_retired", False
                ):
                    raise
                close_code = 4403
                if websocket.application_state == WebSocketState.CONNECTED:
                    with anyio.move_on_after(self.CLOSE_TIMEOUT, shield=True):
                        await self.send({"type": "websocket.close", "code": close_code})
            except asyncio.TimeoutError:
                close_code = 4408
                try:
                    await asyncio.wait_for(
                        websocket.close(code=close_code, reason="Plugin registration timeout"),
                        self.CLOSE_TIMEOUT,
                    )
                except (asyncio.TimeoutError, RuntimeError):
                    pass
            finally:
                # Level cancellation may interrupt every await: release admission
                # synchronously, then drain independently owned routing cleanup.
                type(self)._admitted.pop(id(websocket), None)
                with anyio.CancelScope(shield=True):
                    await self.on_disconnect(websocket, close_code)

    async def decode(self, websocket: WebSocket, message: dict[str, Any]) -> Any:
        raw = message.get("text")
        if raw is None:
            raw = message.get("bytes")
        if not isinstance(raw, (str, bytes)):
            await websocket.close(code=1003, reason="Malformed plugin message")
            return None
        if isinstance(raw, bytes) and raw.startswith(MAGIC):
            if not self._supports(websocket, LARGE_RESULT_CAPABILITY):
                await websocket.close(code=4400, reason="Large results were not negotiated")
                return None
            if len(raw) > MAX_FRAME_BYTES:
                await websocket.close(
                    code=1009, reason="Large result frame exceeds supported limits"
                )
                return None
            return raw
        if len(raw) > self.MAX_RAW_MESSAGE_BYTES:
            await websocket.close(code=1009, reason="Plugin message exceeds supported limits")
            return None
        try:
            if len(raw) >= 64 * 1024 or type(raw) not in (str, bytes):
                return await self._decode_ingress(websocket, raw)
            return type(self)._decode_json_message(raw, self.MAX_RESULT_NODES)
        except _PluginMessageLimitError:
            await websocket.close(code=1009, reason="Plugin message exceeds supported limits")
            return None
        except (ValueError, RecursionError):
            await websocket.close(code=1003, reason="Malformed plugin message")
            return None

    @classmethod
    def _decode_json_message(cls, raw: str | bytes, max_nodes: int) -> Any:
        text = bounded_json_text(
            raw,
            max_bytes=cls.MAX_RAW_MESSAGE_BYTES,
            max_depth=cls.MAX_RESULT_DEPTH,
            max_nodes=max_nodes,
        )
        if text is None:
            raise _PluginMessageLimitError()
        # Subclass decode hooks remain inside the bounded-text path.
        return (
            decode_json(raw, fallback_text=text) if type(raw) in (str, bytes) else json.loads(text)
        )

    @classmethod
    def _claim_ingress_work(cls, websocket: WebSocket, raw: str | bytes) -> _IngressWork | None:
        """Reserve raw/text and decoded storage before a frame can queue for CPU work."""
        lock = cls._lock
        standalone = lock is None and _ingress_scope.get() is None
        if lock is None and not standalone:
            return None
        admission = cls._admitted.get(id(websocket))
        session_id = next(
            (sid for sid, peer in cls._connections.items() if peer is websocket), None
        )
        if (
            not standalone
            and session_id is None
            and (admission is None or admission[0] is not websocket)
        ):
            return None
        credential = cls._socket_lease(websocket)
        user_id = credential.user_id if credential is not None else None
        identity = {"user_id": user_id, "session_id": session_id or "ingress:" + str(id(websocket))}
        # Exact builtin descriptors avoid extension __sizeof__ hooks. Text
        # admission may encode UTF-8; bytes may coexist with four-byte Unicode.
        raw_size = str.__sizeof__(raw) if isinstance(raw, str) else bytes.__sizeof__(raw)
        raw_charge = raw_size + 4 * len(raw) + 4096
        graph_charge = min(
            cls.MAX_RESULT_RETAINED_BYTES, cls._available_result_capacity(identity) - raw_charge
        )
        if graph_charge < 512:
            return None
        raw_owner, graph_owner = ResponseOwner(), ResponseOwner()
        ledger = cls._retained_results
        try:
            for owner, charge in ((raw_owner, raw_charge), (graph_owner, graph_charge)):
                key = "ingress:" + str(uuid.uuid4())
                owner.entries.append((ledger, key))
                ledger[key] = {**identity, "bytes": charge}
            # The command id is untrusted until decoding finishes. Pin the bounded
            # controls belonging to this socket while its raw frame is in use.
            for entry in cls._pending.values():
                if entry["session_id"] == session_id and entry.get("control_owner") is not None:
                    raw_owner.on_release.append(entry["control_owner"].retain())
            return _IngressWork(
                websocket,
                session_id,
                admission,
                getattr(websocket.state, "plugin_generation", None),
                lock,
                credential,
                raw_owner,
                graph_owner,
                graph_charge,
                {
                    command_id: _PendingResult.capture(entry)
                    for command_id, entry in cls._pending.items()
                    if entry["session_id"] == session_id
                },
            )
        except MemoryError:
            raw_owner.release()
            graph_owner.release()
            raise

    @classmethod
    def _ingress_work_current(cls, work: _IngressWork) -> bool:
        websocket = work.websocket
        return (
            cls._lock is work.lock
            and getattr(websocket.state, "plugin_generation", None) == work.generation
            and cls._socket_lease(websocket) is work.credential
            and (
                cls._connections.get(work.session_id) is websocket
                if work.session_id is not None
                else cls._admitted.get(id(websocket)) is work.admission
            )
        )

    async def _decode_ingress(self, websocket: WebSocket, raw: str | bytes) -> Any:
        cls = type(self)
        lock = cls._lock
        scope = _ingress_scope.get()
        generation = getattr(websocket.state, "plugin_generation", None)
        # Standalone decode remains usable before configuration. It shares the
        # bounded retention ledger and worker pool, without acquiring dispatch
        # authority; configuration/admission changes still fence its result.
        async with (
            cls._authorized_socket_lock(websocket, lock) if lock is not None else nullcontext()
        ):
            if (
                cls._lock is not lock
                or getattr(websocket.state, "plugin_generation", None) != generation
            ):
                if scope is not None:
                    scope.discarded = True
                return None
            work = cls._claim_ingress_work(websocket, raw)
            if work is not None and scope is not None:
                scope.work = work
        if work is None:
            await websocket.close(code=1013, reason="Plugin message capacity reached")
            return None
        try:
            decoded = await response_work(
                lambda: cls._decode_json_message(
                    raw, min(cls.MAX_RESULT_NODES, work.max_retained_bytes // 512)
                ),
                large=True,
            )
            async with (
                cls._authorized_socket_lock(websocket, lock) if lock is not None else nullcontext()
            ):
                if not cls._ingress_work_current(work):
                    if scope is not None:
                        scope.discarded = True
                    return None
            return decoded
        finally:
            # Dispatch owns the graph across on_receive and raw-frame cleanup.
            # Standalone callers own their returned value, while this call still
            # retains its worker reservation until actual executor completion.
            if scope is None:
                work.release()

    @classmethod
    def _command_payload_size(cls, command_type: str, params: dict[str, Any]) -> int | None:
        """Bound wire bytes separately from the copies retained by an admitted command."""
        return response_size(
            {"type": command_type, "params": params},
            max_bytes=cls.MAX_COMMAND_PAYLOAD_BYTES,
            max_nodes=cls.MAX_COMMAND_PAYLOAD_NODES,
            max_depth=cls.MAX_COMMAND_PAYLOAD_DEPTH,
            max_retained=cls.MAX_COMMAND_RETAINED_BYTES,
        )

    @staticmethod
    def _command_capacity_response() -> VerifiedQueueRefusal:
        return VerifiedQueueRefusal(
            MCPResponse(
                success=False,
                error="Unity command capacity reached; please retry",
                hint="retry",
                data={"reason": "command_capacity", "retry_after_ms": 250},
            ).model_dump()
        )

    @classmethod
    def _pending_usage(cls, session_id, user_id, *, reserve=None):
        count = user_count = session_count = total_bytes = user_bytes = session_bytes = 0
        records = (
            cls._control_reservations.values()
            if reserve is True
            else (cls._outbound_payloads | dict(cls._active_sends.values()) | cls._pending).values()
        )
        for entry in records:
            if reserve is not None and (entry.get("control_reserve") is True) != reserve:
                continue
            count += 1
            size = entry.get("payload_bytes", 0)
            total_bytes += size
            if entry.get("user_id") == user_id:
                user_count += 1
                user_bytes += size
            if entry.get("session_id") == session_id:
                session_count += 1
                session_bytes += size
        return count, user_count, session_count, total_bytes, user_bytes, session_bytes

    @classmethod
    def _pending_reservation(cls, session_id, user_id, payload_bytes=1, *, control=False):
        """Choose ordinary capacity first; only reviewed controls may use overflow."""
        for reserve in (False, True) if control else (False,):
            usage = cls._pending_usage(session_id, user_id, reserve=reserve)
            limits = (
                (
                    cls.MAX_CONTROL_COMMANDS,
                    cls.MAX_CONTROL_PER_USER,
                    cls.MAX_CONTROL_PER_SESSION,
                    cls.MAX_CONTROL_PAYLOAD_BYTES,
                    cls.MAX_CONTROL_PAYLOAD_BYTES_PER_USER,
                    cls.MAX_CONTROL_PAYLOAD_BYTES_PER_SESSION,
                )
                if reserve
                else (
                    cls.MAX_PENDING_COMMANDS,
                    cls.MAX_PENDING_PER_USER,
                    cls.MAX_PENDING_PER_SESSION,
                    cls.MAX_PENDING_PAYLOAD_BYTES,
                    cls.MAX_PENDING_PAYLOAD_BYTES_PER_USER,
                    cls.MAX_PENDING_PAYLOAD_BYTES_PER_SESSION,
                )
            )
            increments = (1, 1, 1, payload_bytes, payload_bytes, payload_bytes)
            if all(
                value + extra <= limit for value, extra, limit in zip(usage, increments, limits)
            ):
                return reserve
        return None

    @classmethod
    def _pending_capacity_error(cls, session_id, user_id, payload_bytes=1, *, control=False):
        if cls._pending_reservation(session_id, user_id, payload_bytes, control=control) is None:
            return cls._command_capacity_response()
        return None

    @classmethod
    def configure(
        cls,
        registry: PluginRegistry,
        loop: asyncio.AbstractEventLoop | None = None,
        mcp: FastMCP | None = None,
    ) -> None:
        if cls._shutdown_reservation is not None:
            raise RuntimeError("PluginHub server resources are still shutting down")
        cls._fence_plugin_owners()
        cls._catalog_notifications.reset()
        if cls._large_results is not None:
            cls._large_results.discard_all()
        # A closing generation can still be draining this notifier. New deliveries
        # need a distinct owner so its eventual close cannot cancel them.
        cls._catalog_notifications = ToolListNotifier()
        previous_registry = cls._registry
        cls._registry = registry
        if previous_registry is not None and previous_registry is not registry:
            previous_registry.notify_changed()
        cls._mcp = mcp
        cls._loop = loop or asyncio.get_running_loop()
        # Ensure coordination primitives are bound to the configured loop
        cls._lock = asyncio.Lock()
        cls._shutdown_requested = False
        cls._editor_states = EditorStateStore()
        cls._readiness_reads = SharedToolReads()
        cls._ordinary_state_reads = SharedToolReads()
        cls._raw_results = ChargeLedger()
        raw_ledger = cls._raw_results

        def reserve(generation: str, command_id: str, size: int) -> bool:
            return cls._reserve_compressed_transfer(
                generation, command_id, size, 0, ledger=raw_ledger
            )

        def reserve_compressed(
            generation: str, command_id: str, size: int, working_bytes: int
        ) -> bool:
            return cls._reserve_compressed_transfer(
                generation, command_id, size, working_bytes, ledger=raw_ledger
            )

        def release(generation: str, command_id: str) -> None:
            raw_ledger.pop((generation, command_id), None)

        cls._large_results = LargeResultAssembler(
            cls._transfer_pending, reserve, release, reserve_compressed=reserve_compressed
        )
        # Start tracking MCP client sessions for tool-change notifications
        if mcp is not None:
            _install_session_tracking(mcp)

    @classmethod
    def is_configured(cls) -> bool:
        return cls._registry is not None and cls._lock is not None

    @classmethod
    async def _close_websocket(cls, websocket: WebSocket) -> None:

        try:
            # Closure is owned cleanup, including inside a cancelled ASGI scope.
            with anyio.CancelScope(shield=True):
                await asyncio.wait_for(websocket.close(code=1001), timeout=cls.CLOSE_TIMEOUT)
        except Exception:
            logger.debug("Failed to close plugin WebSocket", exc_info=True)

    @classmethod
    def begin_shutdown(cls) -> Callable[[], Coroutine[Any, Any, None]]:
        """Reserve this generation while preceding server owners drain.

        Reconfiguration must wait until its pool and other catalog publishers
        finish. Direct shutdown can retire it earlier; the captured identity
        then prevents this callback from shutting down any later replacement.
        """
        registry, lock = cls._registry, cls._lock
        reservation = object()
        cls._shutdown_reservation = reservation

        async def close() -> None:
            if cls._shutdown_reservation is reservation:
                cls._shutdown_reservation = None
            if cls._registry is registry and cls._lock is lock:
                await cls.shutdown()

        return close

    @classmethod
    async def shutdown(cls) -> None:
        """Detach this generation before suspension; a later configure may proceed.

        Reconfiguration and shutdown run on the hub's event loop. A replacement
        lifespan supplies a fresh registry. Cleanup only touches captured resources,
        even while waiting for an old hub lock.
        Result charges remain process-wide until their actual workers release them.
        """
        cls._shutdown_reservation = None
        cls._fence_plugin_owners()
        lock = cls._lock
        registry = cls._registry
        notifications = cls._catalog_notifications
        sockets = {id(ws): ws for ws in cls._connections.values()}
        sockets.update({key: entry[0] for key, entry in cls._admitted.items()})
        connections = list(sockets.values())
        ping_tasks = list(cls._ping_tasks.values())
        pending = list(cls._pending.values())
        eviction_tasks = list(cls._eviction_tasks.values())
        result_tasks = [*cls._result_tasks, *cls._active_sends]
        for websocket in connections:
            cls._discard_socket_state(websocket)
        cls._editor_states = EditorStateStore()
        cls._large_results = None
        cls._raw_results = ChargeLedger()
        cls._connections = {}
        cls._ping_tasks = {}
        cls._last_pong = {}
        cls._pending = {}
        cls._admitted = {}
        cls._eviction_tasks = {}
        cls._readiness_reads = SharedToolReads()
        cls._ordinary_state_reads = SharedToolReads()
        cls._ordinary_state_flights = weakref.WeakKeyDictionary()
        cls._registry = None
        cls._mcp = None
        cls._loop = None
        cls._lock = None
        cls._shutdown_requested = True
        if registry is not None:
            registry.notify_changed()

        for entry in pending:
            future = entry.get("future")
            if future is not None and not future.done():
                future.set_exception(PluginDisconnectedError("Unity plugin server shut down"))
        for task in ping_tasks:
            task.cancel()
        await notifications.close()
        # An operation may already hold the old lock. Let its fenced continuation
        # finish before disposing that registry; never acquire the replacement lock.
        if lock is not None:
            async with lock:
                pass
        await asyncio.gather(*ping_tasks, return_exceptions=True)
        if registry is not None:
            await registry.clear()
        await asyncio.gather(*(cls._close_websocket(ws) for ws in connections))
        await asyncio.gather(*eviction_tasks, return_exceptions=True)
        # Socket retirement cannot cancel an accepted journal write. Shield the
        # captured generation through actual completion, including repeated cancel.
        with anyio.CancelScope(shield=True):
            for task in result_tasks:
                while not task.done():
                    try:
                        await asyncio.shield(task)
                    except asyncio.CancelledError:
                        continue
                    except Exception:
                        break

    @classmethod
    async def request_idle_shutdown(
        cls, request_exit: Callable[[], bool]
    ) -> Literal["shutdown_requested", "sessions_active", "runner_unavailable"]:
        """Reserve shutdown against all admitted sockets under the admission lock."""
        lock, registry = cls._lock, cls._registry
        if lock is None or registry is None:
            return "runner_unavailable"
        async with lock:
            if cls._lock is not lock or cls._registry is not registry:
                return "runner_unavailable"
            if cls._shutdown_requested:
                return "shutdown_requested"
            if cls._admitted or cls._connections or await registry.list_sessions():
                return "sessions_active"
            cls._shutdown_requested = True
            try:
                if request_exit():
                    return "shutdown_requested"
            except Exception:
                logger.warning("Owned HTTP runner rejected graceful shutdown", exc_info=False)
            cls._shutdown_requested = False
            return "runner_unavailable"

    @staticmethod
    async def _deny_socket_capacity(websocket: WebSocket) -> bool:
        scope = getattr(websocket, "scope", None)
        if not isinstance(scope, dict) or "websocket.http.response" not in scope.get(
            "extensions", {}
        ):
            return False
        await RemoteControlAuthMiddleware.reject_socket_capacity(scope, websocket.send)
        return True

    async def on_connect(self, websocket: WebSocket) -> None:
        cls = type(self)
        lock = cls._lock
        registry = cls._registry
        if lock is None or registry is None:
            await websocket.close(code=1013, reason="Plugin server unavailable")
            return
        async with lock:
            # Include sockets admitted before registration and compatibility
            # connections inserted directly by an embedding application.
            sockets = set(cls._admitted) | {id(ws) for ws in cls._connections.values()}
            unavailable = (
                cls._shutdown_requested or cls._registry is not registry or cls._lock is not lock
            )
            accepted = not unavailable and len(sockets) < registry.MAX_SESSIONS
            if accepted:
                cls._admitted[id(websocket)] = (websocket, None)
        if not accepted:
            if not unavailable and await self._deny_socket_capacity(websocket):
                return
            await websocket.close(
                code=1013 if unavailable else 4429,
                reason="Plugin server closing"
                if unavailable
                else "Plugin connection limit reached",
            )
            return
        try:
            await self._connect_authenticated(websocket)
        except BaseException:
            # Connect sits outside Starlette's normal disconnect finally.
            cls._admitted.pop(id(websocket), None)
            raise
        if websocket.application_state != WebSocketState.CONNECTED:
            cls._admitted.pop(id(websocket), None)

    async def _connect_authenticated(self, websocket: WebSocket) -> None:
        # Validate API key in remote-hosted mode (fail closed)
        if config.http_remote_hosted:
            if not ApiKeyService.is_initialized():
                logger.debug("WebSocket connection rejected: auth service not initialized")
                await websocket.close(code=1013, reason="Try again later")
                return

            lease = getattr(websocket.state, AUTHENTICATED_LEASE_STATE, None)
            if not isinstance(lease, CredentialLease):
                keys = websocket.headers.getlist(API_KEY_HEADER)
                if len(keys) != 1 or not keys[0]:
                    await websocket.close(code=4401, reason="API key required")
                    return
                service = ApiKeyService.get_instance()
                source_id = websocket.client.host if websocket.client is not None else "unknown"
                result = await service.validate(keys[0], source_id=source_id)
                del keys
                if not result.valid or result.lease is None:
                    if (
                        result.overloaded or not result.cacheable
                    ) and await self._deny_socket_capacity(websocket):
                        return
                    await websocket.close(
                        code=1013 if result.overloaded or not result.cacheable else 4403,
                        reason="Try again later"
                        if result.overloaded or not result.cacheable
                        else "Invalid API key",
                    )
                    return
                lease = result.lease
            setattr(websocket.state, AUTHENTICATED_LEASE_STATE, lease)
            websocket.state.user_id = lease.user_id
            lifetime = getattr(self, "_credential_lifetime", None)
            if lifetime is not None:
                # Acquire at the authenticated boundary, before any suspended check
                # or welcome I/O. Dispatch releases only after captured cleanup exits.
                await lifetime.enter_async_context(lease.owner_lifetime(connection=True))
            await lease.check()

        cls = type(self)
        user_id = getattr(websocket.state, "user_id", None)
        lock = cls._lock
        registry = cls._registry
        if lock is None or registry is None:
            await websocket.close(code=1013, reason="Plugin server unavailable")
            return
        async with lock:
            # The immutable principal of this live credential owns
            # per-user capacity. Local sockets share the local principal.
            user_count = sum(
                owner == user_id for ws, owner in cls._admitted.values() if ws is not websocket
            )
            accepted = user_count < registry.MAX_SESSIONS_PER_USER
            if accepted:
                cls._admitted[id(websocket)] = (websocket, user_id)
        if not accepted:
            if await self._deny_socket_capacity(websocket):
                return
            await websocket.close(code=4429, reason="Plugin user connection limit reached")
            return
        lease = cls._socket_lease(websocket)
        async with lease.own(connection=True) if lease is not None else nullcontext():
            websocket.state.plugin_before_accept = time.monotonic()
            await websocket.accept()
            msg = WelcomeMessage(
                serverTimeout=self.SERVER_TIMEOUT,
                keepAliveInterval=self.KEEP_ALIVE_INTERVAL,
                capabilities=sorted(self.CAPABILITIES),
            )
            await websocket.send_json(msg.model_dump())

    async def on_receive(self, websocket: WebSocket, data: Any) -> None:
        # A small frame can suspend in credential renewal before the result lock.
        # Capture the pending identity without retaining a displaced result graph.
        candidate = None
        if isinstance(data, dict) and data.get("type") == "command_result":
            command_id = data.get("id")
            if type(command_id) is str and 0 < len(command_id) <= 36:
                entry = type(self)._pending.get(command_id)
                if entry is not None:
                    candidate = _PendingResult.capture(entry)
                del entry
        lease = type(self)._socket_lease(websocket)
        if lease is not None:
            await lease.check()
        scope = _ingress_scope.get()
        work = scope.work if scope is not None else None
        if work is not None and work.websocket is websocket:
            async with type(self)._authorized_socket_lock(websocket, work.lock):
                if not type(self)._ingress_work_current(work):
                    return
        if isinstance(data, bytes):
            await self._handle_large_result(websocket, data)
            return
        if not isinstance(data, dict):
            logger.warning("Received non-object payload from plugin")
            await websocket.close(code=4400, reason="Plugin registration required")
            return

        message_type = data.get("type")
        if not getattr(websocket.state, "plugin_registered", False) and message_type != "register":
            await websocket.close(code=4400, reason="Plugin registration must be first message")
            return
        try:
            if message_type == "register":
                await self._handle_register(websocket, RegisterMessage(**data))
            elif message_type == "register_tools":
                await self._handle_register_tools_frame(websocket, data)
            elif message_type == "pong":
                await self._handle_pong(websocket, PongMessage(**data))
            elif message_type == "ping":
                await self._handle_heartbeat_ping(websocket, PingMessage(**data))
            elif message_type == "command_progress":
                await self._handle_command_progress(websocket, data)
            elif message_type == "command_result":
                if candidate is None:
                    return
                try:
                    result = CommandResultMessage(**data)
                except ValidationError:
                    result = None
                if result is None:
                    await self._reject_invalid_result(websocket, data["id"], candidate)
                else:
                    await self._handle_command_result(websocket, result, _candidate=candidate)
            elif message_type == "result_start":
                await self._handle_large_result(websocket, data)
            elif message_type == "editor_state":
                await self._handle_editor_state(websocket, data)
            else:
                logger.debug("Ignoring unrecognized plugin message")
        except EditorSelectorConflict:
            await websocket.close(
                code=4409,
                reason="Project selector already in use. Disconnect its Editor or open the second project at a different path.",
            )
        except Exception as e:
            logger.error("Error handling plugin message (%s)", type(e).__name__)
            if not getattr(websocket.state, "plugin_registered", False):
                await websocket.close(code=4400, reason="Invalid plugin registration")

    async def on_disconnect(self, websocket: WebSocket, close_code: int) -> None:
        cls = type(self)
        admitted = cls._admitted.pop(id(websocket), None)
        lock = cls._lock
        registry = cls._registry
        if lock is None:
            return
        # Transferring cleanup to another task yields even when the Hub lock is
        # free. Revoke queued progress before that scheduling boundary; its guard
        # can otherwise still authorize against routing awaiting owned cleanup.
        cls._detach_socket_progress(websocket)

        async def disconnect() -> None:
            catalog_changes = []
            async with lock:
                if (
                    cls._lock is not lock
                    or cls._registry is not registry
                    or (
                        admitted is None
                        and all(ws is not websocket for ws in cls._connections.values())
                    )
                ):
                    return
                cls._discard_socket_state(websocket)
                session_ids = [sid for sid, ws in cls._connections.items() if ws is websocket]
                for session_id in session_ids:
                    cls._connections.pop(session_id, None)
                    # Stop the ping loop for this session
                    ping_task = cls._ping_tasks.pop(session_id, None)
                    if ping_task and not ping_task.done():
                        ping_task.cancel()
                    # Clean up last pong tracking
                    cls._last_pong.pop(session_id, None)
                    # Fail in-flight commands without waiting for COMMAND_TIMEOUT.
                    pending_ids = [
                        command_id
                        for command_id, entry in cls._pending.items()
                        if entry.get("session_id") == session_id
                    ]
                    if pending_ids:
                        logger.debug(
                            f"Cancelling {len(pending_ids)} pending commands for disconnected session"
                        )
                    for command_id in pending_ids:
                        entry = cls._pending.pop(command_id, None)
                        future = entry.get("future") if isinstance(entry, dict) else None
                        if future and not future.done():
                            future.set_exception(
                                PluginDisconnectedError(
                                    f"Unity plugin session {session_id} disconnected while awaiting command_result"
                                )
                            )
                    if registry is not None:
                        catalog_changes.append(await cls._unregister_catalog(registry, session_id))
                        if cls._lock is not lock or cls._registry is not registry:
                            return
                    logger.info(f"Plugin session {session_id} disconnected ({close_code})")

            for outcome, scope in catalog_changes:
                await cls._notify_committed_catalog(outcome, scope)

        # Only routing/registry work transfers task ownership. Dispatch still exits
        # its credential lifetime and resets ContextVar tokens in the original task.
        cleanup = asyncio.create_task(disconnect())
        cancellation: asyncio.CancelledError | None = None
        with anyio.CancelScope(shield=True):
            while not cleanup.done():
                try:
                    await asyncio.wait({cleanup})
                except asyncio.CancelledError as error:
                    if cancellation is None:
                        cancellation = error
            cleanup_error = None if cleanup.cancelled() else cleanup.exception()
        try:
            await anyio.lowlevel.checkpoint_if_cancelled()
        except asyncio.CancelledError as error:
            if cancellation is None:
                cancellation = error
        if cancellation is not None:
            raise cancellation from cleanup_error
        cleanup.result()

    # ------------------------------------------------------------------
    # Public API
    # ------------------------------------------------------------------
    @staticmethod
    def _session_details(session: PluginSession) -> SessionDetails:
        return SessionDetails(
            project=session.project_name,
            hash=session.project_hash,
            unity_version=session.unity_version,
            connected_at=session.registered_at.isoformat(),
        )

    @classmethod
    async def capture_local_project_context(
        cls,
        context: LocalProjectContext,
        target_hash: str | None,
        root_digest: str | None,
        *,
        inventory: SessionList | None = None,
    ) -> tuple[str, SessionDetails] | None:
        """Capture the guarded target and optional inventory from the same local registration state."""
        lock = cls._lock
        if lock is None:
            context.refuse("project_context_unavailable")
            return None
        async with lock:
            registry = cls._registry
            if registry is None or config.http_remote_hosted or cls._lock is not lock:
                context.refuse("project_context_unavailable")
                return None
            async with registry._lock:
                if cls._registry is not registry or config.http_remote_hosted:
                    context.refuse("project_context_unavailable")
                    return None
                if inventory is not None:
                    inventory.sessions = {
                        sid: cls._session_details(row) for sid, row in registry._sessions.items()
                    }
                if target_hash is None or not root_digest:
                    context.refuse("project_context_invalid")
                    return None
                session_id = registry._hash_to_session.get(target_hash)
                session = registry._sessions.get(session_id)
            websocket = cls._connections.get(session_id)
            if session is None or websocket is None:
                context.refuse("project_context_target_unavailable")
                return None
            actual_root = normalized_root(session.project_path)
            if actual_root is None:
                context.refuse("project_context_unavailable")
                return None
            if project_root_digest(actual_root) != root_digest:
                context.refuse("project_context_mismatch")
                return None
            generation = getattr(websocket.state, "plugin_generation", None)
            if not isinstance(generation, str) or not generation:
                context.refuse("project_context_unavailable")
                return None
            selection = ProjectSelection(
                registry,
                session_id,
                websocket,
                generation,
                actual_root,
                target_hash,
                session.user_id,
            )
            if not selection.matches(cls._registry, session_id, websocket, session):
                context.refuse("project_context_changed")
                return None
            context.selection = selection
            return session_id, cls._session_details(session)

    @classmethod
    def _diagnostic_owner_locked(cls, registry, websocket):
        """Caller holds Hub then registry locks; payload identity is never trusted."""
        sid = getattr(websocket.state, "plugin_session_id", None)
        session = registry._sessions.get(sid)
        if session is None:
            return None
        current = (
            registry._user_hash_to_session.get((session.user_id, session.project_hash))
            if session.user_id
            else registry._hash_to_session.get(session.project_hash)
        )
        if (
            cls._registry is not registry
            or cls._connections.get(sid) is not websocket
            or current != sid
            or getattr(websocket.state, "user_id", None) != session.user_id
            or not getattr(websocket.state, "plugin_registered", False)
            or websocket.client_state != WebSocketState.CONNECTED
            or websocket.application_state != WebSocketState.CONNECTED
        ):
            return None
        return session

    @classmethod
    async def _record_tool_diagnostic_failure(
        cls,
        websocket,
        reason,
        names=(),
        since_sequence=None,
        expected_revision=None,
        offending=None,
    ):
        from services.custom_tool_service import CustomToolService

        lock, registry, service = cls._lock, cls._registry, CustomToolService._instance
        if lock is None or registry is None or service is None or service._mcp is not cls._mcp:
            return
        async with lock:
            async with registry._lock:
                session = cls._diagnostic_owner_locked(registry, websocket)
                if session is None or (
                    expected_revision is not None and session.tools_revision != expected_revision
                ):
                    return
                if since_sequence is not None and service.diagnostic_attempt_is_newer(
                    "http",
                    session.project_hash,
                    session.user_id,
                    session.session_id,
                    since_sequence,
                ):
                    return
                service.record_diagnostic_attempt(
                    "http",
                    session.project_hash,
                    session.session_id,
                    session.user_id,
                    names=names,
                    offending=offending,
                    reason=reason,
                    retained=session.tools_known,
                    revision=session.tools_revision,
                )

    @classmethod
    async def get_tool_diagnostic_attempts(cls, instance, user_id=None, name=None):
        """Read only records belonging to the exact current authenticated socket."""
        from services.custom_tool_service import CustomToolService
        from services.tool_diagnostics import _named

        lock, registry, service = cls._lock, cls._registry, CustomToolService._instance
        if lock is None or registry is None or service is None or service._mcp is not cls._mcp:
            return []
        if config.http_remote_hosted and not user_id:
            return []
        try:
            sid = await cls._resolve_session_id(instance, user_id=user_id, retry_on_reload=False)
        except (InstanceSelectionRequiredError, NoUnitySessionError):
            return []
        async with lock:
            async with registry._lock:
                websocket = cls._connections.get(sid)
                session = cls._diagnostic_owner_locked(registry, websocket) if websocket else None
                if session is None or session.user_id != user_id:
                    return []
                result = [
                    _named(
                        service.get_diagnostic_attempts(
                            "http", session.project_hash, user_id, session.session_id
                        ),
                        name,
                    )
                ]
                if not config.http_remote_hosted:
                    alias = (
                        service.get_project_id_for_hash(session.project_hash)
                        or session.project_hash
                    )
                    result.append(_named(service.get_diagnostic_attempts("manual", alias), name))
                return [value for value in result if value is not None]

    @classmethod
    async def get_capability_snapshot(
        cls, unity_instance: str | None, user_id: str | None = None
    ) -> CapabilityConnection:
        """Observe one live tenant-owned generation without dispatching a command."""
        known = cls.CAPABILITIES.intersection(WIRE_CAPABILITIES)
        base = {"transport": "http", "server_advertised": sorted(known)}
        if config.http_remote_hosted and not user_id:
            return CapabilityConnection(**base, status="auth_required", next_action="authenticate")
        lock, registry = cls._lock, cls._registry
        if lock is None or registry is None:
            return CapabilityConnection(**base, status="unavailable", next_action="connect_unity")
        try:
            session_id = await cls._resolve_session_id(
                unity_instance, user_id=user_id, retry_on_reload=False
            )
        except InstanceSelectionRequiredError:
            return CapabilityConnection(
                **base, status="selection_required", next_action="select_instance"
            )
        except NoUnitySessionError:
            return CapabilityConnection(**base, status="unavailable", next_action="connect_unity")
        async with lock:
            session = await registry.get_session(session_id)
            websocket = cls._connections.get(session_id)
            if session is not None:
                current_session = await registry.get_session_id_by_hash(
                    session.project_hash, user_id=user_id
                )
            else:
                current_session = None
            if (
                cls._lock is not lock
                or cls._registry is not registry
                or session is None
                or session.user_id != user_id
                or current_session != session_id
                or websocket is None
                or websocket.client_state != WebSocketState.CONNECTED
                or websocket.application_state != WebSocketState.CONNECTED
                or not getattr(websocket.state, "plugin_registered", False)
                or getattr(websocket.state, "plugin_session_id", None) != session_id
                or getattr(websocket.state, "user_id", None) != user_id
            ):
                return CapabilityConnection(**base, status="unavailable", next_action="retry_later")
            generation = getattr(websocket.state, "plugin_generation", None)
            if not isinstance(generation, str) or not generation or len(generation) > 128:
                return CapabilityConnection(**base, status="unknown", next_action="reconnect_unity")
            features = getattr(websocket.state, "plugin_features", None)
            negotiated = (
                sorted(known.intersection(features))
                if isinstance(features, (set, frozenset))
                else None
            )
            _, user_count, session_count, *_ = cls._pending_usage(session_id, user_id)
            available = cls._pending_capacity_error(
                session_id, user_id
            ) is None and cls._has_result_capacity(
                {"user_id": user_id, "session_id": session_id}, 1
            )
            return CapabilityConnection(
                **base,
                status="connected",
                instance_id=f"{session.project_name}@{session.project_hash}",
                project_hash=session.project_hash,
                generation=sha256(
                    f"{id(websocket)}:{session_id}:{generation}".encode()
                ).hexdigest(),
                negotiated=negotiated,
                admission_available=available,
                pending_commands=session_count,
                tenant_pending_commands=user_count,
                reason=None if available else "command_capacity",
                next_action="none" if available else "retry_later",
            )

    @classmethod
    async def get_cached_editor_state(
        cls,
        unity_instance: str | None,
        user_id: str | None = None,
        *,
        on_clock: Callable[[EditorStateClock], None] | None = None,
    ) -> dict[str, Any] | None:
        """Read only a fresh snapshot owned by the currently routed connection."""
        if cls._registry is None or cls._lock is None:
            return None
        requester = await require_credential_lease(user_id) if config.http_remote_hosted else None
        if requester is not None:
            user_id = requester.user_id
        try:
            session_id = await cls._resolve_session_id(
                unity_instance, user_id=user_id, retry_on_reload=False
            )
        except (NoUnitySessionError, InstanceSelectionRequiredError):
            return None
        lock = cls._lock
        if lock is None:
            return None
        try:
            websocket = await cls._get_connection(session_id)
        except RuntimeError:
            return None
        async with cls._authorized_socket_lock(websocket, lock, requester):
            if cls._connections.get(session_id) is not websocket:
                return None
            if websocket is None or not cls._supports(websocket, "editor_state_v1"):
                return None
            if requester is not None:
                plugin = cls._socket_lease(websocket)
                if plugin is None or plugin.user_id != requester.user_id:
                    raise CredentialLeaseError()
                for authority in (requester, plugin):
                    authorize_operation(authority.permissions, "get_editor_state", {}, native=True)
            if (
                websocket.application_state != WebSocketState.CONNECTED
                or websocket.client_state != WebSocketState.CONNECTED
            ):
                return None
            clock = getattr(websocket.state, "plugin_editor_state_clock", None)
            if not isinstance(clock, EditorStateClock):
                return cls._editor_states.get(session_id, user_id)
            state = cls._editor_states.get(session_id, user_id, clock=clock)
            if state is not None and on_clock is not None:
                on_clock(clock)
            return state

    @classmethod
    async def _read_identity(
        cls, session_id: str, *, authoritative: bool = False
    ) -> _ConnectionReadIdentity | None:
        """Capture only live registered identity; epochs stay bounded by sockets."""
        lock, registry = cls._lock, cls._registry
        if lock is None or registry is None:
            return None
        async with lock:
            if cls._registry is not registry:
                return None
            session = await registry.get_session(session_id)
            websocket = cls._connections.get(session_id)
            if session is None or websocket is None or not selected_project_matches(session):
                return None
            state = websocket.state
            generation = getattr(state, "plugin_generation", None)
            command_epoch = getattr(state, "plugin_command_epoch", 0)
            state_epoch = getattr(state, "plugin_state_read_epoch", 0)
            if (
                not isinstance(generation, str)
                or not generation
                or not getattr(state, "plugin_registered", False)
                or getattr(state, "plugin_session_id", None) != session_id
                or getattr(state, "user_id", None) != session.user_id
                or type(command_epoch) is not int
                or type(state_epoch) is not int
                or websocket.client_state != WebSocketState.CONNECTED
                or websocket.application_state != WebSocketState.CONNECTED
            ):
                return None
            if authoritative:
                state_epoch += 1
                state.plugin_state_read_epoch = state_epoch
            return _ConnectionReadIdentity(
                session_id, session.user_id, id(websocket), generation, command_epoch, state_epoch
            )

    @staticmethod
    def _is_non_mutating(command_type: str, params: dict[str, Any], *, control: bool) -> bool:
        """Only trusted observations can preserve another caller's readiness."""
        action = params.get("action")
        if command_type == "read_console":
            return action is None or isinstance(action, str) and action.lower() == "get"
        if control and isinstance(action, str):
            # Admission has already matched the specific command and action in
            # reserved_control. Its cancellation actions still invalidate reads.
            return action.lower() in {
                "status",
                "suite_status",
                "bake_status",
                "profiler_status",
                "window_status",
                "get_play_mode_job",
                "ping",
                "availability",
                "capabilities",
            }
        return command_type in PluginHub._NON_MUTATING_COMMANDS

    @staticmethod
    def _matches_read_identity(
        websocket: WebSocket, user_id: str | None, identity: _ConnectionReadIdentity
    ) -> bool:
        """Check the captured generation atomically at actual command admission."""
        state = websocket.state
        return (
            id(websocket) == identity.socket_id
            and user_id == identity.user_id
            and getattr(state, "user_id", None) == identity.user_id
            and getattr(state, "plugin_session_id", None) == identity.session_id
            and getattr(state, "plugin_generation", None) == identity.generation
            and (
                identity.command_epoch is None
                or getattr(state, "plugin_command_epoch", 0) == identity.command_epoch
            )
            # State epochs separate joining, not admission: two independent
            # fresh reads can both finish after invalidating older flights.
            and websocket.client_state == WebSocketState.CONNECTED
            and websocket.application_state == WebSocketState.CONNECTED
        )

    @classmethod
    async def _readiness_probe(
        cls, session_id: str, identity: _ConnectionReadIdentity | None
    ) -> Literal[
        "ready",
        "retry",
        "command_capacity",
        "credential_capacity",
        "result_capacity",
        "read_invalidated",
    ]:
        """Share a pending ping, reducing its charged copy before returning."""
        owner = ResponseOwner()
        token = response_owner.set(owner)
        try:
            if identity is None:
                probe = await cls.send_command(session_id, "ping", {})
            else:
                async with cls._readiness_reads.session(identity) as read:
                    probe = await read.fetch(
                        lambda: cls.send_command(session_id, "ping", {}, _expected_read=identity)
                    )
            data = probe.get("data")
            if isinstance(data, dict):
                reason = data.get("reason")
                if isinstance(reason, str) and reason in {
                    "command_capacity",
                    "credential_capacity",
                    "result_capacity",
                    "read_invalidated",
                }:
                    return reason
            result = probe.get("result")
            if (
                probe.get("status") == "success"
                and isinstance(result, dict)
                and result.get("message") == "pong"
            ):
                return "ready"
            return "retry"
        except SharedReadCapacityError:
            return "result_capacity"
        finally:
            response_owner.reset(token)
            owner.release()

    @classmethod
    def _command_timeouts(cls, command_type: str, params: dict[str, Any]) -> tuple[float, float]:
        # Compute a per-command timeout:
        # - fast-path commands: short total execution budget
        # - long-running commands: allow caller to request a longer timeout via params
        unity_timeout_s = float(cls.COMMAND_TIMEOUT)
        server_wait_s = float(cls.COMMAND_TIMEOUT)
        if command_type == "blender_bridge":
            # The socket's default is 180s even when the caller omits the field.
            # Importing/placing its result in Unity happens after that socket call.
            unity_timeout_s = blender_command_timeout(params)
            server_wait_s = unity_timeout_s + SERVER_RESPONSE_GRACE
        elif command_type == "get_editor_state":
            # A state snapshot may wait for a large project's reload/main thread.
            # Keep heartbeat probes short and cap this separate observation budget.
            unity_timeout_s = configured_wait_timeout("UNITY_MCP_STATE_TIMEOUT", 30.0, 300.0)
            server_wait_s = unity_timeout_s
        elif command_type in cls._FAST_FAIL_COMMANDS:
            fast_timeout = float(cls.FAST_FAIL_TIMEOUT)
            unity_timeout_s = fast_timeout
            server_wait_s = fast_timeout
        else:
            requested_s = requested_command_timeout(params)
            if requested_s is not None:
                unity_timeout_s = max(unity_timeout_s, requested_s)
                server_wait_s = max(server_wait_s, requested_s + SERVER_RESPONSE_GRACE)

        return unity_timeout_s, server_wait_s

    @classmethod
    async def send_command(
        cls,
        session_id: str,
        command_type: str,
        params: dict[str, Any],
        *,
        _budget: _CommandBudget | None = None,
        _expected_read: _ConnectionReadIdentity | None = None,
        _expected_generation: str | None = None,
        _catalog_guard=None,
        _progress: ProgressSink | None = None,
    ) -> dict[str, Any]:
        phase_diagnostics.step(command_type, "admission")
        from services.registry.operation_scheduler import (
            OperationCapacityError,
            OperationScopeChanged,
        )

        try:
            result = await cls._send_command_response(
                session_id,
                command_type,
                params,
                _budget=_budget,
                _expected_read=_expected_read,
                _expected_generation=_expected_generation,
                _catalog_guard=_catalog_guard,
                _progress=_progress,
            )
        except (OperationCapacityError, OperationScopeChanged) as error:
            result = MCPResponse(
                success=False,
                error=str(error),
                data={"reason": str(error), "dispatch": "not_dispatched"},
            ).model_dump()
            if _budget is None or not _budget.execution_evidence().dispatched:
                result = VerifiedNotDispatched(result)
        except (CredentialLeaseError, OperationPermissionError) as error:
            reason = "permission_denied"
            if isinstance(error, CredentialLeaseError):
                reason = "credential_capacity" if error.overloaded else "auth_required"
            result = MCPResponse(
                success=False,
                error=reason,
                data={
                    "reason": reason,
                    "dispatch": "not_dispatched",
                    **({"retryable": True} if reason == "credential_capacity" else {}),
                },
            ).model_dump()
            if _budget is None or not _budget.execution_evidence().dispatched:
                result = VerifiedNotDispatched(result)
        except TimeoutError:
            result = MCPResponse(
                success=False,
                error="Unity command deadline expired before dispatch",
                data={"reason": "command_deadline_exceeded", "dispatch": "not_dispatched"},
            ).model_dump()
            if _budget is None or not _budget.execution_evidence().dispatched:
                result = VerifiedNotDispatched(result)
        phase_diagnostics.step(command_type, "return")
        observe_native_result(result)
        return result

    @classmethod
    async def _send_command_response(
        cls,
        session_id: str,
        command_type: str,
        params: dict[str, Any],
        *,
        _budget: _CommandBudget | None = None,
        _expected_read: _ConnectionReadIdentity | None = None,
        _expected_generation: str | None = None,
        _catalog_guard=None,
        _progress: ProgressSink | None = None,
    ) -> dict[str, Any]:
        from services.registry.operation_context import active_operation

        budget = _budget or _CommandBudget(
            asyncio.get_running_loop().time() + cls._command_timeouts(command_type, params)[1]
        )
        owner = active_operation()
        if owner is not None and owner.request.expires_at is not None:
            budget.expires_at = min(budget.expires_at, owner.request.expires_at)
        budget.phase = "admission"
        receipt = execution_owner.get()
        if receipt is not None:
            budget.expires_at = min(budget.expires_at, receipt.expires_at)
        try:
            async with asyncio.timeout_at(budget.expires_at):
                result = await cls._admit_command_response(
                    session_id,
                    command_type,
                    params,
                    _budget=budget,
                    _expected_read=_expected_read,
                    _expected_generation=_expected_generation,
                    _catalog_guard=_catalog_guard,
                    _progress=_progress,
                )
                if (
                    not budget.execution_evidence().dispatched
                    and isinstance(result, dict)
                    and result.get("success") is False
                    and not isinstance(result, VerifiedNotDispatched)
                ):
                    return VerifiedNotDispatched(result)
                return result
        except TimeoutError:
            budget.wire_timed_out = True
            result = budget.timeout_response(command_type)
            if not budget.execution_evidence().dispatched:
                result["data"]["dispatch"] = "not_dispatched"
                result = VerifiedNotDispatched(result)
            return result
        finally:
            if _progress is not None:
                _progress.close()

    @classmethod
    async def _admit_command_response(
        cls,
        session_id: str,
        command_type: str,
        params: dict[str, Any],
        *,
        _budget: _CommandBudget | None = None,
        _expected_read: _ConnectionReadIdentity | None = None,
        _expected_generation: str | None = None,
        _catalog_guard=None,
        _progress: ProgressSink | None = None,
    ) -> dict[str, Any]:
        from services.operation_policy import resolve_operation_policy
        from services.registry.operation_context import active_operation
        from services.registry.operation_invocation import (
            admission_for,
            operation_session,
            is_observational_continuation,
        )
        from services.registry.operation_target import capture_http_target

        budget = _budget or _CommandBudget(
            asyncio.get_running_loop().time() + cls._command_timeouts(command_type, params)[1]
        )
        owner = active_operation()
        if owner is not None and owner.request.expires_at is not None:
            budget.expires_at = min(budget.expires_at, owner.request.expires_at)
        target = await capture_http_target(session_id, hub=cls)
        if target is None:
            if config.http_remote_hosted:
                await require_credential_lease()
            context = local_project_context.get()
            if context is not None:
                return context.refuse("project_context_changed", params)
            if _expected_read is not None:
                return cls._unavailable_retry_response("read_invalidated")
            if not cls.is_configured():
                raise CommandNotDispatchedError("PluginHub not configured")
            raise CommandNotDispatchedError(f"Plugin session {session_id} not connected")
        if _expected_generation is None:
            _expected_generation = target.transport_generation
        requester = None
        socket = cls._connections.get(session_id)
        if config.http_remote_hosted:
            requester = await require_credential_lease()
            socket = cls._connections.get(session_id)
            authority = cls._socket_lease(socket) if socket is not None else None
            if authority is None or authority.user_id != requester.user_id:
                raise CredentialLeaseError()
            for credential in (requester, authority):
                await credential.check()
        user = (
            target.scope.principal.removeprefix("remote:")
            if target.scope.principal.startswith("remote:")
            else None
        )
        control = reserved_control(
            command_type, params, native=True, trusted_builtin=_catalog_guard is None
        )
        if cls._lock is not None:
            async with cls._authorized_socket_lock(socket, cls._lock, requester):
                capacity = cls._pending_capacity_error(session_id, user, control=control)
                if capacity is not None:
                    return capacity
        if budget.remaining() <= 0:
            raise TimeoutError
        try:
            prepared = await prepare_command(
                command_type,
                params,
                cls._command_payload_size,
                max_bytes=cls.MAX_COMMAND_PAYLOAD_BYTES,
                max_nodes=min(cls.MAX_COMMAND_PAYLOAD_NODES, cls.MAX_COMMAND_RETAINED_BYTES // 128),
                max_depth=cls.MAX_COMMAND_PAYLOAD_DEPTH,
            )
        except CommandPreparationBusy:
            return cls._command_capacity_response()
        if prepared is None:
            return MCPResponse(
                success=False,
                error="Unity command payload exceeds supported size or structure",
                data={"reason": "command_payload_limit", "dispatch": "not_dispatched"},
            ).model_dump()
        params = prepared.params
        if requester is not None:
            if cls._socket_lease(socket) is not authority:
                raise CredentialLeaseError()
            for credential in (requester, authority):
                authorize_operation(
                    credential.permissions,
                    command_type,
                    params,
                    custom=_catalog_guard is not None,
                    native=True,
                )
        policy = resolve_operation_policy(
            command_type, params, native=True, trusted_builtin=_catalog_guard is None
        )
        control = reserved_control(
            command_type, params, native=True, trusted_builtin=_catalog_guard is None
        )
        # The event-loop-owned ledger may have filled while the worker ran.
        # Refuse before queueing; actual reservation rechecks under the Hub lock.
        capacity = cls._pending_capacity_error(
            session_id, user, prepared.retained_bytes, control=control
        )
        if capacity is not None:
            return capacity
        async with operation_session(
            admission_for(
                target,
                policy.mode,
                expires_at=budget.expires_at,
                observational_continuation=_catalog_guard is None
                and is_observational_continuation(command_type, params),
                retained_bytes=prepared.retained_bytes,
                control_reserve=control,
            )
        ) as granted:
            if owner is None and config.phase_diagnostics:
                phase_diagnostics.scheduler_granted(
                    command_type, getattr(granted, "queue_ms", None)
                )
            return await cls._send_command_response_admitted(
                session_id,
                command_type,
                params,
                _payload_bytes=prepared.retained_bytes,
                _budget=budget,
                _expected_read=_expected_read,
                _expected_generation=_expected_generation,
                _catalog_guard=_catalog_guard,
                _progress=_progress,
            )

    @classmethod
    async def _send_command_response_admitted(
        cls,
        session_id: str,
        command_type: str,
        params: dict[str, Any],
        *,
        _payload_bytes: int,
        _budget: _CommandBudget | None = None,
        _expected_read: _ConnectionReadIdentity | None = None,
        _expected_generation: str | None = None,
        _catalog_guard=None,
        _progress: ProgressSink | None = None,
    ) -> dict[str, Any]:
        budget = _budget or _CommandBudget(
            asyncio.get_running_loop().time() + cls._command_timeouts(command_type, params)[1]
        )
        receipt = execution_owner.get()
        if receipt is not None:
            budget.expires_at = min(budget.expires_at, receipt.expires_at)
        budget.phase = "admission"
        budget.dispatched = False
        budget.command_id = None
        budget.session_id = session_id
        lease = await require_credential_lease() if config.http_remote_hosted else None
        registry = cls._registry
        socket = cls._connections.get(session_id)
        resume_generation = (
            getattr(socket.state, "plugin_resume_generation", None) if socket is not None else None
        )
        resume = (
            CommandResumeInvocation.create(
                resume_generation,
                budget.dispatch_deadline,
                getattr(socket.state, "plugin_resume_clock", None),
            )
            if socket is not None
            and cls._supports(socket, RESUME_CAPABILITY)
            and valid_generation(resume_generation)
            and (
                queued_origin.get() is not None
                or resume_eligible(command_type, params, custom=_catalog_guard is not None)
            )
            and (_expected_read is None or queued_origin.get() is not None)
            else None
        )
        # Only resumable commands need an original target for reconnect/cancellation.
        # Other commands already validate their session at admission and dispatch.
        original_session = (
            await registry.get_session(session_id)
            if resume is not None and registry is not None
            else None
        )
        if queued_origin.get() is not None and (
            resume is None or not cls._supports(socket, ORIGIN_CAPABILITY)
        ):
            raise CommandResumeProtocolError()
        try:
            async with lease.own(reuse_request=True) if lease is not None else nullcontext():
                while True:
                    try:
                        return await cls._send_command(
                            session_id,
                            command_type,
                            params,
                            budget,
                            _payload_bytes=_payload_bytes,
                            _expected_read=_expected_read,
                            **(
                                {"_expected_generation": _expected_generation}
                                if _expected_generation is not None
                                else {}
                            ),
                            _catalog_guard=_catalog_guard,
                            **({"_resume": resume} if resume is not None else {}),
                            **({"_progress": _progress} if _progress is not None else {}),
                        )
                    except NativeNotStarted as refusal:
                        # A continuation can be refused while the original invocation
                        # is still queued, executing, or awaiting reconciliation.
                        budget.dispatched = resume is not None and (
                            resume.action != "new" or resume.state in {"executing", "unknown"}
                        )
                        if not (
                            resume is not None
                            and resume.waiting
                            or may_retry_wire_attempt(command_type, refusal.reply)
                        ):
                            return refusal.reply.payload
                        _expected_generation = refusal.transport_generation
                        budget.phase = "native_admission"
                        await asyncio.sleep(min(0.1, budget.remaining()))
                    except (CommandResumeInterrupted, CommandNotDispatchedError) as exc:
                        if resume is None:
                            raise
                        if not resume.dispatched:
                            raise CommandNotDispatchedError(
                                "Plugin disconnected before dispatch"
                            ) from exc
                        if original_session is None:
                            raise
                        resume.interrupted()
                        budget.phase = "reload_wait"
                        resumed = await cls._resume_http_session(
                            registry, original_session, resume, budget
                        )
                        if resumed is None:
                            if not budget.dispatched:
                                raise CommandNotDispatchedError(
                                    "Original Editor continuation is unavailable before dispatch"
                                )
                            return command_outcome_unknown(
                                command_type,
                                "Original Editor continuation is unavailable",
                                session_id=budget.session_id,
                                command_id=budget.command_id,
                                phase=budget.phase,
                                cause="resume_target_changed",
                            )
                        session_id = resumed
                        socket = cls._connections.get(session_id)
                        _expected_generation = getattr(socket.state, "plugin_generation", None)
        except OperationPermissionError:
            if budget.dispatched:
                return command_outcome_unknown(
                    command_type,
                    "Remote operation permission ended",
                    session_id=budget.session_id,
                    command_id=budget.command_id,
                    phase=budget.phase,
                    cause="permission_ended",
                )
            return MCPResponse(success=False, error="permission_denied").model_dump()
        except CredentialLeaseError as error:
            if budget.dispatched:
                return command_outcome_unknown(
                    command_type,
                    "Remote authorization ended",
                    session_id=budget.session_id,
                    command_id=budget.command_id,
                    phase=budget.phase,
                    cause="authentication_ended",
                )
            if error.overloaded:
                return VerifiedNotDispatched(
                    MCPResponse(
                        success=False,
                        error="credential_capacity",
                        data={
                            "reason": "credential_capacity",
                            "retryable": True,
                            "dispatch": "not_dispatched",
                        },
                    ).model_dump()
                )
            return MCPResponse(success=False, error="auth_required").model_dump()
        except TimeoutError:
            budget.wire_timed_out = True
            result = budget.timeout_response(command_type)
            if not budget.execution_evidence().dispatched:
                result["data"]["dispatch"] = "not_dispatched"
            return result
        finally:
            if (
                resume is not None
                and resume.dispatched
                and (asyncio.current_task().cancelling() or budget.remaining() <= 0)
            ):
                resume.cancel()
                if original_session is not None:
                    with anyio.move_on_after(
                        budget.cleanup_remaining(cls.CANCEL_TIMEOUT), shield=True
                    ):
                        with suppress(
                            OSError,
                            WebSocketDisconnect,
                            RuntimeError,
                            OperationPermissionError,
                            CredentialLeaseError,
                        ):
                            await cls._cancel_resumable_command(
                                registry,
                                original_session,
                                resume,
                                command_type,
                                params,
                                budget.command_id,
                            )

    @classmethod
    async def _resume_http_session(
        cls,
        registry: PluginRegistry,
        original: PluginSession,
        resume: CommandResumeInvocation,
        budget: _CommandBudget,
    ) -> str | None:
        """Rebind only the original authenticated project and domain-stable Editor process."""
        while budget.remaining() > 0 and not resume.cancelled.is_set():
            if cls._registry is not registry or cls._shutdown_requested:
                return None
            if config.http_remote_hosted and original.user_id is None:
                return None
            owner = original.user_id if config.http_remote_hosted else None
            changed = registry.project_change_event(original.project_hash, owner)
            session_id = await registry.get_session_id_by_hash(original.project_hash, owner)
            if session_id is None:
                # The cancellation signal is thread-owned. Check that signal on
                # bounded ticks, but only a registry change warrants another lookup.
                while budget.remaining() > 0 and not resume.cancelled.is_set():
                    if cls._registry is not registry or cls._shutdown_requested:
                        return None
                    if await registry.wait_for_change(changed, min(0.1, budget.remaining())):
                        break
                continue
            lock = cls._lock
            if lock is None:
                return None
            async with lock:
                session = await registry.get_session(session_id)
                socket = cls._connections.get(session_id)
                if (
                    cls._registry is not registry
                    or cls._lock is not lock
                    or cls._shutdown_requested
                    or resume.cancelled.is_set()
                    or budget.remaining() <= 0
                ):
                    return None
                if session is not None and socket is not None:
                    if (
                        session.user_id != original.user_id
                        or session.project_hash != original.project_hash
                        or not cls._supports(socket, RESUME_CAPABILITY)
                        or getattr(socket.state, "plugin_resume_generation", None)
                        != resume.editor_session_id
                        or normalized_root(session.project_path)
                        != normalized_root(original.project_path)
                    ):
                        return None
                    context = local_project_context.get()
                    if context is not None and not context.rebind(registry, session, socket):
                        return None
                    return session_id
            await asyncio.sleep(min(0.1, budget.remaining()))
        return None

    @classmethod
    async def _cancel_resumable_command(
        cls,
        registry: PluginRegistry,
        original: PluginSession,
        resume: CommandResumeInvocation,
        command: str,
        params: dict[str, JsonValue],
        command_id: str | None,
    ) -> None:
        """A live sender's explicit cancellation may tombstone its original invocation only."""
        if cls._registry is not registry:
            return
        session_id = await registry.get_session_id_by_hash(original.project_hash, original.user_id)
        session = await registry.get_session(session_id) if session_id is not None else None
        socket = cls._connections.get(session_id)
        if (
            socket is None
            or session is None
            or session.project_hash != original.project_hash
            or session.user_id != original.user_id
            or normalized_root(session.project_path) != normalized_root(original.project_path)
            or not cls._supports(socket, RESUME_CAPABILITY)
            or getattr(socket.state, "plugin_resume_generation", None) != resume.editor_session_id
            or getattr(socket.state, "user_id", None) != original.user_id
        ):
            return
        requester = (
            await require_credential_lease(original.user_id) if config.http_remote_hosted else None
        )
        for authority in (requester, cls._socket_lease(socket)):
            if authority is not None:
                await authority.check()
                authorize_operation(authority.permissions, command, params, native=True)
        await socket.send_json(
            {
                "type": "cancel",
                "id": command_id or resume.invocation_id,
                "name": command,
                "params": params,
                "resume": resume.to_wire(),
            }
        )

    @classmethod
    async def _send_command(
        cls,
        session_id: str,
        command_type: str,
        params: dict[str, Any],
        budget: _CommandBudget,
        *,
        _payload_bytes: int,
        _expected_read: _ConnectionReadIdentity | None = None,
        _expected_generation: str | None = None,
        _catalog_guard=None,
        _progress: ProgressSink | None = None,
        _resume: CommandResumeInvocation | None = None,
    ) -> dict[str, Any]:
        requester = await require_credential_lease() if config.http_remote_hosted else None
        context = local_project_context.get()
        if context is not None and (
            context.selection is None or context.selection.session_id != session_id
        ):
            return context.refuse("project_context_changed", params)
        try:
            websocket = await cls._get_connection(session_id)
        except RuntimeError as exc:
            if _resume is not None:
                raise CommandResumeInterrupted() from exc
            if context is not None:
                return context.refuse("project_context_changed", params)
            if _expected_read is not None:
                return cls._unavailable_retry_response("read_invalidated")
            raise CommandNotDispatchedError(str(exc)) from exc
        registry = cls._registry
        session = await registry.get_session(session_id) if registry is not None else None
        # Admission follows the registered principal, never caller parameters.
        user_id = session.user_id if session is not None else None
        if requester is not None and requester.user_id != user_id:
            raise CredentialLeaseError()
        unity_timeout_s, _ = cls._command_timeouts(command_type, params)
        if budget.admission is not None and command_type.casefold() == "refresh_unity":
            # Preserve the submitted parameters for receipts and resume identity.
            # Only the transport envelope carries the remaining native allowance.
            unity_timeout_s = budget.dispatch_deadline - asyncio.get_running_loop().time()
            if unity_timeout_s <= 0:
                raise TimeoutError
        lock = cls._lock
        if lock is None:
            if context is not None:
                return context.refuse("project_context_unavailable", params)
            raise CommandNotDispatchedError("PluginHub not configured")

        plugin = cls._socket_lease(websocket)
        for authority in (requester, plugin):
            if authority is not None:
                authorize_operation(
                    authority.permissions,
                    command_type,
                    params,
                    custom=_catalog_guard is not None,
                    native=True,
                )
        async with cls._authorized_socket_lock(websocket, lock, requester):
            if budget.remaining() <= 0:
                raise TimeoutError
            if cls._socket_lease(websocket) is not plugin or (
                requester is not None and (plugin is None or plugin.user_id != requester.user_id)
            ):
                raise CredentialLeaseError()
            if context is not None and (
                context.selection is None
                or cls._connections.get(session_id) is not websocket
                or not context.selection.matches(registry, session_id, websocket, session)
            ):
                return context.refuse("project_context_changed", params)
            if _catalog_guard is not None and not _catalog_guard.check_http(session_id, user_id):
                from transport.command_budget import catalog_rejection

                return catalog_rejection(
                    command_type,
                    dispatched=budget.dispatched or bool(_resume and _resume.dispatched),
                )
            if _resume is not None and (
                not cls._supports(websocket, RESUME_CAPABILITY)
                or getattr(websocket.state, "plugin_resume_generation", None)
                != _resume.editor_session_id
                or _resume.origin_generation is not None
                and not cls._supports(websocket, ORIGIN_CAPABILITY)
            ):
                raise CommandResumeProtocolError()
            # Disconnect can run between the initial lookup and this lock.
            if cls._connections.get(session_id) is not websocket:
                if _resume is not None:
                    raise CommandResumeInterrupted()
                if _expected_read is not None:
                    return cls._unavailable_retry_response("read_invalidated")
                raise CommandNotDispatchedError(f"Plugin session {session_id} not connected")
            if (
                _expected_generation is not None
                and getattr(websocket.state, "plugin_generation", None) != _expected_generation
            ):
                if _resume is not None:
                    raise CommandResumeInterrupted()
                return cls._unavailable_retry_response("observation_generation_changed")
            if _expected_read is not None and not cls._matches_read_identity(
                websocket, user_id, _expected_read
            ):
                return cls._unavailable_retry_response("read_invalidated")
            # Ordinary accounting follows _pending. Overflow has a separate lease
            # so cancellation cannot free it before actual workers/delivery settle.
            control = reserved_control(
                command_type, params, native=True, trusted_builtin=_catalog_guard is None
            )
            reserve = cls._pending_reservation(session_id, user_id, _payload_bytes, control=control)
            if reserve is None:
                # A queued original already reached the Editor, even when its
                # last reply cleared the current attempt's dispatch uncertainty.
                if budget.dispatched or (_resume is not None and _resume.dispatched):
                    return command_outcome_unknown(
                        command_type,
                        "Command capacity prevented recovery of the previous attempt",
                        session_id=budget.session_id,
                        command_id=budget.command_id,
                        phase=budget.phase,
                        cause="command_capacity",
                    )
                return cls._command_capacity_response()
            # Unknown/custom/batch commands may mutate. Advance before socket
            # I/O so later readers cannot join an earlier observation.
            may_mutate = _catalog_guard is not None or not cls._is_non_mutating(
                command_type, params, control=control
            )
            if may_mutate:
                epoch = getattr(websocket.state, "plugin_command_epoch", 0)
                websocket.state.plugin_command_epoch = epoch + 1 if type(epoch) is int else 1
            # Readiness-gated mutations carry an observation identity too. Their
            # own admitted epoch is valid; a later mutation still invalidates it.
            admitted_read = (
                replace(
                    _expected_read,
                    command_epoch=getattr(websocket.state, "plugin_command_epoch", 0),
                )
                if _expected_read is not None and _expected_read.command_epoch is not None
                else _expected_read
            )
            if command_type == "get_editor_state" and _expected_read is None:
                epoch = getattr(websocket.state, "plugin_state_read_epoch", 0)
                websocket.state.plugin_state_read_epoch = epoch + 1 if type(epoch) is int else 1
            command_id = str(uuid.uuid4())
            if command_id in cls._pending:
                raise RuntimeError(f"Duplicate command id generated: {command_id}")
            future: asyncio.Future = asyncio.get_running_loop().create_future()
            result_ledger = cls._retained_results
            arbitration_generation = getattr(websocket.state, "plugin_arbitration_generation", None)
            arbitration = (
                NativeArbitrationRequest.create(arbitration_generation)
                if cls._supports(websocket, ARBITRATION_CAPABILITY)
                and valid_generation(arbitration_generation)
                else None
            )
            control_owner = (
                _ControlReservation(
                    cls._control_reservations,
                    command_id,
                    {
                        "session_id": session_id,
                        "user_id": user_id,
                        "payload_bytes": _payload_bytes,
                        "control_reserve": True,
                    },
                )
                if reserve
                else None
            )
            entry = cls._pending[command_id] = {
                "future": future,
                "result_socket": websocket,
                "result_generation": getattr(websocket.state, "plugin_generation", None),
                "session_id": session_id,
                "user_id": user_id,
                "payload_bytes": _payload_bytes,
                "control_reserve": reserve,
                "control_owner": control_owner,
                "response_owner": response_owner.get(),
                "result_ledger": result_ledger,
                "receipt_owner": execution_owner.get(),
                # Keep only the admitted scalar deadline, not its request/dispatch graph.
                "result_deadline": budget.expires_at,
                "arbitration": arbitration,
                "resume": _resume,
                "command_type": command_type,
            }
            generation = getattr(websocket.state, "plugin_generation", None)

        send_task: asyncio.Task | None = None
        bound: ProgressSource | None = None
        canceled = False
        try:
            cls._outbound_payloads[command_id] = entry
            # The bounded structural probe skips integer conversion costs. The
            # admitted measurement also catches large numeric wire payloads.
            large_payload = _payload_bytes >= 64 * 1024
            payload = await response_work(
                lambda: command_envelope(command_id, command_type, params, unity_timeout_s),
                large=large_payload or needs_response_worker(params),
            )
            request_clock = (
                command_type == "get_editor_state"
                and (not params or params.keys() == {"expected_editor_generation"})
                and _catalog_guard is None
                and isinstance(
                    getattr(websocket.state, "plugin_editor_state_clock", None), EditorStateClock
                )
            )
            if request_clock:
                # The per-attempt witness is transport metadata. Journal admission,
                # status and cancellation must all fingerprint the original params.
                payload["editor_clock_request"] = command_id
            if arbitration is not None:
                payload["arbitration"] = arbitration.to_wire()
                entry["arbitration_params"] = payload["params"]
            if _resume is not None:
                payload["resume"] = _resume.to_wire()
            diagnostic = phase_diagnostics.request(
                command_type, cls._supports(websocket, phase_diagnostics.CAPABILITY)
            )
            if diagnostic is not None:
                payload["diagnostics"] = diagnostic
            progress = (
                _progress
                if _progress is not None
                and command_type == "batch_execute"
                and isinstance(generation, str)
                and cls._supports(websocket, PROGRESS_CAPABILITY)
                else None
            )
            if progress is not None:
                floor = (
                    required_permissions(command_type, payload["params"], native=True)
                    if any(
                        lease is not None and lease.permissions.scoped
                        for lease in (requester, plugin)
                    )
                    else frozenset()
                )

                async def progress_authorized() -> bool:
                    # This task may predate the request ContextVars. Use only the
                    # exact admitted handles, canonical floor, deadline and owner.
                    for lease in (requester, plugin):
                        if lease is not None:
                            await lease.check()
                    async with lock:
                        current = (
                            await registry.get_session(session_id) if registry is not None else None
                        )
                        if (
                            cls._lock is not lock
                            or cls._registry is not registry
                            or cls._pending.get(command_id) is not entry
                            or future.done()
                            or cls._connections.get(session_id) is not websocket
                            or websocket.client_state != WebSocketState.CONNECTED
                            or websocket.application_state != WebSocketState.CONNECTED
                            or not getattr(websocket.state, "plugin_registered", False)
                            or getattr(websocket.state, "plugin_session_id", None) != session_id
                            or getattr(websocket.state, "plugin_generation", None) != generation
                            or getattr(websocket.state, "user_id", None) != user_id
                            or cls._socket_lease(websocket) is not plugin
                            or budget.expires_at <= asyncio.get_running_loop().time()
                        ):
                            return False
                        if current is None or current.user_id != user_id:
                            return False
                        if context is not None and (
                            context.selection is None
                            or not context.selection.matches(
                                registry, session_id, websocket, current
                            )
                        ):
                            return False
                        if _catalog_guard is not None and not _catalog_guard.check_http(
                            session_id, user_id
                        ):
                            return False
                        for lease in (requester, plugin):
                            if lease is not None:
                                lease.check_now()
                                if (
                                    lease.permissions.scoped
                                    and not floor <= lease.permissions.permissions
                                ):
                                    return False
                        return True

                bound = ProgressSource(
                    transport="http",
                    command_id=command_id,
                    session_id=session_id,
                    generation=generation,
                    user_id=user_id,
                    expires_at=budget.expires_at,
                    guard=progress_authorized,
                )
                if progress.bind(bound):
                    entry["progress_owner"] = progress
                    entry["progress_source"] = bound
                    entry["progress_generation"] = generation
                    entry["progress_frames"] = 0
                    payload["progress"] = CommandProgressRequest().model_dump()
                else:
                    progress.close()
            encoded = await response_work(
                lambda: encode_command(payload),
                large=large_payload or needs_response_worker(payload),
            )
            cls._outbound_payloads.pop(command_id, None)
            if budget.remaining() <= 0:
                raise TimeoutError
            deadline = budget.expires_at
            phase_diagnostics.step(command_type, "send")
            budget.phase = "send"
            try:
                dispatch = CommandDispatch(
                    websocket=websocket,
                    registry=registry,
                    session=session,
                    session_id=session_id,
                    generation=generation,
                    user_id=user_id,
                    command_id=command_id,
                    payload=payload,
                    encoded=encoded,
                    future=future,
                    budget=budget,
                    response_deadline=deadline,
                    requester=requester,
                    plugin=plugin,
                    context=context,
                    catalog_guard=_catalog_guard,
                    resume=_resume,
                    authorized_lock=lambda: cls._authorized_socket_lock(websocket, lock, requester),
                    target_is_current=lambda: (
                        cls._lock is lock
                        and cls._registry is registry
                        and cls._connections.get(session_id) is websocket
                        and cls._pending.get(command_id) is entry
                    ),
                    read_is_current=(
                        (lambda: cls._matches_read_identity(websocket, user_id, admitted_read))
                        if admitted_read is not None
                        else None
                    ),
                    read_invalidated=lambda: cls._unavailable_retry_response("read_invalidated"),
                    socket_lease=lambda socket: cls._socket_lease(socket),
                )

                receipt = execution_owner.get()
                receipt_pin = receipt.acquire_worker() if receipt is not None else None
                try:
                    send_task = operation_task(dispatch.send())
                    # Shutdown must see an in-flight send even before the pending
                    # future is disconnected. Keep its charge until the task exits.
                    cls._active_sends[send_task] = (command_id, entry)
                    send_task.add_done_callback(cls._send_done)
                    if control_owner is not None:
                        send_task.add_done_callback(
                            lambda _, release=control_owner.retain(): release()
                        )
                except BaseException:
                    if receipt_pin is not None:
                        receipt_pin.close()
                    raise
                if receipt_pin is not None:
                    own_future(send_task, receipt_pin)
                result = await dispatch.observe(send_task, wait_for=asyncio.wait_for)
                if command_type == "get_editor_state":
                    clock = getattr(websocket.state, "plugin_editor_state_clock", None)
                    if (
                        request_clock
                        and isinstance(clock, EditorStateClock)
                        and budget.editor_state_clock_sent is not None
                    ):
                        clock = clock.refine_from_reply(
                            result, command_id, budget.editor_state_clock_sent, time.monotonic()
                        )
                        websocket.state.plugin_editor_state_clock = clock
                    budget.editor_state_clock = (
                        clock if isinstance(clock, EditorStateClock) else None
                    )
                if "rejected_result_observed" in entry:
                    completed = entry.get("completed_result_verified", False)
                    if budget.dispatched and may_mutate and receipt is not None and not completed:
                        receipt.mark_unknown()
                    return _result_limit_response(
                        result["data"]["reason"],
                        phase="result_delivery",
                        command_id=budget.command_id if budget.dispatched else None,
                        observed=entry["rejected_result_observed"],
                        may_mutate=may_mutate,
                        completed_command=command_type if completed else None,
                    )
                return result
            except NativeNotStarted:
                raise
            except TimeoutError:
                canceled = budget.dispatched
                budget.wire_timed_out = True
                result = budget.timeout_response(command_type)
                if not budget.dispatched:
                    result["data"]["dispatch"] = "not_dispatched"
                return result
            except CommandNotDispatchedError:
                # Final target fences run before socket I/O. Preserve the
                # refusal without uncertainty or a cancellation for unsent work.
                raise
            except OperationPermissionError:
                # Admission may differ after canonical serialization. A refusal
                # before dispatch must not manufacture an unknown outcome or
                # send a native cancellation for work that never started.
                canceled = budget.dispatched
                if not budget.dispatched:
                    return MCPResponse(success=False, error="permission_denied").model_dump()
                return command_outcome_unknown(
                    command_type,
                    "Remote operation permission ended",
                    session_id=budget.session_id,
                    command_id=budget.command_id,
                    phase=budget.phase,
                    cause="permission_ended",
                )
            except CredentialLeaseError:
                canceled = budget.dispatched
                if not budget.dispatched:
                    return MCPResponse(success=False, error="auth_required").model_dump()
                return command_outcome_unknown(
                    command_type,
                    "Remote authorization ended",
                    session_id=budget.session_id,
                    command_id=budget.command_id,
                    phase=budget.phase,
                    cause="authentication_ended",
                )
            except (PluginDisconnectedError, WebSocketDisconnect, OSError) as exc:
                if not isinstance(exc, PluginDisconnectedError):
                    # A failed write can precede ASGI disconnect delivery. Retire
                    # this route before the resume loop looks up its replacement.
                    future.cancel()
                    await cls._evict_connection(
                        session_id,
                        "websocket_write_failed",
                        detach_on_cancel=True,
                        _expected=(registry, websocket),
                    )
                if _resume is not None and not _resume.cancelled.is_set():
                    raise CommandResumeInterrupted() from exc
                if not budget.dispatched:
                    raise CommandNotDispatchedError("Plugin disconnected before dispatch") from exc
                canceled = True
                return command_outcome_unknown(
                    command_type,
                    str(exc) or type(exc).__name__,
                    session_id=budget.session_id,
                    command_id=budget.command_id,
                    phase=budget.phase,
                    cause="disconnected",
                )
            except asyncio.CancelledError:
                # Preserve cancellation of the caller. Cancellation of just the
                # socket writer is instead an uncertain transport outcome.
                if asyncio.current_task().cancelling():
                    raise
                if not budget.dispatched:
                    raise CommandNotDispatchedError("Socket writer was cancelled before dispatch")
                canceled = True
                return command_outcome_unknown(
                    command_type,
                    "socket write was cancelled",
                    session_id=budget.session_id,
                    command_id=budget.command_id,
                    phase=budget.phase,
                    cause="send_cancelled",
                )
            except Exception as exc:
                canceled = True
                cause = (
                    "timeout"
                    if isinstance(exc, TimeoutError)
                    else "disconnected"
                    if isinstance(exc, PluginDisconnectedError)
                    else "transport_error"
                )
                return command_outcome_unknown(
                    command_type,
                    str(exc) or type(exc).__name__,
                    session_id=budget.session_id,
                    command_id=budget.command_id,
                    phase=budget.phase,
                    cause=cause,
                )
        except asyncio.CancelledError:
            canceled = budget.dispatched
            raise
        finally:
            cls._outbound_payloads.pop(command_id, None)
            # Each wire attempt releases its binding. Only the enclosing logical
            # command closes the sink, including terminal/error/cancel paths.
            if _progress is not None and bound is not None:
                _progress.detach(bound)
            # Release synchronously on the owner loop before cancellation-sensitive
            # I/O cleanup. AnyIO level cancellation can interrupt every await here.
            if cls._pending.get(command_id) is entry:
                cls._pending.pop(command_id)
            if cls._large_results is not None:
                if isinstance(generation, str):
                    cls._large_results.discard(generation, command_id)
            if not future.done():
                future.cancel()
            elif not future.cancelled():
                # A disconnect may finish the future while the socket write fails.
                future.exception()
            try:
                # Resource cleanup may use at most CANCEL_TIMEOUT beyond the
                # execution deadline; it never grants more execution time.
                sending = send_task is not None and not send_task.done()
                if sending or canceled and _resume is None:
                    # A retryable disconnect still uses execution time. Don't
                    # spend the final cancellation grace on that earlier attempt.
                    grace = (
                        budget.cleanup_remaining(cls.CANCEL_TIMEOUT)
                        if canceled
                        or asyncio.current_task().cancelling()
                        or budget.remaining() == 0
                        else min(cls.CANCEL_TIMEOUT, budget.remaining())
                    )
                    with anyio.move_on_after(grace, shield=True):
                        if sending:
                            send_task.cancel()
                            # A committed journal write may outlive this waiter.
                            # Never propagate level cancellation into that child.
                            await asyncio.wait({send_task})
                        if canceled and _resume is None:
                            await cls._cancel_command_on_owner(
                                websocket, session_id, generation, command_id
                            )
            finally:
                # A disconnected or completed future still retains its result
                # during send-task cleanup. Only its owner returns this capacity.
                if response_owner.get() is None:
                    result_ledger.pop(command_id, None)
                if control_owner is not None:
                    control_owner.close()

    @classmethod
    def _send_done(cls, task: asyncio.Task) -> None:
        cls._active_sends.pop(task, None)
        if not task.cancelled():
            task.exception()

    @classmethod
    async def _cancel_command_on_owner(
        cls, websocket: WebSocket, session_id: str, generation: str | None, command_id: str
    ) -> None:
        # Always address the captured socket: a reconnect must never receive an
        # old command's cancellation, even if it reused the routing session ID.
        if (
            not isinstance(generation, str)
            or cls._connections.get(session_id) is not websocket
            or getattr(websocket.state, "plugin_generation", None) != generation
            or not cls._supports(websocket, cls.CANCELLATION_CAPABILITY)
        ):
            return
        try:
            await websocket.send_json(CancelCommandMessage(id=command_id).model_dump())
        except Exception:
            # Cancellation is best-effort and never replaces the caller's original
            # timeout/cancellation. The surrounding shield has a bounded deadline.
            logger.debug("Unable to deliver command cancellation to its owning plugin")

    @classmethod
    async def get_sessions(cls, user_id: str | None = None) -> SessionList:
        """Get all active plugin sessions.

        Args:
            user_id: If provided (remote-hosted mode), only return sessions for this user.
        """
        if cls._registry is None:
            return SessionList(sessions={})
        sessions = await cls._registry.list_sessions(user_id=user_id)
        return SessionList(
            sessions={
                session_id: cls._session_details(session)
                for session_id, session in sessions.items()
            }
        )

    @classmethod
    async def get_catalog_for_project(cls, project_hash: str, user_id: str | None = None):
        """Capture current membership and known-empty evidence under one registry lock."""
        registry = cls._registry
        if registry is None:
            return None
        snapshot = await registry.get_catalog_snapshot(project_hash, user_id=user_id)
        return snapshot if cls._registry is registry else None

    @classmethod
    async def get_tools_for_project(
        cls,
        project_hash: str,
        user_id: str | None = None,
    ) -> list[Any]:
        """Retrieve tools registered for an active project hash."""
        if cls._registry is None:
            return []

        session_id = await cls._registry.get_session_id_by_hash(project_hash, user_id=user_id)
        if not session_id:
            return []

        session = await cls._registry.get_session(session_id)
        if not session:
            return []

        return list(session.tools.values())

    @classmethod
    async def has_tool_for_identity(
        cls,
        identity: _ConnectionReadIdentity,
        project_hash: str,
        user_id: str,
        names: tuple[str, ...],
    ) -> bool:
        """Authorize selected membership against the captured live connection generation."""
        lock, registry = cls._lock, cls._registry
        if lock is None or registry is None or identity.user_id != user_id:
            return False
        async with lock:
            if cls._registry is not registry:
                return False
            websocket = cls._connections.get(identity.session_id)
            if websocket is None:
                return False
            state = websocket.state
            if (
                id(websocket) != identity.socket_id
                or getattr(state, "plugin_generation", None) != identity.generation
                or getattr(state, "plugin_session_id", None) != identity.session_id
                or not getattr(state, "plugin_registered", False)
                or getattr(state, "user_id", None) != user_id
                or websocket.client_state != WebSocketState.CONNECTED
                or websocket.application_state != WebSocketState.CONNECTED
            ):
                return False
            # Command/read epochs concern observation sharing, not tool permission.
            allowed = await registry.has_tool_for_session(
                identity.session_id, project_hash, user_id, names
            )
            # configure is synchronous and may replace owners while the registry
            # lock acquisition awaited, even though this old Hub lock is held.
            return (
                allowed
                and cls._registry is registry
                and cls._lock is lock
                and cls._connections.get(identity.session_id) is websocket
                and getattr(state, "plugin_generation", None) == identity.generation
                and getattr(state, "user_id", None) == user_id
                and getattr(state, "plugin_registered", False)
                and getattr(state, "plugin_session_id", None) == identity.session_id
                and websocket.client_state == WebSocketState.CONNECTED
                and websocket.application_state == WebSocketState.CONNECTED
            )

    @classmethod
    async def capture_tool_identity(
        cls, session_id: str
    ) -> _ConnectionReadIdentity | Literal[False] | None:
        """None permits never-live shims; a lost required live capture denies access."""
        websocket = cls._connections.get(session_id)
        if websocket is None:
            return None
        registry, lock = cls._registry, cls._lock
        identity = await cls._read_identity(session_id)
        if (
            identity is None
            or identity.socket_id != id(websocket)
            or cls._registry is not registry
            or cls._lock is not lock
            or cls._connections.get(session_id) is not websocket
        ):
            return False
        return identity

    @classmethod
    async def get_tool_definition(
        cls,
        project_hash: str,
        tool_name: str,
        user_id: str | None = None,
    ) -> Any | None:
        """Retrieve a specific tool definition for an active project hash."""
        if cls._registry is None:
            return None

        session_id = await cls._registry.get_session_id_by_hash(project_hash, user_id=user_id)
        if not session_id:
            return None

        session = await cls._registry.get_session(session_id)
        if not session:
            return None

        return session.tools.get(tool_name)

    # ------------------------------------------------------------------
    # Internal helpers
    # ------------------------------------------------------------------
    async def _handle_register(self, websocket: WebSocket, payload: RegisterMessage) -> None:
        cls = type(self)
        resume_clock = (
            CommandResumeClock.capture(payload.resume_clock_unix_ms)
            if CLOCK_CAPABILITY in payload.capabilities and payload.resume_clock_unix_ms is not None
            else None
        )
        if CLOCK_CAPABILITY in payload.capabilities and resume_clock is None:
            await websocket.close(code=4400, reason="Command continuation clock sample missing")
            return
        registry = cls._registry
        lock = cls._lock
        if registry is None or lock is None:
            await websocket.close(code=1011)
            raise RuntimeError("PluginHub not configured")

        async with cls._authorized_socket_lock(websocket, lock):
            if cls._shutdown_requested or cls._registry is not registry:
                await websocket.close(code=1013, reason="Plugin server closing")
                return
            registered = getattr(websocket.state, "plugin_registered", False) or getattr(
                websocket.state, "plugin_registering", False
            )
            websocket.state.plugin_registering = True
        if registered:
            await websocket.close(code=4409, reason="Plugin already registered")
            return

        project_name = payload.project_name
        project_hash = payload.project_hash
        unity_version = payload.unity_version
        project_path = payload.project_path

        if not project_hash:
            await websocket.close(code=4400)
            raise ValueError("Plugin registration missing project_hash")

        # Get user_id from websocket state (set during API key validation)
        user_id = getattr(websocket.state, "user_id", None)

        session_id = str(uuid.uuid4())
        evicted_ws = None
        catalog_outcome = None
        catalog_scope = None
        async with cls._authorized_socket_lock(websocket, lock):
            # The registry and routing insertion form one transaction. There is
            # no cancellation point after register mutates its maps and before
            # this socket becomes discoverable by disconnect cleanup.
            if cls._shutdown_requested or cls._registry is not registry:
                await websocket.close(code=1013, reason="Plugin server unavailable")
                return
            try:

                def publish_registration(new_session, prospective):
                    if cls._registry is not registry or cls._lock is not lock:
                        raise RuntimeError("Plugin hub generation retired during registration")
                    lease = cls._socket_lease(websocket)
                    if lease is not None:
                        lease.check_now()
                    nonlocal catalog_outcome, catalog_scope
                    catalog_outcome = cls._publish_session_catalog(
                        new_session,
                        {},
                        prospective,
                        known=False,
                        generation=session_id,
                    )
                    catalog_scope = dict(
                        user_id=new_session.user_id,
                        project_hash=new_session.project_hash,
                        session_id=session_id,
                        catalog_revision=0,
                    )

                session, evicted_session_id = await registry.register(
                    session_id,
                    project_name,
                    project_hash,
                    unity_version,
                    project_path,
                    user_id=user_id,
                    editor_generation=payload.resume_generation,
                    _publish=publish_registration,
                )
            except ValueError:
                await websocket.close(code=4429, reason="Plugin session limit reached")
                return
            if cls._registry is not registry or cls._lock is not lock:
                await websocket.close(code=1013, reason="Plugin server closing")
                return
            # Clean up the evicted session's connection, ping loop, and pending commands
            # so they don't linger as orphans after a domain-reload reconnection race.
            if evicted_session_id:
                evicted_ws = cls._connections.pop(evicted_session_id, None)
                if evicted_ws is not None:
                    cls._discard_socket_state(evicted_ws)
                old_ping = cls._ping_tasks.pop(evicted_session_id, None)
                if old_ping and not old_ping.done():
                    old_ping.cancel()
                cls._last_pong.pop(evicted_session_id, None)
                cancelled_commands = []
                for command_id, entry in list(cls._pending.items()):
                    if entry.get("session_id") == evicted_session_id:
                        future = entry.get("future")
                        if future and not future.done():
                            future.set_exception(
                                PluginDisconnectedError(
                                    f"Unity plugin session {evicted_session_id} superseded by {session_id}"
                                )
                            )
                            cancelled_commands.append(command_id)
                        cls._pending.pop(command_id, None)
                if cancelled_commands:
                    logger.info(
                        "Evicted session %s: cancelled pending commands %s",
                        evicted_session_id,
                        cancelled_commands,
                    )
                logger.info(f"Evicted previous session {evicted_session_id} for same instance")

            cls._connections[session.session_id] = websocket
            websocket.state.plugin_registered = True
            websocket.state.plugin_session_id = session_id
            websocket.state.plugin_generation = str(uuid.uuid4())
            websocket.state.plugin_editor_state_publication = _EditorStatePublication(
                session.user_id,
                session.project_hash,
                session.session_id,
                websocket.state.plugin_generation,
            )
            websocket.state.plugin_command_epoch = 0
            websocket.state.plugin_state_read_epoch = 0
            accepted = cls.CAPABILITIES.intersection(payload.capabilities)
            native_generation = payload.arbitration_generation
            if ARBITRATION_CAPABILITY in accepted and not valid_generation(native_generation):
                accepted = accepted - {ARBITRATION_CAPABILITY}
            websocket.state.plugin_arbitration_generation = (
                native_generation if ARBITRATION_CAPABILITY in accepted else None
            )
            resume_generation = payload.resume_generation
            if RESUME_CAPABILITY in accepted and (
                ARBITRATION_CAPABILITY not in accepted or not valid_generation(resume_generation)
            ):
                accepted = accepted - {RESUME_CAPABILITY}
            if RESUME_CAPABILITY not in accepted:
                accepted = accepted - {ORIGIN_CAPABILITY, CLOCK_CAPABILITY}
            websocket.state.plugin_resume_clock = (
                resume_clock if CLOCK_CAPABILITY in accepted else None
            )
            before_accept = getattr(websocket.state, "plugin_before_accept", None)
            websocket.state.plugin_editor_state_clock = (
                EditorStateClock(resume_clock.editor_unix_ms, before_accept)
                if config.http_remote_hosted
                and CLOCK_CAPABILITY in accepted
                and resume_clock is not None
                and isinstance(before_accept, float)
                else None
            )
            websocket.state.plugin_resume_generation = (
                resume_generation if RESUME_CAPABILITY in accepted else None
            )
            if LARGE_RESULT_CAPABILITY not in accepted:
                accepted = accepted - {COMPRESSION_CAPABILITY}
            if "editor_state_v1" in accepted:
                if not cls._editor_states.register_session(session_id, user_id):
                    accepted = accepted - {"editor_state_v1"}
            websocket.state.plugin_features = frozenset(accepted)
            websocket.state.plugin_heartbeat_challenge = None
            cls._publish_editor_state(websocket, 0)
            # Initialize last pong time and start ping loop for this session
            cls._last_pong[session_id] = time.monotonic()
            # Cancel any existing ping task for this session (shouldn't happen, but be safe)
            old_task = cls._ping_tasks.pop(session_id, None)
            if old_task and not old_task.done():
                old_task.cancel()
            # Start the server-side ping loop
            ping_task = asyncio.create_task(cls._ping_loop(session_id, websocket))
            cls._ping_tasks[session_id] = ping_task

        try:
            response = RegisteredMessage(
                session_id=session_id,
                capabilities=sorted(accepted),
                arbitration_generation=websocket.state.plugin_arbitration_generation,
                resume_generation=websocket.state.plugin_resume_generation,
            )
            await websocket.send_json(response.model_dump())
        finally:
            # Eviction owns closure even if the replacement's ACK fails or is cancelled.
            if evicted_ws is not None:
                await cls._close_websocket(evicted_ws)

        # ACK I/O and evicted-socket cleanup can outlive this configured hub.
        if cls._registry is not registry or cls._lock is not lock:
            return
        await cls._notify_committed_catalog(catalog_outcome, catalog_scope)

        if user_id:
            logger.info(
                "Plugin registered: %r (%r) for user %r", project_name, project_hash, user_id
            )
        else:
            logger.info("Plugin registered: %r (%r)", project_name, project_hash)

    async def _handle_register_tools_frame(self, websocket: WebSocket, data: dict) -> None:
        correlation = None
        if TOOL_SETTINGS_CAPABILITY in getattr(websocket.state, "plugin_features", ()):
            try:
                correlation = ToolSettingsCorrelation.model_validate(data)
            except ValueError:
                await self._record_tool_diagnostic_failure(websocket, "metadata_invalid")
                await websocket.close(code=4400, reason="Invalid tool settings correlation")
                return
        try:
            payload = RegisterToolsMessage.model_validate(data)
        except ValidationError as error:
            # Only the location is authoritative. Never echo a rejected value,
            # validation message or an arbitrary field path into a receipt.
            rows = data.get("tools")
            invalid = []
            if isinstance(rows, list) and len(rows) <= 256:
                for detail in error.errors(
                    include_context=False, include_input=False, include_url=False
                ):
                    match detail["loc"]:
                        case ("tools", int(index), *_) if 0 <= index < len(rows):
                            row = rows[index]
                            name = (
                                safe_tool_name(row.get("name")) if isinstance(row, dict) else None
                            )
                            if name not in invalid:
                                invalid.append(name)
            offending = invalid[0] if invalid else None
            await self._record_tool_diagnostic_failure(websocket, "metadata_invalid", invalid)
            if correlation is None:
                raise
            await self._send_tool_settings_result(
                websocket, correlation, "rejected", reason="invalid_catalog", offending=offending
            )
            return
        await self._handle_register_tools(websocket, payload)

    async def _send_tool_settings_result(
        self, websocket, correlation, status, *, committed=None, reason=None, offending=None
    ) -> None:
        cls = type(self)
        if cls._lock is None or cls._registry is None:
            return
        async with cls._lock:
            session_id = getattr(websocket.state, "plugin_session_id", None)
            if cls._connections.get(session_id) is not websocket:
                return
            session = await cls._registry.get_session(session_id)
            if session is None:
                return
            revision, count = committed or (session.tools_revision, len(session.tools))
            result = ToolSettingsResult(
                **correlation.model_dump(),
                session_id=session_id,
                status=status,
                catalog_revision=revision,
                enabled_tool_count=count,
                reason=reason,
                message=catalog_error_message(offending) if offending else None,
            )
        try:
            await websocket.send_json(result.model_dump(exclude_none=True))
        except Exception as error:
            # Publication already committed, or this is a refusal. Neither is undone by a lost receipt.
            logger.warning("Tool settings receipt send failed (%s)", type(error).__name__)

    async def _handle_register_tools(
        self, websocket: WebSocket, payload: RegisterToolsMessage
    ) -> None:
        cls = type(self)
        registry = cls._registry
        lock = cls._lock
        if registry is None or lock is None:
            return

        correlation = None
        if TOOL_SETTINGS_CAPABILITY in getattr(websocket.state, "plugin_features", ()):
            correlation = ToolSettingsCorrelation.model_validate(payload.model_dump())
        excluded_receipt_fields = (
            {"settings_epoch", "desired_revision"} if correlation is None else None
        )
        if (
            len(payload.model_dump_json(exclude=excluded_receipt_fields).encode("utf-8"))
            > 512 * 1024
        ):
            await self._record_tool_diagnostic_failure(websocket, "diagnostic_limit")
            if correlation is not None:
                await self._send_tool_settings_result(
                    websocket, correlation, "rejected", reason="invalid_catalog"
                )
                return
            await websocket.close(code=4400, reason="Tool registration exceeds size limit")
            return

        from services.custom_tool_service import CustomToolService, InvalidToolDeclaration

        diagnostic_service = CustomToolService._instance
        before_attempt = diagnostic_service._diagnostic_sequence if diagnostic_service else 0
        outcome = None
        scope = None
        committed = None
        try:
            async with cls._authorized_socket_lock(websocket, lock):
                session_id = next(
                    (sid for sid, ws in cls._connections.items() if ws is websocket), None
                )
                if not session_id:
                    logger.warning("Received register_tools from unknown connection")
                    return

                def publish(session, prepared):
                    if cls._registry is not registry or cls._lock is not lock:
                        raise RuntimeError("Plugin hub generation retired during tool registration")
                    lease = cls._socket_lease(websocket)
                    if lease is not None:
                        lease.check_now()
                    nonlocal outcome, scope, committed
                    outcome = cls._publish_session_catalog(
                        session,
                        prepared,
                        registry._sessions,
                        generation=session.session_id,
                    )
                    revision = session.tools_revision + int(
                        not session.tools_known or session.tools != prepared
                    )
                    committed = (revision, len(prepared))
                    scope = dict(
                        user_id=session.user_id,
                        project_hash=session.project_hash,
                        session_id=session.session_id,
                        catalog_revision=revision,
                    )

                await registry.register_tools_for_session(
                    session_id,
                    payload.tools,
                    _publish=publish,
                    **(
                        {"_settings": (correlation.settings_epoch, correlation.desired_revision)}
                        if correlation is not None
                        else {}
                    ),
                )
        except Exception as error:
            if cls._registry is not registry or cls._lock is not lock:
                return
            names = [tool.name for tool in payload.tools[:256]]
            reason_code = (
                "duplicate_name" if len(set(names)) != len(names) else "publication_failed"
            )
            await self._record_tool_diagnostic_failure(
                websocket, reason_code, names, before_attempt
            )
            if correlation is None:
                raise
            reason = str(error) if isinstance(error, ToolSettingsConflict) else "publication_failed"
            await self._send_tool_settings_result(
                websocket,
                correlation,
                "rejected",
                reason=reason,
                offending=error.tool_name if isinstance(error, InvalidToolDeclaration) else None,
            )
            return
        if correlation is not None:
            await self._send_tool_settings_result(
                websocket, correlation, "applied", committed=committed
            )
        # A receipt send may suspend while shutdown replaces notification owners.
        if cls._registry is not registry or cls._lock is not lock:
            return
        try:
            await cls._notify_committed_catalog(outcome, scope)
        except Exception as error:
            logger.warning("Committed catalog notification failed (%s)", type(error).__name__)

    @classmethod
    def _publish_session_catalog(
        cls, session, tools, sessions, *, known=True, generation=None, withdraw=False
    ):
        """Synchronous callback under Hub -> registry locks; never reacquire either."""
        from services.custom_tool_service import CustomToolService

        service = CustomToolService._instance
        if service is None or cls._mcp is None or service._mcp is not cls._mcp:
            return {
                "changed": session.tools != tools or session.tools_known != known,
                "global_component_changed": False,
            }
        return service.replace_project_catalog(
            session.project_hash,
            list(tools.values()),
            kind="http",
            generation=generation,
            user_id=session.user_id,
            publish_global=not config.http_remote_hosted,
            known=known,
            withdraw=withdraw,
        )

    @classmethod
    async def _notify_committed_catalog(cls, outcome, scope):
        if not outcome or not outcome.get("changed"):
            return
        if not config.http_remote_hosted and outcome.get("global_component_changed"):
            await cls._notify_mcp_tool_list_changed()
        else:
            await cls._notify_mcp_tool_list_changed(**scope)

    @classmethod
    async def _unregister_catalog(cls, registry, session_id):
        """Caller owns the Hub lock; registry calls publication synchronously."""
        outcome = None
        scope = None

        def publish(session, remaining):
            nonlocal outcome, scope
            if cls._registry is not registry:
                return
            outcome = cls._publish_session_catalog(
                session, {}, remaining, known=False, withdraw=True
            )
            scope = dict(
                user_id=session.user_id,
                project_hash=session.project_hash,
                session_id=session.session_id,
                catalog_revision=session.tools_revision + 1,
            )

        await registry.unregister(session_id, _publish=publish)
        return outcome, scope

    @classmethod
    async def _notify_mcp_tool_list_changed(
        cls, *, user_id=None, project_hash=None, session_id=None, catalog_revision=None
    ) -> None:
        """Queue ``tools/list_changed`` for each connected MCP client.

        Catalog publication changes availability without changing client selection.
        Existing clients must re-fetch their final, filtered tool inventory.
        """
        # Legacy connections have no trusted tenant/project routing metadata.
        # Keep this process-global invalidation local. The trusted arguments
        # remain available for the separately owned scoped modern publisher.
        if not config.http_remote_hosted:
            cls._catalog_notifications.publish(_active_mcp_sessions)
        subscriptions = getattr(cls._mcp, "_catalog_subscriptions", None)
        if subscriptions is not None:
            subscriptions.publish(
                user_id=user_id,
                project_hash=project_hash,
                session_id=session_id,
                catalog_revision=catalog_revision,
            )

    @classmethod
    def _publish_editor_state(cls, websocket: WebSocket, revision: int) -> None:
        """The caller holds the Hub lock; queue no snapshot or payload identity."""
        scope = getattr(websocket.state, "plugin_editor_state_publication", None)
        subscriptions = getattr(cls._mcp, "_catalog_subscriptions", None)
        if isinstance(scope, _EditorStatePublication) and subscriptions is not None:
            subscriptions.publish_editor_state(
                user_id=scope.user_id,
                project_hash=scope.project_hash,
                session_id=scope.session_id,
                generation=scope.generation,
                revision=revision,
            )

    async def _handle_editor_state(self, websocket: WebSocket, data: dict[str, Any]) -> None:
        cls = type(self)
        lock = cls._lock
        if lock is None or not cls._supports(websocket, "editor_state_v1"):
            return
        session_id = getattr(websocket.state, "plugin_session_id", None)
        registry = cls._registry
        if registry is None:
            return
        session = await registry.get_session(session_id)
        async with cls._authorized_socket_lock(websocket, lock):
            if cls._connections.get(session_id) is not websocket or registry is None:
                return
            if (
                cls._registry is not registry
                or cls._lock is not lock
                or cls._connections.get(session_id) is not websocket
                or session is None
                or session.user_id != getattr(websocket.state, "user_id", None)
            ):
                return
            lease = cls._socket_lease(websocket)
            if lease is not None:
                lease.check_now()
            before = cls._editor_states.change_token(session_id)
            cls._editor_states.accept(session_id, data)
            after = cls._editor_states.change_token(session_id)
            if after is not None and after != before:
                cls._publish_editor_state(websocket, after)

    @classmethod
    def _claim_result_work(
        cls,
        websocket: WebSocket,
        command_id: str,
        *,
        large: bool,
        raw_charge: int = 0,
        small_payload: dict[str, Any] | None = None,
    ) -> _ResultWork | None:
        """Claim one pending reply under the Hub lock, before any worker can queue."""
        entry = cls._pending.get(command_id)
        generation = getattr(websocket.state, "plugin_generation", None)
        if (
            entry is None
            or entry["future"].done()
            or cls._connections.get(entry["session_id"]) is not websocket
            or entry.get("result_socket", websocket) is not websocket
            or entry.get("result_generation", generation) != generation
            or entry.get("result_work") is not None
            or cls._lock is None
        ):
            return None
        owner = ResponseOwner()
        charge = cls.MAX_RESULT_RETAINED_BYTES
        scope = _ingress_scope.get()
        ingress = scope.work if scope is not None else None
        if (
            ingress is not None
            and ingress.websocket is websocket
            and not ingress.graph_owner.released
        ):
            pending = ingress.pending.get(command_id)
            if (
                not cls._ingress_work_current(ingress)
                or pending is None
                or not pending.matches(entry)
            ):
                return None
            charge = ingress.max_retained_bytes
        else:
            ingress = None
        control = entry.get("control_reserve") is True
        ceiling = (
            min(cls.MAX_RESULT_RETAINED_BYTES, cls.MAX_CONTROL_RESULT_BYTES)
            if control
            else cls.MAX_RESULT_RETAINED_BYTES
        )
        charge = min(charge, ceiling)
        background = scope is not None and scope.background_results
        if background:
            # Preserve the same ordinary/reserved partition as command admission.
            # Detached work still counts in its partition after its waiter exits.
            active = tuple(
                work
                for work in cls._result_tasks.values()
                if (work.entry.get("control_reserve") is True) == control
            )
            maximum, per_user, per_session = (
                (cls.MAX_CONTROL_COMMANDS, cls.MAX_CONTROL_PER_USER, cls.MAX_CONTROL_PER_SESSION)
                if control
                else (
                    cls.MAX_PENDING_COMMANDS,
                    cls.MAX_PENDING_PER_USER,
                    cls.MAX_PENDING_PER_SESSION,
                )
            )
            if (
                len(active) >= maximum
                or sum(w.entry.get("user_id") == entry.get("user_id") for w in active) >= per_user
                or sum(w.entry["session_id"] == entry["session_id"] for w in active) >= per_session
            ):
                _reject_result(entry, "result_capacity")
                return None
        if (large or background) and ingress is None:
            # Reserve the bounded graph ceiling before traversal/allocation. The
            # two shared response workers therefore cannot build an unbounded queue.
            charge = min(charge, cls._available_result_capacity(entry))
            if charge <= 0:
                _reject_result(entry, "result_capacity")
                return None
            # The existing small-result path already measures on the loop. Use
            # its exact charge before detaching, instead of occupying the large
            # graph ceiling for every tiny reply while a journal write is held.
            reserved = charge
            if background and not large and small_payload is not None:
                measured = response_size(
                    small_payload,
                    max_bytes=cls.MAX_RESULT_BYTES,
                    max_depth=cls.MAX_RESULT_DEPTH,
                    max_nodes=cls.MAX_RESULT_NODES,
                    max_retained=charge,
                )
                if measured is None:
                    _reject_result(
                        entry,
                        "result_capacity"
                        if charge < cls.MAX_RESULT_RETAINED_BYTES
                        else "result_payload_limit",
                    )
                    return None
                reserved = measured
            elif background and large and not raw_charge and charge < ceiling:
                # A decoded direct frame has no ingress owner to bound its graph.
                # Do not park that graph behind a smaller reservation than the
                # unmeasured worker ceiling.
                _reject_result(entry, "result_capacity")
                return None
            ledger = cls._retained_results
            key = "worker:" + str(uuid.uuid4())
            ledger[key] = {
                "bytes": reserved + raw_charge,
                "user_id": entry.get("user_id"),
                "session_id": entry["session_id"],
            }
            owner.entries.append((ledger, key))
        work = _ResultWork(
            command_id,
            entry,
            _PendingResult.capture(entry),
            generation,
            cls._lock,
            owner,
            charge,
            cls._socket_lease(websocket),
            ingress,
        )
        if entry.get("control_owner") is not None:
            owner.on_release.append(entry["control_owner"].retain())
        entry["result_work"] = work
        return work

    def _start_result_task(self, websocket, work, operation) -> None:
        """Handoff only claimed/charged work; duplicates never create a task."""
        cls = type(self)
        receipt = work.entry.get("receipt_owner")
        pin = None
        try:
            pin = receipt.acquire_worker() if receipt is not None else None
            if work.entry.get("progress_owner") is not None:
                work.entry["progress_owner"].close()
            if work.ingress is not None:
                # Dispatch still owns the raw frame. Move only its decoded graph
                # so frame cleanup cannot release a running result's reservation.
                work.owner.adopt(work.ingress.graph_owner)

            async def run():
                nonlocal operation
                token = _ingress_scope.set(None)
                try:
                    pending = operation()
                    operation = None
                    await pending
                except ReceiptUnavailable:
                    await self._fail_result_persistence(websocket, work)
                except Exception as error:
                    logger.error("Error handling plugin result (%s)", type(error).__name__)
                finally:
                    _ingress_scope.reset(token)

            def finished(task):
                # A task cancelled before its first instruction never enters a
                # coroutine finally. Actual completion owns every release here.
                cls._result_tasks.pop(task)
                work.owner.release()
                if work.entry.get("result_work") is work:
                    work.entry.pop("result_work")
                if pin is not None:
                    pin.close()
                if not task.cancelled():
                    task.exception()

            coroutine = run()
            try:
                task = asyncio.create_task(coroutine)
            except BaseException:
                coroutine.close()
                raise
            cls._result_tasks[task] = work
            task.add_done_callback(finished)
        except BaseException:
            if pin is not None:
                pin.close()
            raise

    async def _fail_result_persistence(self, websocket, work) -> None:
        cls = type(self)
        entry = work.entry
        command_id = work.command_id
        async with cls._authorized_socket_lock(websocket, work.lock):
            if not cls._result_work_current(websocket, command_id, work):
                return
            receipt = entry.get("receipt_owner")
            if receipt is not None:
                receipt.mark_unknown()
            entry["future"].set_result(
                command_outcome_unknown(
                    entry.get("command_type", "Unity command"),
                    "command result persistence failed",
                    session_id=entry["session_id"],
                    command_id=command_id,
                    phase="result_delivery",
                    cause="result_persistence_failed",
                )
            )

    @classmethod
    def _result_work_current(cls, websocket: WebSocket, command_id: str, work: _ResultWork) -> bool:
        return (
            cls._lock is work.lock
            and work.pending.matches(cls._pending.get(command_id))
            and work.entry.get("result_work") is work
            and not work.entry["future"].done()
            and (
                work.entry.get("result_deadline") is None
                or asyncio.get_running_loop().time() < work.entry["result_deadline"]
            )
            and cls._connections.get(work.entry["session_id"]) is websocket
            and getattr(websocket.state, "plugin_generation", None) == work.generation
            and cls._socket_lease(websocket) is work.credential
        )

    @classmethod
    def _decode_large_result(
        cls, completed: CompletedLargeResult, max_retained_bytes: int
    ) -> CommandResultMessage:
        return decode_large_result(
            completed,
            max_retained_bytes,
            max_bytes=cls.MAX_RAW_MESSAGE_BYTES,
            max_depth=cls.MAX_RESULT_DEPTH,
            max_nodes=cls.MAX_RESULT_NODES,
            max_retained=cls.MAX_RESULT_RETAINED_BYTES,
        )

    @classmethod
    def _decode_large_result_outcome(
        cls, completed: CompletedLargeResult, max_retained_bytes: int
    ) -> CommandResultMessage | _LargeResultFailure:
        # An executor can publish an exception before dropping its traceback.
        # Contain expected failures here so completion callbacks cannot retain
        # rejected buffers after the loop releases their byte reservation.
        try:
            return cls._decode_large_result(completed, max_retained_bytes)
        except LargeResultProtocolError as error:
            return _LargeResultFailure(error.reason, completed.command_id)
        except ValidationError:
            # The inner type and id matched the complete negotiated transfer.
            return _LargeResultFailure("invalid_command_result", completed.command_id)
        except (ValueError, RecursionError):
            return _LargeResultFailure("invalid_result_envelope", completed.command_id)

    async def _handle_large_result(
        self, websocket: WebSocket, data: bytes | dict[str, Any]
    ) -> None:
        cls = type(self)
        if not cls._supports(websocket, LARGE_RESULT_CAPABILITY):
            await websocket.close(code=4400, reason="Large results were not negotiated")
            return
        lock, assembler = cls._lock, cls._large_results
        generation = getattr(websocket.state, "plugin_generation", None)
        if lock is None or assembler is None or not isinstance(generation, str):
            return
        completed = None
        command_id = None
        work = None
        chunk = None
        inflation_owner = ResponseOwner()
        inflation_charge = None
        close_invalid = False
        try:
            async with cls._authorized_socket_lock(websocket, lock):
                cls._expire_large_results()
                if isinstance(data, dict):
                    start = ResultStartMessage(**data)
                    if start.encoding == "gzip" and not cls._supports(
                        websocket, COMPRESSION_CAPABILITY
                    ):
                        raise LargeResultProtocolError("compression_not_negotiated", start.id)
                    entry = cls._pending.get(start.id)
                    deadline = entry.get("result_deadline") if entry is not None else None
                    # Convert clock domains once. The peer cannot extend the command
                    # by advertising a timeout or by continuing to send chunks.
                    remaining = (
                        max(0.0, deadline - asyncio.get_running_loop().time())
                        if deadline is not None
                        else None
                    )
                    admitted = assembler.begin(
                        generation,
                        start.id,
                        start.total_bytes,
                        start.chunk_count,
                        encoding=start.encoding,
                        decoded_bytes=start.decoded_bytes,
                        timeout_seconds=remaining,
                    )
                    if admitted:
                        entry["transfer_pending"] = _PendingResult.capture(entry)
                    return
                chunk = assembler.prepare_chunk(generation, data)
                if chunk is None:
                    return
                pending = _PendingResult.capture(cls._pending[chunk.command_id])
                if chunk.compressed:
                    # A physical inflater survives socket retirement. Transfer its
                    # charge to the persistent ledger before leaving the Hub lock.
                    inflation_charge = cls._raw_results.pop((generation, chunk.command_id))
                    ledger, key = cls._retained_results, "inflate:" + str(uuid.uuid4())
                    ledger[key] = inflation_charge
                    inflation_owner.entries.append((ledger, key))
            valid = await response_work(chunk.process, large=chunk.compressed)
            async with cls._authorized_socket_lock(websocket, lock):
                if (
                    cls._lock is not lock
                    or not pending.matches(cls._pending.get(chunk.command_id))
                    or not cls._transfer_pending(generation, chunk.command_id)
                ):
                    assembler.discard(generation, chunk.command_id)
                    return
                if inflation_charge is not None:
                    cls._raw_results[generation, chunk.command_id] = inflation_charge
                    inflation_owner.release()
                completed = assembler.complete_chunk(chunk, valid)
                assembler.release_chunk(chunk)
                chunk = None
                if completed is None:
                    return
                command_id = completed.command_id
                reservation = cls._raw_results.get((generation, command_id))
                entry = cls._pending.get(command_id)
                transfer = entry.get("transfer_pending") if entry is not None else None
                if reservation is None or transfer is None or not transfer.matches(entry):
                    return
                work = cls._claim_result_work(
                    websocket, command_id, large=True, raw_charge=reservation["bytes"]
                )
                if work is None:
                    return
                # Move the raw reservation to the worker owner before detaching
                # the assembler. Cancel/disconnect may now discard its transfer
                # without returning capacity that a running worker still owns.
                assembler.discard(generation, command_id)
            scope = _ingress_scope.get()
            if scope is not None and scope.background_results:
                self._start_result_task(
                    websocket,
                    work,
                    lambda completed=completed, work=work: self._finish_large_result(
                        websocket, completed, work
                    ),
                )
                work = None
                return
            pending = self._finish_large_result(websocket, completed, work)
            completed = None
            await pending
        except ReceiptUnavailable:
            if work is not None:
                await self._fail_result_persistence(websocket, work)
        except LargeResultProtocolError as exc:
            if exc.reason in {
                "result_capacity",
                "result_transfer_timeout",
            }:
                async with cls._authorized_socket_lock(websocket, lock):
                    current = (
                        cls._result_work_current(websocket, exc.command_id, work)
                        if work is not None
                        else cls._lock is lock and cls._transfer_pending(generation, exc.command_id)
                    )
                    if current:
                        _reject_result(cls._pending[exc.command_id], exc.reason)
                return
            close_invalid = work is None or cls._result_work_current(websocket, command_id, work)
        except (ValueError, RecursionError):
            close_invalid = work is None or cls._result_work_current(websocket, command_id, work)
        finally:
            if chunk is not None:
                assembler.discard(generation, chunk.command_id)
                assembler.release_chunk(chunk)
                chunk = None
            inflation_owner.release()
            if command_id is not None:
                assembler.discard(generation, command_id)
            if work is not None:
                work.owner.release()
                if work.entry.get("result_work") is work:
                    work.entry.pop("result_work")
            if close_invalid:
                completed = start = data = None
        if close_invalid:
            # Closing can suspend. Release rejected payloads and decoder tracebacks first.
            await websocket.close(code=4400, reason="Invalid large result transfer")

    async def _finish_large_result(self, websocket, completed, work) -> None:
        cls = type(self)
        command_id = completed.command_id
        payload = await response_work(
            lambda: cls._decode_large_result_outcome(completed, work.max_retained_bytes),
            large=True,
        )
        completed = None
        if isinstance(payload, _LargeResultFailure):
            async with cls._authorized_socket_lock(websocket, work.lock):
                if not cls._result_work_current(websocket, command_id, work):
                    return
                if payload.reason == "invalid_command_result":
                    work.entry["future"].set_exception(RuntimeError(payload.reason))
                    return
                if payload.reason in {"result_capacity", "result_transfer_timeout"}:
                    _reject_result(work.entry, payload.reason)
                    return
                if payload.reason == "result_payload_limit":
                    _reject_result(work.entry, payload.reason)
            # The worker has settled and every caller has handed off its raw
            # payload reference. Close may suspend; do not retain its charge.
            # Keep result_work claimed until final settlement to reject duplicates.
            work.owner.release()
            await websocket.close(code=4400, reason="Invalid large result transfer")
            return
        await self._handle_command_result(websocket, payload, _work=work)

    async def _handle_command_progress(self, websocket: WebSocket, data: dict[str, Any]) -> None:
        """Drop invalid/late optional observations without changing command state."""
        cls = type(self)
        command_id = data.get("id")
        lock = cls._lock
        if type(command_id) is not str or len(command_id) > 36 or lock is None:
            return
        async with lock:
            entry = cls._pending.get(command_id)
            if (
                entry is None
                or entry.get("progress_owner") is None
                or entry["future"].done()
                or cls._connections.get(entry["session_id"]) is not websocket
                or not getattr(websocket.state, "plugin_registered", False)
                or getattr(websocket.state, "plugin_session_id", None) != entry["session_id"]
                or getattr(websocket.state, "plugin_generation", None)
                != entry["progress_generation"]
                or getattr(websocket.state, "user_id", None) != entry["user_id"]
                or not cls._supports(websocket, PROGRESS_CAPABILITY)
            ):
                return
            frames = entry["progress_frames"]
            if frames >= MAX_PROGRESS_FRAMES:
                return
            entry["progress_frames"] = frames + 1
            progress = entry["progress_owner"]
        if (
            response_size(
                # response_size charges decoded objects/copies, not only wire
                # bytes. Keep a fixed working bound large enough for this 512-byte graph.
                data,
                max_bytes=MAX_PROGRESS_BYTES,
                max_depth=2,
                max_nodes=16,
                max_retained=16 * 1024,
            )
            is None
        ):
            return
        try:
            message = CommandProgressMessage.model_validate(data)
        except ValidationError:
            return
        # A single sender rechecks the captured fresh authority before every SDK
        # notification. No SDK call, journal I/O or Future settlement under Hub lock.
        progress.offer(
            CommandProgressUpdate(message.completed, message.total, message.stage),
            source=entry["progress_source"],
        )

    async def _reject_invalid_result(self, websocket, command_id, candidate) -> None:
        cls = type(self)
        lock = cls._lock
        if lock is None:
            return
        async with cls._authorized_socket_lock(websocket, lock):
            entry = cls._pending.get(command_id)
            if cls._lock is not lock or not candidate.matches(entry):
                return
            work = cls._claim_result_work(websocket, command_id, large=False)
            if work is None:
                return
            try:
                if cls._result_work_current(websocket, command_id, work):
                    # This settles the wait without recording an observed native
                    # result or entering a disconnect/replay continuation.
                    entry["future"].set_exception(RuntimeError("invalid_command_result"))
            finally:
                work.owner.release()
                entry.pop("result_work")

    async def _handle_command_result(
        self,
        websocket: WebSocket,
        payload: CommandResultMessage,
        *,
        _work: _ResultWork | None = None,
        _candidate: _PendingResult | None = None,
    ) -> None:
        cls = type(self)
        lock = cls._lock
        if lock is None:
            return
        async with cls._authorized_socket_lock(websocket, lock):
            if _candidate is not None and not _candidate.matches(cls._pending.get(payload.id)):
                return
            work = _work or cls._claim_result_work(
                websocket,
                payload.id,
                large=needs_response_worker(payload.result),
                small_payload=payload.result,
            )
            if work is None:
                return
        handed_off = False
        try:
            scope = _ingress_scope.get()
            if _work is None and scope is not None and scope.background_results:
                self._start_result_task(
                    websocket, work, lambda: self._deliver_command_result(websocket, payload, work)
                )
                handed_off = True
                return
            await self._deliver_command_result(websocket, payload, work)
        except ReceiptUnavailable:
            await self._fail_result_persistence(websocket, work)
        finally:
            if _work is None and not handed_off:
                # response_work only unwinds after its actual worker exits, even
                # when receive/caller cancellation is repeated while it runs.
                work.owner.release()
                if work.entry.get("result_work") is work:
                    work.entry.pop("result_work")

    async def _deliver_command_result(
        self, websocket: WebSocket, payload: CommandResultMessage, work: _ResultWork
    ) -> None:
        cls = type(self)
        lock = work.lock
        command_id = payload.id
        result = payload.result

        if not command_id:
            logger.warning("Command result missing id")
            return

        async with cls._authorized_socket_lock(websocket, lock):
            if not cls._result_work_current(websocket, command_id, work):
                return
            entry = work.entry
            future = entry["future"]
            if entry.get("progress_owner") is not None:
                entry["progress_owner"].detach(entry["progress_source"])
            resume = entry.get("resume")
            # Unwrapping changes resume state. Stage it until the nested
            # arbitration proof has also validated and the owner is still current.
            validated_resume = replace(resume) if resume is not None else None
            try:
                if validated_resume is not None:
                    result = validated_resume.unwrap(result)
                reply = decode_native_reply(result, entry.get("arbitration"))
                if validated_resume is not None:
                    validated_resume.validate_reply(reply)
                    reply = validated_resume.normalize_reply(entry["command_type"], reply)
            except ValueError:
                future.set_exception(RuntimeError("invalid_native_arbitration_response"))
                return
            except RuntimeError as error:
                future.set_exception(error.with_traceback(None))
                return
            receipt = entry.get("receipt_owner")
        if receipt is not None:
            # A bound, validated native reply is an observation. Journal I/O
            # stays outside the Hub lock and completion checks its original owner.
            await receipt.observe_async(
                kind="http",
                attempt_id=command_id,
                session_id=entry["session_id"],
                generation=work.generation,
                dispatched=True,
                observed=True,
                cause="observed",
                not_started=reply.not_started,
            )
        close_offender = False
        if receipt is not None or validated_resume is not None or reply.not_started:
            async with cls._authorized_socket_lock(websocket, lock):
                if not cls._result_work_current(websocket, command_id, work):
                    return
                if validated_resume is not None:
                    resume.state, resume.action = validated_resume.state, validated_resume.action
                if reply.not_started:
                    future.set_exception(
                        NativeNotStarted(
                            reply,
                            transport_generation=getattr(websocket.state, "plugin_generation", ""),
                            params=entry["arbitration_params"],
                        )
                    )
                    return
        result = reply.payload
        charge = await response_work(
            lambda: response_size(
                result,
                max_bytes=cls.MAX_RESULT_BYTES,
                max_depth=cls.MAX_RESULT_DEPTH,
                max_nodes=cls.MAX_RESULT_NODES,
                max_retained=work.max_retained_bytes,
            ),
            large=needs_response_worker(result),
        )
        async with cls._authorized_socket_lock(websocket, lock):
            if not cls._result_work_current(websocket, command_id, work):
                return
            # Replace the conservative worker charge with the measured result
            # atomically, after the actual worker has stopped using its graph.
            work.owner.release()
            # Only this frame's bound, started and completed reply proves execution when
            # result delivery fails. Earlier ingress refusals never reach this point.
            if (
                validated_resume is not None
                and validated_resume.state == "completed"
                and entry.get("arbitration") is not None
            ):
                entry["completed_result_verified"] = True
            if charge is None:
                if work.max_retained_bytes < cls.MAX_RESULT_RETAINED_BYTES:
                    _reject_result(entry, "result_capacity", observed=True)
                    return
                _reject_result(entry, "result_payload_limit", observed=True)
                count = getattr(websocket.state, "result_limit_violations", 0)
                count = count if isinstance(count, int) else 0
                websocket.state.result_limit_violations = count + 1
                close_offender = count >= 1
            else:
                if work.ingress is not None:
                    # The frame graph and result share the same objects. Hand
                    # its reservation to the measured delivery atomically; the
                    # raw-frame owner remains charged until dispatch drops it.
                    work.ingress.graph_owner.release()
                user_id = entry.get("user_id")
                if not cls._has_result_capacity(entry, charge):
                    _reject_result(entry, "result_capacity", observed=True)
                    return
                result_ledger = entry.get("result_ledger", cls._retained_results)
                if result_ledger is not cls._retained_results:
                    _reject_result(entry, "result_capacity", observed=True)
                    return
                result_ledger[command_id] = {
                    "bytes": charge,
                    "user_id": user_id,
                    "session_id": entry["session_id"],
                }
                owner = entry.get("response_owner")
                control_owner = entry.get("control_owner")
                if owner is not None:
                    if owner.released:
                        result_ledger.pop(command_id, None)
                        _reject_result(entry, "result_capacity", observed=True)
                        return
                    owner.entries.append((result_ledger, command_id))
                    if control_owner is not None:
                        owner.on_release.append(control_owner.retain())

                    def reserve_copy(
                        copy_owner,
                        source_id=command_id,
                        reservation=result_ledger[command_id],
                        ledger=result_ledger,
                        control_owner=control_owner,
                    ):
                        copy_charge = copy_owner.requested_copy_bytes
                        copy_charge = reservation["bytes"] if copy_charge is None else copy_charge
                        # Synchronous on the same owner loop: admission and
                        # insertion cannot interleave with another producer.
                        if (
                            ledger is not cls._retained_results
                            or ledger.get(source_id) is not reservation
                            or not 0 <= copy_charge <= reservation["bytes"]
                            or not cls._has_result_capacity(reservation, copy_charge)
                        ):
                            return False
                        copy_id = "copy:" + str(uuid.uuid4())
                        ledger[copy_id] = {**reservation, "bytes": copy_charge}
                        copy_owner.entries.append((ledger, copy_id))
                        copy_owner.copy_reservations.append(reserve_copy)
                        if control_owner is not None:
                            copy_owner.on_release.append(control_owner.retain())
                        return True

                    owner.copy_reservations.append(reserve_copy)
                future.set_result(result)
        if close_offender:
            await asyncio.wait_for(
                websocket.close(code=1009, reason="Repeated plugin result limit violation"),
                cls.CLOSE_TIMEOUT,
            )

    async def _handle_pong(self, websocket: WebSocket, payload: PongMessage) -> None:
        cls = type(self)
        registry = cls._registry
        lock = cls._lock
        if registry is None or lock is None:
            return
        session_id = payload.session_id
        if session_id:
            async with cls._authorized_socket_lock(websocket, lock):
                if cls._connections.get(session_id) is not websocket:
                    return
                if cls._supports(websocket, HEARTBEAT_CAPABILITY):
                    challenge = websocket.state.plugin_heartbeat_challenge
                    if challenge is None or payload.challenge != challenge:
                        return
                    websocket.state.plugin_heartbeat_challenge = None
                cls._last_pong[session_id] = time.monotonic()
                await registry.touch(session_id)

    async def _handle_heartbeat_ping(self, websocket: WebSocket, payload: PingMessage) -> None:
        cls = type(self)
        lock = cls._lock
        if lock is None or payload.challenge is None:
            return
        async with cls._authorized_socket_lock(websocket, lock):
            session_id = getattr(websocket.state, "plugin_session_id", None)
            if cls._connections.get(session_id) is not websocket or not cls._supports(
                websocket, HEARTBEAT_CAPABILITY
            ):
                return
        await cls._send_heartbeat(websocket, {"type": "pong", "challenge": payload.challenge})

    @classmethod
    async def _send_heartbeat(cls, websocket: WebSocket, message: dict[str, Any]) -> None:
        # On Python 3.11 wait_for can lose owner cancellation when its child
        # finishes on the same turn. Keep the timed write in the retiring task.
        async with asyncio.timeout(cls.PING_TIMEOUT):
            await websocket.send_json(message)

    @classmethod
    async def _ping_loop(cls, session_id: str, websocket: WebSocket) -> None:
        """Server-initiated ping loop to detect dead connections.

        Sends periodic pings to the Unity client. If no pong is received within
        PING_TIMEOUT seconds, the connection is considered dead and closed.
        This helps detect connections that die silently (e.g., Windows OSError 64).
        """
        logger.debug(f"[Ping] Starting ping loop for session {session_id}")
        challenge_sent_at = None
        try:
            while True:
                await asyncio.sleep(cls.PING_INTERVAL)

                lock = cls._lock
                if lock is None:
                    break
                async with lock:
                    cls._expire_large_results()
                    if cls._connections.get(session_id) is not websocket:
                        logger.debug(
                            f"[Ping] Session {session_id} no longer in connections, stopping ping loop"
                        )
                        break
                    timeout_origin = cls._last_pong.get(session_id, 0)
                    registry = cls._registry
                    challenge = None
                    if cls._supports(websocket, HEARTBEAT_CAPABILITY):
                        challenge = websocket.state.plugin_heartbeat_challenge
                        if challenge is None:
                            challenge = uuid.uuid4().hex
                            websocket.state.plugin_heartbeat_challenge = challenge
                            challenge_sent_at = None
                        timeout_origin = challenge_sent_at

                if (
                    timeout_origin is not None
                    and time.monotonic() - timeout_origin > cls.PING_TIMEOUT
                ):
                    logger.warning(
                        f"[Ping] Session {session_id} stale: no heartbeat response "
                        f"(timeout={cls.PING_TIMEOUT}s). Closing connection."
                    )
                    await cls._evict_connection(
                        session_id, "heartbeat_timeout", _expected=(registry, websocket)
                    )
                    break

                # Send a ping to the client
                try:
                    ping_msg = PingMessage(challenge=challenge)
                    await cls._send_heartbeat(websocket, ping_msg.model_dump())
                    if challenge is not None and challenge_sent_at is None:
                        challenge_sent_at = time.monotonic()
                    logger.debug(f"[Ping] Sent ping to session {session_id}")
                except Exception as send_ex:
                    # Send failed - connection is dead
                    logger.warning(
                        f"[Ping] Failed to send ping to session {session_id}: {send_ex}. "
                        "Connection likely dead."
                    )
                    await cls._evict_connection(
                        session_id, "heartbeat_send_failed", _expected=(registry, websocket)
                    )
                    break

        except asyncio.CancelledError:
            logger.debug(f"[Ping] Ping loop cancelled for session {session_id}")
        except Exception as ex:
            logger.warning(f"[Ping] Ping loop error for session {session_id}: {ex}")
        finally:
            logger.debug(f"[Ping] Ping loop ended for session {session_id}")

    @classmethod
    async def _get_connection(cls, session_id: str) -> WebSocket:
        lock = cls._lock
        if lock is None:
            raise RuntimeError("PluginHub not configured")
        async with lock:
            websocket = cls._connections.get(session_id)
        if websocket is None:
            raise RuntimeError(f"Plugin session {session_id} not connected")
        return websocket

    @classmethod
    async def _evict_connection(
        cls,
        session_id: str,
        reason: str,
        *,
        detach_on_cancel: bool = False,
        _expected: tuple[PluginRegistry | None, WebSocket | None] | None = None,
    ) -> None:
        if detach_on_cancel:
            expected = _expected or (cls._registry, cls._connections.get(session_id))
            key = (id(expected[0]), session_id, id(expected[1]))
            task = cls._eviction_tasks.get(key)
            if task is None:
                task = asyncio.create_task(
                    cls._evict_connection(session_id, reason, _expected=expected)
                )
                cls._eviction_tasks[key] = task

                def finished(completed: asyncio.Task) -> None:
                    if cls._eviction_tasks.get(key) is completed:
                        cls._eviction_tasks.pop(key, None)
                    if not completed.cancelled() and completed.exception() is not None:
                        logger.warning(
                            "Owned plugin eviction failed", exc_info=completed.exception()
                        )

                task.add_done_callback(finished)
            # The server, rather than an expired command, owns the remaining
            # registry/socket cleanup. Shielding never extends the caller's budget.
            await asyncio.shield(task)
            return
        # Once routing disappears, only this task can finish registry/socket cleanup.
        # Keep ownership through explicit Task.cancel() and AnyIO level cancellation.
        cleanup = asyncio.create_task(
            cls._evict_connection_owned(session_id, asyncio.current_task())
            if _expected is None
            else cls._evict_connection_owned(session_id, asyncio.current_task(), expected=_expected)
        )
        cancellation: asyncio.CancelledError | None = None
        with anyio.CancelScope(shield=True):
            while not cleanup.done():
                try:
                    await asyncio.wait({cleanup})
                except asyncio.CancelledError as error:
                    if cancellation is None:
                        cancellation = error
            cleanup_error = None if cleanup.cancelled() else cleanup.exception()
        try:
            await anyio.lowlevel.checkpoint_if_cancelled()
        except asyncio.CancelledError as error:
            if cancellation is None:
                cancellation = error
        if cancellation is not None:
            raise cancellation from cleanup_error
        cleanup.result()
        logger.debug("Evicted plugin session %s (%s)", session_id, reason)

    @classmethod
    async def _evict_connection_owned(
        cls,
        session_id: str,
        initiating_task: asyncio.Task | None,
        *,
        expected: tuple[PluginRegistry | None, WebSocket | None] | None = None,
    ) -> bool:
        """Drop a stale session from in-memory maps and registry."""
        lock = cls._lock
        if lock is None:
            return False

        websocket: WebSocket | None = None
        ping_task: asyncio.Task | None = None
        pending_futures: list[asyncio.Future] = []
        catalog_change = (None, None)
        publication_error = None
        async with lock:
            if cls._lock is not lock:
                return False
            if expected is not None and (
                cls._registry is not expected[0]
                or cls._connections.get(session_id) is not expected[1]
            ):
                return False
            registry = cls._registry
            websocket = cls._connections.pop(session_id, None)
            if websocket is not None:
                cls._discard_socket_state(websocket)
            ping_task = cls._ping_tasks.pop(session_id, None)
            cls._last_pong.pop(session_id, None)
            keys_to_remove: list[object] = []
            for key, entry in list(cls._pending.items()):
                if entry.get("session_id") == session_id:
                    future = entry.get("future")
                    if future and not future.done():
                        pending_futures.append(future)
                    keys_to_remove.append(key)
            for key in keys_to_remove:
                cls._pending.pop(key, None)
            if registry is not None:
                try:
                    catalog_change = await cls._unregister_catalog(registry, session_id)
                except Exception as exc:
                    # A failed publication retains the prior catalog/registry;
                    # it cannot retain physical socket or command ownership.
                    publication_error = exc

        if ping_task is not None and ping_task is not initiating_task and not ping_task.done():
            ping_task.cancel()

        for future in pending_futures:
            if not future.done():
                future.set_exception(
                    PluginDisconnectedError(
                        f"Unity plugin session {session_id} disconnected while awaiting command_result"
                    )
                )

        try:
            await cls._notify_committed_catalog(*catalog_change)
        finally:
            if websocket is not None:
                await cls._close_websocket(websocket)
        if publication_error is not None:
            raise publication_error

        return registry is not None

    @classmethod
    async def _ensure_live_connection(cls, session_id: str) -> bool:
        """Best-effort pre-send liveness check for a plugin WebSocket."""
        try:
            websocket = await cls._get_connection(session_id)
        except RuntimeError:
            await cls._evict_connection(session_id, "missing_websocket", detach_on_cancel=True)
            return False

        if (
            websocket.client_state == WebSocketState.CONNECTED
            and websocket.application_state == WebSocketState.CONNECTED
        ):
            return True

        logger.debug(
            "Detected stale plugin connection before send: session=%s app_state=%s client_state=%s",
            session_id,
            websocket.application_state,
            websocket.client_state,
        )
        await cls._evict_connection(session_id, "stale_websocket_state", detach_on_cancel=True)
        return False

    @staticmethod
    def _unavailable_retry_response(reason: str = "no_unity_session") -> dict[str, Any]:
        return MCPResponse(
            success=False,
            error="Unity session not available; please retry",
            hint="retry",
            data={"reason": reason, "retry_after_ms": 250},
        ).model_dump()

    # ------------------------------------------------------------------
    # Session resolution helpers
    # ------------------------------------------------------------------
    @classmethod
    async def _resolve_session_id(
        cls,
        unity_instance: str | None,
        user_id: str | None = None,
        retry_on_reload: bool = True,
    ) -> str:
        route = await cls._resolve_session(unity_instance, user_id, retry_on_reload)
        return route.session_id

    @classmethod
    async def _resolve_session(
        cls,
        unity_instance: str | None,
        user_id: str | None,
        retry_on_reload: bool,
        *,
        pinned: _SessionRoute | None = None,
    ) -> _SessionRoute:
        """Resolve a project hash (Unity instance id) to an active plugin session.

        During Unity domain reloads the plugin's WebSocket session is torn down
        and reconnected shortly afterwards. Instead of failing immediately when
        no sessions are available, we wait for a bounded period for a plugin
        to reconnect so in-flight MCP calls can succeed transparently.

        Args:
            unity_instance: Target instance (Name@hash or hash)
            user_id: User ID from API key validation (for remote-hosted mode session isolation)
            retry_on_reload: If False, do not wait for reconnects when no session is present.
        """
        registry = pinned.registry if pinned is not None else cls._registry
        if registry is None:
            raise RuntimeError("Plugin registry not configured")

        project_name = pinned.project_name if pinned is not None else None
        target_hash: str | None = None
        default = configured_default() if pinned is None and unity_instance is None else None
        if default and full_hash(default) is not None:
            # A native project identity remains exact while its socket is absent.
            # Use the same project-scoped reconnect wait as an explicit selector.
            unity_instance = default
        elif default:
            catalog = await cls.get_sessions(user_id=user_id)
            if cls._registry is not registry or config.http_remote_hosted:
                raise NoUnitySessionError("Unity plugin server routing changed")
            _, selected = select_local_session(catalog, None, default=default)
            if selected is None:
                raise InstanceSelectionRequiredError(
                    f"Configured Unity instance '{default}' is unavailable or ambiguous. "
                    "Choose a connected project explicitly or reconnect the intended Editor.",
                    available_instances=sorted(
                        f"{row.project}@{row.hash}" for row in catalog.sessions.values()
                    ),
                )
            target_hash, project_name = selected.hash, selected.project

        # Explicitly selected projects may be compiling/importing large workloads.
        # Unselected discovery retains its short window and ambiguity checks.
        max_wait_s = _read_bounded_wait_env(
            "UNITY_MCP_SESSION_RESOLVE_MAX_WAIT_S",
            default_s=300.0 if unity_instance or target_hash else 20.0,
            max_s=MAX_COMMAND_TIMEOUT,
        )
        if not retry_on_reload:
            max_wait_s = 0.0

        # Allow callers to provide either just the hash or Name@hash
        if pinned is not None:
            target_hash, user_id = pinned.project_hash, pinned.user_id
        elif unity_instance:
            if "@" in unity_instance:
                project_name, _, suffix = unity_instance.rpartition("@")
                if not project_name.strip() or not suffix.strip():
                    raise NoUnitySessionError(
                        "Unity instance selector requires a project name and hash"
                    )
                target_hash = suffix
            else:
                target_hash = unity_instance

        hosted = config.http_remote_hosted
        owner = user_id if hosted or pinned is not None else None

        def change_event() -> asyncio.Event:
            if target_hash and max_wait_s > 0:
                return registry.project_change_event(target_hash, owner)
            return registry.change_event

        async def _try_once() -> _SessionRoute | None:
            if cls._registry is not registry:
                raise NoUnitySessionError("Unity plugin server stopped or replaced")
            # Prefer a specific Unity instance if one was requested
            if target_hash:
                if hosted and not user_id:
                    raise ValueError("Project resolution requires user_id in remote-hosted mode")
                selection = {"project_name": project_name} if project_name is not None else {}
                session_id = await registry.get_session_id_by_hash(target_hash, owner, **selection)
                if cls._registry is not registry:
                    raise NoUnitySessionError("Unity plugin server stopped or replaced")
                if config.http_remote_hosted != hosted:
                    raise NoUnitySessionError("Unity plugin server routing mode changed")
                if session_id is not None:
                    path = (
                        registry.local_project_path(session_id)
                        if retry_on_reload and not hosted
                        else None
                    )
                    return _SessionRoute(
                        registry, session_id, target_hash, owner, project_name, path
                    )
                return None

            # No target provided: determine if we can auto-select
            # In remote-hosted mode, filter sessions by user_id
            sessions = await registry.list_sessions(user_id=user_id)
            if cls._registry is not registry:
                raise NoUnitySessionError("Unity plugin server stopped or replaced")
            if config.http_remote_hosted != hosted:
                raise NoUnitySessionError("Unity plugin server routing mode changed")
            if not sessions:
                return None
            if hosted or len(sessions) > 1:
                raise InstanceSelectionRequiredError(
                    None if hosted else InstanceSelectionRequiredError._MULTIPLE_INSTANCES,
                    available_instances=sorted(
                        f"{s.project_name}@{s.project_hash}" for s in sessions.values()
                    ),
                )
            session = next(iter(sessions.values()))
            return _SessionRoute(
                registry,
                session.session_id,
                session.project_hash,
                session.user_id,
                project_path=session.project_path if retry_on_reload else None,
            )

        deadline = time.monotonic() + max_wait_s
        changed = change_event()
        route = await _try_once()
        wait_started = None

        # If there is no active plugin yet (e.g., Unity starting up or reloading),
        # wait politely for a session to appear before surfacing an error.
        while route is None and time.monotonic() < deadline:
            if wait_started is None:
                wait_started = time.monotonic()
                logger.debug(
                    "No plugin session available (instance=%s); waiting up to %.2fs",
                    unity_instance or "default",
                    max_wait_s,
                )
            if not await registry.wait_for_change(changed, max(0.0, deadline - time.monotonic())):
                break
            if time.monotonic() >= deadline:
                break
            changed = change_event()
            route = await _try_once()

        if route is not None and wait_started is not None:
            logger.debug(
                "Plugin session restored after %.3fs (instance=%s)",
                time.monotonic() - wait_started,
                unity_instance or "default",
            )
        if route is None:
            logger.warning(
                "No Unity plugin reconnected within %.2fs (instance=%s)",
                max_wait_s,
                unity_instance or "default",
            )
            # At this point we've given the plugin ample time to reconnect; surface
            # a clear error so the client can prompt the user to open Unity.
            raise NoUnitySessionError("No Unity plugins are currently connected")

        if selected_project.get() is not None and not selected_project_matches(
            registry._sessions.get(route.session_id)
        ):
            raise _SelectedProjectChanged("Selected Unity project changed")
        return route

    @classmethod
    async def send_command_for_instance(
        cls,
        unity_instance: str | None,
        command_type: str,
        params: dict[str, Any],
        user_id: str | None = None,
        retry_on_reload: bool = True,
        *,
        editor_state_read_mode: Literal["ordinary", "authoritative"] | None = None,
        on_editor_state_clock: Callable[[EditorStateClock], None] | None = None,
        _catalog_guard=None,
        _progress: ProgressSink | None = None,
        _expected_generation: str | None = None,
    ) -> dict[str, Any]:
        """Send with one total execution budget, including recovery and admission.

        The existing per-command policy selects the budget, including long jobs.
        Cancellation cleanup may use up to CANCEL_TIMEOUT after it expires;
        stale-session eviction remains server-owned and is drained on shutdown.

        Args:
            unity_instance: Target instance (Name@hash or hash)
            command_type: Command type to execute
            params: Command parameters
            user_id: User ID for session isolation in remote-hosted mode
            retry_on_reload: If False, do not wait for session reconnect on reload.
        """
        track_dispatch(command_type)
        with phase_diagnostics.invocation(command_type):
            timeout_s = cls._command_timeouts(command_type, params)[1]
            request = http_request_budget.get()
            budget = (
                request.command_budget(command_type, timeout_s)
                if request is not None
                else _CommandBudget(
                    asyncio.get_running_loop().time() + timeout_s, command=command_type
                )
            )
            try:
                async with asyncio.timeout_at(budget.expires_at):
                    result = await cls._send_command_for_instance(
                        unity_instance,
                        command_type,
                        params,
                        user_id,
                        retry_on_reload,
                        editor_state_read_mode=editor_state_read_mode,
                        budget=budget,
                        _catalog_guard=_catalog_guard,
                        **(
                            {"_expected_generation": _expected_generation}
                            if _expected_generation is not None
                            else {}
                        ),
                        **({"_progress": _progress} if _progress is not None else {}),
                    )
            except OperationPermissionError:
                if budget.execution_evidence().dispatched:
                    result = command_outcome_unknown(
                        command_type,
                        "Remote operation permission ended",
                        session_id=budget.session_id,
                        command_id=budget.command_id,
                        phase=budget.phase,
                        cause="permission_ended",
                    )
                else:
                    result = MCPResponse(success=False, error="permission_denied").model_dump()
                    result = VerifiedNotDispatched(result)
            except CredentialLeaseError as error:
                if budget.execution_evidence().dispatched:
                    result = command_outcome_unknown(
                        command_type,
                        "Remote authorization ended",
                        session_id=budget.session_id,
                        command_id=budget.command_id,
                        phase=budget.phase,
                        cause="authentication_ended",
                    )
                else:
                    result = (
                        MCPResponse(
                            success=False,
                            error="credential_capacity",
                            data={
                                "retryable": True,
                                "reason": "credential_capacity",
                                "dispatch": "not_dispatched",
                            },
                        ).model_dump()
                        if error.overloaded
                        else MCPResponse(success=False, error="auth_required").model_dump()
                    )
                    result = VerifiedNotDispatched(result)
            except TimeoutError:
                result = budget.timeout_response(command_type)
                if not budget.execution_evidence().dispatched and result.get("success") is False:
                    result = VerifiedNotDispatched(result)
            if command_type == "get_editor_state" and on_editor_state_clock is not None:
                # Shared ordinary reads use the actual producing command's budget.
                clock = (budget.active or budget).editor_state_clock
                if clock is not None:
                    on_editor_state_clock(clock)
            observe_native_result(result)
            return result

    @classmethod
    async def _send_command_for_instance(
        cls,
        unity_instance: str | None,
        command_type: str,
        params: dict[str, Any],
        user_id: str | None = None,
        retry_on_reload: bool = True,
        *,
        budget: _CommandBudget,
        editor_state_read_mode: Literal["ordinary", "authoritative"] | None = None,
        _catalog_guard=None,
        _progress: ProgressSink | None = None,
        _expected_generation: str | None = None,
    ) -> dict[str, Any]:
        phase_diagnostics.step(command_type, "preflight")
        requester = await require_credential_lease(user_id) if config.http_remote_hosted else None
        if requester is not None:
            authorize_operation(
                requester.permissions,
                command_type,
                params,
                custom=_catalog_guard is not None,
                native=True,
            )
        context = local_project_context.get()
        if context is not None:
            selected = context.selection
            if (
                selected is None
                or full_hash(unity_instance or "") != selected.project_hash
                or user_id != selected.user_id
            ):
                return VerifiedNotDispatched(context.refuse("project_context_changed", params))
            try:
                result = await cls.send_command(
                    selected.session_id,
                    command_type,
                    params,
                    _budget=budget,
                    **({"_catalog_guard": _catalog_guard} if _catalog_guard is not None else {}),
                    **({"_progress": _progress} if _progress is not None else {}),
                )
            except CommandNotDispatchedError:
                if budget.execution_evidence().dispatched:
                    return command_outcome_unknown(
                        command_type,
                        "Project-bound continuation was refused after dispatch",
                        cause="project_context_changed",
                        command_id=budget.command_id,
                    )
                result = context.refuse("project_context_changed", params)
            # Each child owns its command budget. A wire response cannot manufacture this witness.
            if result.get("success") is False and not budget.execution_evidence().dispatched:
                return VerifiedNotDispatched(result)
            return result
        if _catalog_guard is not None:
            retry_on_reload = False
        try:
            route = await cls._resolve_session(
                unity_instance,
                user_id=user_id,
                retry_on_reload=retry_on_reload,
            )
        except _SelectedProjectChanged:
            return VerifiedNotDispatched(
                LocalProjectContext().refuse("project_context_changed", params)
            )
        except NoUnitySessionError:
            logger.debug(
                "Unity session unavailable; returning retry: command=%s instance=%s",
                command_type,
                unity_instance or "default",
            )
            return VerifiedNotDispatched(cls._unavailable_retry_response("no_unity_session"))

        session_id = route.session_id
        budget.session_id = session_id
        budget.phase = "recovery"
        if not await cls._ensure_live_connection(session_id):
            if not retry_on_reload:
                return VerifiedNotDispatched(cls._unavailable_retry_response("stale_connection"))
            original_root = normalized_root(route.project_path)
            try:
                route = await cls._resolve_session(
                    unity_instance,
                    user_id=user_id,
                    retry_on_reload=True,
                    pinned=route,
                )
            except _SelectedProjectChanged:
                return VerifiedNotDispatched(
                    LocalProjectContext().refuse("project_context_changed", params)
                )
            except NoUnitySessionError:
                return VerifiedNotDispatched(cls._unavailable_retry_response("no_unity_session"))
            if original_root is not None and normalized_root(route.project_path) != original_root:
                return VerifiedNotDispatched(
                    LocalProjectContext().refuse("project_context_changed", params)
                )
            session_id = route.session_id
            budget.session_id = session_id
            if not await cls._ensure_live_connection(session_id):
                return VerifiedNotDispatched(cls._unavailable_retry_response("stale_connection"))

        if (
            _expected_generation is not None
            and getattr(
                getattr(cls._connections.get(session_id), "state", None), "plugin_generation", None
            )
            != _expected_generation
        ):
            return VerifiedNotDispatched(cls._unavailable_retry_response("stale_connection"))
        probe_allowed = True
        if requester is not None:
            websocket = cls._connections.get(session_id)
            if websocket is None:
                return VerifiedNotDispatched(cls._unavailable_retry_response("stale_connection"))
            plugin = cls._socket_lease(websocket)
            if plugin is None or plugin.user_id != requester.user_id:
                raise CredentialLeaseError()
            await plugin.check()
            # Admit the operation before shared reads or optional native probes.
            authorize_operation(
                plugin.permissions,
                command_type,
                params,
                custom=_catalog_guard is not None,
                native=True,
            )
            try:
                for authority in (requester, plugin):
                    authorize_operation(authority.permissions, "ping", {}, native=True)
            except OperationPermissionError:
                probe_allowed = False
        budget.phase = "readiness"
        share_state = (
            command_type == "get_editor_state"
            and not params
            and editor_state_read_mode == "ordinary"
        )
        identity = None
        if command_type == "get_editor_state" or command_type in cls._FAST_FAIL_COMMANDS:
            identity = await cls._read_identity(
                session_id, authoritative=command_type == "get_editor_state" and not share_state
            )

        # During domain reload / immediate reconnect windows, the plugin may be connected but not yet
        # ready to process execute commands on the Unity main thread (which can be further delayed when
        # the Unity Editor is unfocused). For fast-path commands, we do a bounded readiness probe using
        # a main-thread ping command (handled by TransportCommandDispatcher) rather than waiting on
        # register_tools (which can be delayed by EditorApplication.delayCall).
        # An empty-param state RPC itself runs on that same main thread and
        # supplies the readiness advice. Keep its fresh, identity-pinned RPC while
        # avoiding a second main-thread roundtrip before every readiness poll.
        state_observation = command_type == "get_editor_state" and not params
        if (
            retry_on_reload
            and probe_allowed
            and command_type in cls._FAST_FAIL_COMMANDS
            and command_type != "ping"
            and not state_observation
        ):
            max_wait_s = _read_bounded_wait_env(
                "UNITY_MCP_SESSION_READY_WAIT_SECONDS", default_s=6.0, max_s=MAX_COMMAND_TIMEOUT
            )
            if max_wait_s > 0:
                loop = asyncio.get_running_loop()
                deadline = min(budget.expires_at, loop.time() + max_wait_s)
                outcome = "retry"
                try:
                    async with asyncio.timeout_at(deadline):
                        while loop.time() < deadline:
                            try:
                                outcome = await cls._readiness_probe(session_id, identity)
                            except CredentialLeaseError:
                                raise
                            except Exception:
                                outcome = "retry"
                            if outcome != "retry":
                                break
                            await asyncio.sleep(0.1)
                except TimeoutError:
                    outcome = "retry"

                # A pong can complete before the event loop runs its timeout callback.
                if outcome == "retry" or loop.time() >= deadline:
                    if deadline == budget.expires_at:
                        return budget.timeout_response(command_type)
                    # Not ready within the bounded window: return retry hint without sending.
                    if command_type in {"read_console", "tail_console"}:
                        return console_readiness_refusal(
                            command_type,
                            "editor_not_ready",
                            f"Unity session not ready for '{command_type}' (ping not answered)",
                            phase="readiness",
                        )
                    return MCPResponse(
                        success=False,
                        error=f"Unity session not ready for '{command_type}' (ping not answered); please retry",
                        hint="retry",
                    ).model_dump()
                # Capacity refusal must stay cheap for readiness-gated tools too.
                if outcome == "credential_capacity":
                    raise CredentialLeaseError(overloaded=True)
                if outcome == "command_capacity":
                    return cls._command_capacity_response()
                if outcome == "result_capacity":
                    return _result_limit_response("result_capacity", phase="readiness")
                if outcome == "read_invalidated":
                    return cls._unavailable_retry_response("read_invalidated")

        if share_state and identity is not None:

            def observe_flight(task: asyncio.Task) -> None:
                owner = cls._ordinary_state_flights.setdefault(task, budget)
                budget.active = owner if owner is not budget else None

            try:
                async with cls._ordinary_state_reads.session(identity) as read:
                    while True:
                        result = await read.fetch(
                            lambda: cls.send_command(
                                session_id,
                                command_type,
                                params,
                                _expected_read=identity,
                                _budget=budget,
                            ),
                            on_flight=observe_flight,
                        )
                        source = budget.active
                        # A later observer may join a nearly expired wire read. Only
                        # its actual owner's timeout can trigger a fresh observation.
                        if (
                            source is None
                            or not source.wire_timed_out
                            or source.remaining() > 0
                            or budget.remaining() <= 0
                        ):
                            return result
            except SharedReadCapacityError:
                source = budget.active or budget
                return _result_limit_response(
                    "result_capacity",
                    phase="result_delivery",
                    command_id=source.command_id if source.dispatched else None,
                )
        if identity is not None and command_type in cls._FAST_FAIL_COMMANDS:
            return await cls.send_command(
                session_id, command_type, params, _expected_read=identity, _budget=budget
            )
        return await cls.send_command(
            session_id,
            command_type,
            params,
            _budget=budget,
            **(
                {"_expected_generation": _expected_generation}
                if _expected_generation is not None
                else {}
            ),
            **({"_catalog_guard": _catalog_guard} if _catalog_guard is not None else {}),
            **({"_progress": _progress} if _progress is not None else {}),
        )

    # ------------------------------------------------------------------
    # Blocking helpers for synchronous tool code
    # ------------------------------------------------------------------
    @classmethod
    def _run_coroutine_sync(
        cls, coro: Coroutine[Any, Any, Any], *, timeout_s: float | None = None
    ) -> Any:
        ownership = threading.Lock()
        started = abandoned = False
        task: asyncio.Task | None = None
        future: ThreadFuture = ThreadFuture()

        def close_unaccepted() -> None:
            nonlocal coro
            # A queued admission callback can outlive this caller. Some supported
            # runtimes keep arguments alive even inside a closed coroutine.
            unaccepted, coro = coro, None
            if unaccepted is not None:
                unaccepted.close()

        def settled(completed: asyncio.Task) -> None:
            # Task state is read only on its loop. Even an abandoned caller's
            # task exception must be retrieved when the loop eventually drains.
            with ownership:
                if completed.cancelled():
                    future.cancel()
                    return
                error = completed.exception()
                if not future.done():
                    if error is None:
                        future.set_result(completed.result())
                    else:
                        future.set_exception(error)

        def admit() -> None:
            nonlocal task, started
            with ownership:
                if abandoned:
                    return
                try:
                    if cls._loop is not loop or cls._registry is not registry:
                        raise _SyncWaitInterrupted(
                            "PluginHub event loop stopped or was replaced", started=False
                        )
                    if loop.time() >= deadline:
                        raise _SyncWaitInterrupted(
                            "PluginHub synchronous wait deadline exceeded", started=False
                        )
                except BaseException as error:
                    close_unaccepted()
                    future.set_exception(error)
                    return
                # Transfer before invoking a potentially eager task factory.
                # No user coroutine or factory runs under the ownership lock.
                started = True
            try:
                created = loop.create_task(coro)
            except BaseException as error:
                close_unaccepted()
                with ownership:
                    if not future.done():
                        future.set_exception(error)
                return
            created.add_done_callback(settled)
            with ownership:
                task = created
                cancel_now = abandoned
            if cancel_now:
                # Abandonment may precede publication of the accepted task.
                # Cancel on this loop before deferred task execution can start.
                created.cancel()

        try:
            loop = cls._loop
            if loop is None:
                raise RuntimeError("PluginHub event loop not configured")
            if not loop.is_running():
                raise RuntimeError("PluginHub event loop is not running")
            try:
                running_loop = asyncio.get_running_loop()
            except RuntimeError:
                running_loop = None
            else:
                if running_loop is loop:
                    raise RuntimeError(
                        "Cannot wait synchronously for PluginHub coroutine from within the event loop"
                    )
            registry = cls._registry
            deadline = loop.time() + (cls.COMMAND_TIMEOUT if timeout_s is None else timeout_s)
            request = http_request_budget.get()
            if request is not None:
                deadline = min(deadline, request.budget.expires_at)
        except BaseException:
            close_unaccepted()
            raise
        with ownership:
            try:
                # Schedule a plain callback, not a second coroutine that might
                # be executing when a different thread abandons the admission.
                loop.call_soon_threadsafe(admit)
            except BaseException:
                # Even a scheduler that queues before raising cannot admit the
                # operation once it acquires this same ownership lock.
                abandoned = True
                close_unaccepted()
                future.cancel()
                raise
        try:
            while True:
                if future.done():
                    return future.result()
                if cls._loop is not loop or cls._registry is not registry or not loop.is_running():
                    detail = "PluginHub event loop stopped or was replaced"
                    break
                remaining = deadline - loop.time()
                if remaining <= 0:
                    detail = "PluginHub synchronous wait deadline exceeded"
                    break
                try:
                    return future.result(timeout=min(0.1, remaining))
                except TimeoutError:
                    # An operation's own TimeoutError is its actual result.
                    if future.done():
                        return future.result()
            with ownership:
                if future.done():
                    return future.result()
                abandoned = True
                if not started:
                    close_unaccepted()
                raise _SyncWaitInterrupted(detail, started=started)
        finally:
            cancel_task = None
            with ownership:
                if not future.done():
                    abandoned = True
                    if not started:
                        close_unaccepted()
                    future.cancel()
                    cancel_task = task
            if cancel_task is not None:
                # An accepted task belongs to the loop; never close its
                # coroutine or invoke Task.cancel from the waiting thread.
                with suppress(RuntimeError):
                    loop.call_soon_threadsafe(cancel_task.cancel)

    @classmethod
    def send_command_blocking(
        cls,
        unity_instance: str | None,
        command_type: str,
        params: dict[str, Any],
    ) -> dict[str, Any]:
        try:
            return cls._run_coroutine_sync(
                cls.send_command_for_instance(unity_instance, command_type, params),
                timeout_s=cls._command_timeouts(command_type, params)[1] + cls.CANCEL_TIMEOUT,
            )
        except _SyncWaitInterrupted as error:
            if error.started:
                return command_outcome_unknown(command_type, str(error), cause="sync_wait_ended")
            return MCPResponse(
                success=False,
                error=str(error),
                data={"reason": "transport_unavailable", "dispatch": "not_dispatched"},
            ).model_dump()

    @classmethod
    def list_sessions_sync(cls) -> SessionList:
        return cls._run_coroutine_sync(cls.get_sessions())


def send_command_to_plugin(
    *,
    unity_instance: str | None,
    command_type: str,
    params: dict[str, Any],
) -> dict[str, Any]:
    return PluginHub.send_command_blocking(unity_instance, command_type, params)

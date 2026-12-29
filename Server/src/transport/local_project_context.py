"""Request-local project fences for local HTTP commands and MCP observations."""

from contextlib import asynccontextmanager
from contextvars import ContextVar
from dataclasses import dataclass
import hashlib
import os
import re

from pydantic import BaseModel, ConfigDict, Field, JsonValue
from starlette.websockets import WebSocket, WebSocketState
from core.config import config
from transport.plugin_registry import PluginRegistry, PluginSession


def full_hash(value: str) -> str | None:
    """Only a complete native path hash is valid in a guarded command."""
    if len(value) > 256 or any(ord(c) < 32 or ord(c) == 127 for c in value):
        return None
    tail = value.rsplit("@", 1)[-1]
    return tail.lower() if re.fullmatch(r"[0-9a-fA-F]{16}", tail) else None


def normalized_root(value: str | None) -> str | None:
    """Bounded lexical local comparison; no stat/search/secret-bearing path access."""
    if (
        not value
        or len(value) > 4096
        or not os.path.isabs(value)
        or any(ord(c) < 32 or ord(c) == 127 for c in value)
    ):
        return None
    return os.path.normcase(os.path.normpath(value))


def project_root_digest(value: str | None) -> str | None:
    """Compare normalized local roots without transmitting either filesystem path."""
    root = normalized_root(value)
    return (
        hashlib.sha256(root.encode("utf-8", errors="surrogatepass")).hexdigest() if root else None
    )


@dataclass(frozen=True, slots=True)
class _SelectedProject:
    project_hash: str | None
    root_digest: str | None


selected_project: ContextVar[_SelectedProject | None] = ContextVar("selected_project", default=None)


@asynccontextmanager
async def selected_project_scope(ctx):
    """Bind the first local MCP selection across nested callbacks and resource reads."""
    if (
        selected_project.get() is not None
        or config.http_remote_hosted
        or (config.transport_mode or "stdio").lower() != "http"
    ):
        yield
        return
    from transport.plugin_hub import PluginHub

    endpoint = await ctx.get_state("unity_discovered_endpoint")
    session_id = getattr(endpoint, "session_id", None) or await ctx.get_state("unity_session_id")
    registry = PluginHub._registry
    if not isinstance(session_id, str) or registry is None:
        yield
        return
    # A vanished inventory row cannot supply a replacement's identity. A live
    # older Editor that never advertised a path retains its hash-only contract.
    session = await registry.get_session(session_id)
    selection = (
        _SelectedProject(session.project_hash, project_root_digest(session.project_path))
        if session is not None
        else _SelectedProject(None, None)
    )
    token = selected_project.set(selection)
    try:
        yield
    finally:
        selected_project.reset(token)


def selected_project_matches(session: PluginSession | None) -> bool:
    """A matching root is necessary for a rebind. Generation policy still applies."""
    selected = selected_project.get()
    return selected is None or (
        session is not None
        and session.project_hash == selected.project_hash
        and (
            selected.root_digest is None
            or project_root_digest(session.project_path) == selected.root_digest
        )
    )


class ProjectExpectation(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True, strict=True)
    root: str = Field(min_length=1, max_length=4096)


class InventoryTarget(BaseModel):
    """Read-only selection request. No filesystem path appears on the wire."""

    model_config = ConfigDict(extra="forbid", strict=True)
    unity_instance: str | None = Field(default=None, min_length=1, max_length=256)
    expected_project_root_sha256: str | None = Field(default=None, pattern=r"^[0-9a-f]{64}$")


class ReceiptCommand(BaseModel):
    """Strict envelope used only by explicit optional receipt requests."""

    model_config = ConfigDict(extra="forbid", frozen=True, strict=True)
    type: str = Field(min_length=1, max_length=256)
    params: dict[str, JsonValue] = Field(default_factory=dict)
    unity_instance: str = Field(min_length=1, max_length=256)
    execution: dict[str, JsonValue] | None = None


class ContextCommand(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True, strict=True)
    type: str = Field(min_length=1, max_length=256)
    params: dict[str, JsonValue] = Field(default_factory=dict)
    unity_instance: str = Field(min_length=1, max_length=256)
    expected_project: ProjectExpectation
    execution: dict[str, JsonValue] | None = None


@dataclass(frozen=True, slots=True)
class ProjectSelection:
    registry: PluginRegistry
    session_id: str
    websocket: WebSocket
    generation: str
    root: str
    project_hash: str
    user_id: str | None

    def matches(
        self,
        registry: PluginRegistry | None,
        session_id: str,
        websocket: WebSocket,
        session: PluginSession | None,
    ) -> bool:
        """Called under the hub lock, before any reservation/epoch/send."""
        return (
            registry is self.registry
            and session_id == self.session_id
            and websocket.client_state == WebSocketState.CONNECTED
            and websocket.application_state == WebSocketState.CONNECTED
            and websocket is self.websocket
            and session is not None
            and session.project_hash == self.project_hash
            and session.user_id == self.user_id
            and normalized_root(session.project_path) == self.root
            and getattr(websocket.state, "plugin_generation", None) == self.generation
            and getattr(websocket.state, "plugin_session_id", None) == self.session_id
        )


@dataclass(slots=True)
class LocalProjectContext:
    """One immutable selection and one bounded refusal, scoped to one REST request."""

    selection: ProjectSelection | None = None
    refusal: str | None = None
    job_id: str | None = None

    def rebind(
        self, registry: PluginRegistry, session: PluginSession, websocket: WebSocket
    ) -> bool:
        """Called under the Hub lock after a negotiated same-process continuation check."""
        original = self.selection
        generation = getattr(websocket.state, "plugin_generation", None)
        if (
            original is None
            or registry is not original.registry
            or session.project_hash != original.project_hash
            or session.user_id != original.user_id
            or normalized_root(session.project_path) != original.root
            or not isinstance(generation, str)
            or websocket.client_state != WebSocketState.CONNECTED
            or websocket.application_state != WebSocketState.CONNECTED
        ):
            return False
        self.selection = ProjectSelection(
            registry,
            session.session_id,
            websocket,
            generation,
            original.root,
            original.project_hash,
            original.user_id,
        )
        return True

    def refuse(
        self, reason: str, params: dict[str, JsonValue] | None = None
    ) -> dict[str, JsonValue]:
        """Terminal structured failure; custom polling must not retry it as transport I/O."""
        self.refusal = self.refusal or reason
        job = params.get("job_id") if params else None
        if (
            isinstance(job, str)
            and 0 < len(job) <= 256
            and all(ord(c) >= 32 and ord(c) != 127 for c in job)
        ):
            self.job_id = job
        data: dict[str, JsonValue] = {"reason": self.refusal, "dispatch": "not_dispatched"}
        if self.job_id is not None:
            data["job_id"] = self.job_id
        return {
            "success": False,
            "error": "Project context could not be verified for this dispatch",
            "hint": "select_instance",
            "data": data,
        }


local_project_context: ContextVar[LocalProjectContext | None] = ContextVar(
    "local_project_context", default=None
)

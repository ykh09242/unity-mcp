"""In-memory registry for connected Unity plugin sessions."""

from __future__ import annotations

from dataclasses import dataclass, field
from datetime import datetime, timezone
from weakref import WeakValueDictionary

import asyncio

from core.config import config
from models.models import ToolDefinitionModel


class ToolSettingsConflict(ValueError):
    """A client revision cannot replace the current live session's intent."""


@dataclass(slots=True)
class ToolSettingsOrder:
    """Desired settings for one live generation, independent of visible catalog changes."""

    epoch: str | None = None
    revision: int = 0

    def check(self, settings: tuple[str, int] | None, *, changed: bool) -> None:
        if self.epoch is None:
            return
        if settings is None:
            # Legacy peers may still inspect, but cannot roll back an ordered catalog.
            if changed:
                raise ToolSettingsConflict("missing_correlation")
            return
        epoch, revision = settings
        if self.epoch != epoch:
            raise ToolSettingsConflict("epoch_mismatch")
        if revision < self.revision:
            raise ToolSettingsConflict("stale_revision")
        if revision == self.revision and changed:
            raise ToolSettingsConflict("revision_conflict")

    def commit(self, settings: tuple[str, int] | None) -> None:
        if settings is not None:
            self.epoch, self.revision = settings


class EditorSelectorConflict(Exception):
    """A live Editor owns the selector and the replacement cannot establish continuity."""


class NoUnitySessionError(RuntimeError):
    """No registered Unity plugin matches the requested target."""


@dataclass(slots=True)
class PluginSession:
    """Represents a single Unity plugin connection."""

    session_id: str
    project_name: str
    project_hash: str
    unity_version: str
    registered_at: datetime
    connected_at: datetime
    tools: dict[str, ToolDefinitionModel] = field(default_factory=dict)
    tools_revision: int = 0
    tools_known: bool = False
    settings: ToolSettingsOrder = field(default_factory=ToolSettingsOrder)
    project_id: str | None = None
    # Full path to project root (for focus nudging)
    project_path: str | None = None
    user_id: str | None = None  # Associated user id (None for local mode)
    editor_generation: str | None = None  # Opaque process identity; survives domain reloads.

    @property
    def settings_epoch(self):
        return self.settings.epoch

    @property
    def desired_revision(self):
        return self.settings.revision


class PluginRegistry:
    """Stores active plugin sessions in-memory.

    The registry is optimised for quick lookup by either ``session_id`` or
    ``project_hash`` (which is used as the canonical "instance id" across the
    HTTP command routing stack).

    In remote-hosted mode, sessions are scoped by (user_id, project_hash) composite key
    to ensure session isolation between users.
    """

    MAX_SESSIONS = 256
    MAX_SESSIONS_PER_USER = 32

    def __init__(self) -> None:
        self._sessions: dict[str, PluginSession] = {}
        # In local mode: project_hash -> session_id
        # In remote mode: (user_id, project_hash) -> session_id
        self._hash_to_session: dict[str, str] = {}
        self._user_hash_to_session: dict[tuple[str, str], str] = {}
        self._lock = asyncio.Lock()
        self._change_event = asyncio.Event()
        self._project_events: WeakValueDictionary[tuple[str | None, str], asyncio.Event] = (
            WeakValueDictionary()
        )

    @property
    def change_event(self) -> asyncio.Event:
        """Snapshot before lookup so a change before waiting cannot be lost."""
        return self._change_event

    def project_change_event(self, project_hash: str, user_id: str | None) -> asyncio.Event:
        """The callers observing this route own the event, including during lookup."""
        key = (user_id, project_hash)
        event = self._project_events.get(key)
        if event is None:
            event = self._project_events[key] = asyncio.Event()
        return event

    def _notify_inventory_changed(self) -> None:
        event, self._change_event = self._change_event, asyncio.Event()
        event.set()

    def notify_changed(self, project_hash: str | None = None, user_id: str | None = None) -> None:
        """Publish a routing change, or wake every observer when this registry is cleared."""
        self._notify_inventory_changed()
        if project_hash is None:
            for event in self._project_events.values():
                event.set()
            self._project_events.clear()
        else:
            event = self._project_events.pop((user_id, project_hash), None)
            if event is not None:
                event.set()

    async def wait_for_change(self, observed: asyncio.Event, timeout: float) -> bool:
        """Each caller owns its wait task; cancellation never cancels the shared event."""
        if observed.is_set():
            return True
        try:
            await asyncio.wait_for(observed.wait(), timeout)
            return True
        except TimeoutError:
            return False

    async def register(
        self,
        session_id: str,
        project_name: str,
        project_hash: str,
        unity_version: str,
        project_path: str | None = None,
        user_id: str | None = None,
        *,
        editor_generation: str | None = None,
        _publish=None,
    ) -> tuple[PluginSession, str | None]:
        """Register (or replace) a plugin session.

        A local replacement must preserve a known project root. A hosted connection
        may replace its user's live owner only for the same Editor generation.

        Returns:
            A tuple of (new_session, evicted_session_id). The evicted ID is None
            when no previous session was replaced.
        """
        if config.http_remote_hosted and not user_id:
            raise ValueError("user_id is required in remote-hosted mode")

        async with self._lock:
            previous = (
                self._user_hash_to_session.get((user_id, project_hash))
                if user_id
                else self._hash_to_session.get(project_hash)
            )
            if config.http_remote_hosted and previous is not None:
                if (
                    not editor_generation
                    or self._sessions[previous].editor_generation != editor_generation
                ):
                    raise EditorSelectorConflict()
            elif previous is not None:
                from transport.local_project_context import normalized_root

                root = normalized_root(self._sessions[previous].project_path)
                if root is not None and normalized_root(project_path) != root:
                    raise EditorSelectorConflict()
            if previous is None:
                if len(self._sessions) >= self.MAX_SESSIONS:
                    raise ValueError("Plugin session limit reached")
                if (
                    user_id
                    and sum(session.user_id == user_id for session in self._sessions.values())
                    >= self.MAX_SESSIONS_PER_USER
                ):
                    raise ValueError("User plugin session limit reached")
            now = datetime.now(timezone.utc)
            session = PluginSession(
                session_id=session_id,
                project_name=project_name,
                project_hash=project_hash,
                unity_version=unity_version,
                registered_at=now,
                connected_at=now,
                project_path=project_path,
                user_id=user_id,
                editor_generation=editor_generation if config.http_remote_hosted else None,
            )
            if _publish is not None:
                prospective = {
                    sid: entry
                    for sid, entry in self._sessions.items()
                    if sid not in {previous, session_id}
                }
                prospective[session_id] = session
                _publish(session, prospective)

            # Remove old mapping for this hash if it existed under a different session
            evicted_session_id: str | None = None
            if user_id:
                # Remote-hosted mode: use composite key (user_id, project_hash)
                composite_key = (user_id, project_hash)
                previous_session_id = self._user_hash_to_session.get(composite_key)
                if previous_session_id and previous_session_id != session_id:
                    self._sessions.pop(previous_session_id, None)
                    evicted_session_id = previous_session_id
                self._user_hash_to_session[composite_key] = session_id
            else:
                # Local mode: use project_hash only
                previous_session_id = self._hash_to_session.get(project_hash)
                if previous_session_id and previous_session_id != session_id:
                    self._sessions.pop(previous_session_id, None)
                    evicted_session_id = previous_session_id
                self._hash_to_session[project_hash] = session_id

            self._sessions[session_id] = session
            self.notify_changed(project_hash, user_id)
            return session, evicted_session_id

    async def clear(self) -> None:
        """Release all session state when the owning server shuts down."""
        async with self._lock:
            self._sessions.clear()
            self._hash_to_session.clear()
            self._user_hash_to_session.clear()
            self.notify_changed()

    async def touch(self, session_id: str) -> None:
        """Update the ``connected_at`` timestamp when a heartbeat is received."""

        async with self._lock:
            session = self._sessions.get(session_id)
            if session:
                session.connected_at = datetime.now(timezone.utc)

    async def unregister(self, session_id: str, *, _publish=None) -> bool:
        """Remove a plugin session from the registry."""

        async with self._lock:
            session = self._sessions.get(session_id)
            if session:
                if _publish is not None:
                    _publish(
                        session,
                        {sid: entry for sid, entry in self._sessions.items() if sid != session_id},
                    )
                self._sessions.pop(session_id)
                # Clean up hash mappings
                if session.project_hash in self._hash_to_session:
                    mapped = self._hash_to_session.get(session.project_hash)
                    if mapped == session_id:
                        del self._hash_to_session[session.project_hash]

                # Clean up user-scoped mappings
                if session.user_id:
                    composite_key = (session.user_id, session.project_hash)
                    if composite_key in self._user_hash_to_session:
                        mapped = self._user_hash_to_session.get(composite_key)
                        if mapped == session_id:
                            del self._user_hash_to_session[composite_key]
                self.notify_changed(session.project_hash, session.user_id)
                return True
            return False

    async def register_tools_for_session(
        self, session_id: str, tools: list[ToolDefinitionModel], *, _publish=None, _settings=None
    ) -> bool:
        """Register tools for a specific session."""
        prepared = {}
        for tool in tools:
            if tool.name in prepared:
                raise ValueError("Duplicate tool name in catalog")
            prepared[tool.name] = tool.model_copy(deep=True)
        async with self._lock:
            session = self._sessions.get(session_id)
            current = (
                self._user_hash_to_session.get((session.user_id, session.project_hash))
                if session is not None and session.user_id
                else self._hash_to_session.get(session.project_hash)
                if session is not None
                else None
            )
            if session is None or current != session_id:
                if _settings is not None:
                    raise ToolSettingsConflict("stale_session")
                return False
            changed = not session.tools_known or session.tools != prepared
            session.settings.check(_settings, changed=changed)
            if _publish is not None:
                _publish(session, prepared)
            session.settings.commit(_settings)
            if changed:
                session.tools = prepared
                session.tools_known = True
                session.tools_revision += 1
                self._notify_inventory_changed()
            return changed

    async def get_catalog_snapshot(self, project_hash, user_id=None):
        """Capture membership/revision/ownership under one existing registry lock."""
        if config.http_remote_hosted and not user_id:
            return None
        async with self._lock:
            sid = (
                self._user_hash_to_session.get((user_id, project_hash))
                if user_id
                else self._hash_to_session.get(project_hash)
            )
            session = self._sessions.get(sid)
            if session is None or session.user_id != user_id:
                return None
            return (
                session.session_id,
                session.tools_revision,
                session.tools_known,
                dict(session.tools),
            )

    async def get_session(self, session_id: str) -> PluginSession | None:
        """Fetch a session by its ``session_id``."""

        async with self._lock:
            return self._sessions.get(session_id)

    def local_project_path(self, session_id: str) -> str | None:
        """Capture the registered path immediately after lookup, before any further await."""
        session = self._sessions.get(session_id)
        if session is None:
            raise NoUnitySessionError("Unity plugin session was replaced")
        return session.project_path

    async def has_tool_for_session(
        self,
        session_id: str,
        project_hash: str,
        user_id: str,
        names: tuple[str, ...],
    ) -> bool:
        """Check current tenant mapping and membership in one registry critical section."""
        if not user_id:
            return False
        async with self._lock:
            session = self._sessions.get(session_id)
            if (
                session is None
                or session.user_id != user_id
                or session.project_hash != project_hash
                or self._user_hash_to_session.get((user_id, project_hash)) != session_id
            ):
                return False
            return any(name in session.tools for name in names)

    async def get_session_id_by_hash(
        self, project_hash: str, user_id: str | None = None, *, project_name: str | None = None
    ) -> str | None:
        """Resolve the hash and any explicit project name in one registry observation."""
        async with self._lock:
            session_id = (
                self._user_hash_to_session.get((user_id, project_hash))
                if user_id
                else self._hash_to_session.get(project_hash)
            )
            if session_id is not None and project_name is not None:
                if self._sessions[session_id].project_name != project_name:
                    raise NoUnitySessionError(
                        "Unity instance selector does not match the registered project"
                    )
            return session_id

    async def list_sessions(self, user_id: str | None = None) -> dict[str, PluginSession]:
        """Return a shallow copy of sessions.

        Args:
            user_id: If provided, only return sessions for this user (remote-hosted mode).
                     If None, return all sessions (local mode only).

        Raises:
            ValueError: If ``user_id`` is None while running in remote-hosted mode.
                        This prevents accidentally leaking sessions across users.
        """
        if user_id is None and config.http_remote_hosted:
            raise ValueError("list_sessions requires user_id in remote-hosted mode")

        async with self._lock:
            if user_id is None:
                return dict(self._sessions)
            else:
                return {
                    sid: session
                    for sid, session in self._sessions.items()
                    if session.user_id == user_id
                }


__all__ = ["PluginRegistry", "PluginSession"]

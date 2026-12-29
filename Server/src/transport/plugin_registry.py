"""In-memory registry for connected Unity plugin sessions."""

from __future__ import annotations

from collections.abc import Callable, Iterator
from contextlib import contextmanager
from dataclasses import dataclass, field
from datetime import datetime, timezone

import asyncio

from core.config import config
from models.models import ToolDefinitionModel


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
    project_id: str | None = None
    # Full path to project root (for focus nudging)
    project_path: str | None = None
    user_id: str | None = None  # Associated user id (None for local mode)


class PluginRegistry:
    """Stores active plugin sessions in-memory.

    The registry is optimised for quick lookup by either ``session_id`` or
    ``project_hash`` (which is used as the canonical "instance id" across the
    HTTP command routing stack).

    In remote-hosted mode, sessions are scoped by (user_id, project_hash) composite key
    to ensure session isolation between users.
    """

    def __init__(self, *, managed: bool = False) -> None:
        self._sessions: dict[str, PluginSession] = {}
        # In local mode: project_hash -> session_id
        # In remote mode: (user_id, project_hash) -> session_id
        self._hash_to_session: dict[str, str] = {}
        self._watcher_cleanup: dict[str, asyncio.TimerHandle] = {}
        self._user_hash_to_session: dict[tuple[str, str], str] = {}
        self._lock = asyncio.Lock()
        # A socket can disappear for an entire domain reload. Only a matching editor
        # quit retires the latest registration, even after the socket is gone.
        self._editors: dict[str, str] | None = {} if managed else None
        self._registering = 0
        self._on_empty: Callable[[], None] | None = None
        self._quit_timer: asyncio.TimerHandle | None = None
        self.stopping = False

    @contextmanager
    def registering(self) -> Iterator[None]:
        """Reserve the server while the hub sends the registration acknowledgement."""
        self._registering += 1
        try:
            yield
        finally:
            self._registering -= 1
            # A failed ACK leaves the previous editor's quit request in effect.
            self._schedule_quit()

    def request_quit(self, project_hash: str, session_id: str, stop: Callable[[], None]) -> bool:
        """Record an explicit editor quit. The socket may close before or after this."""
        if (self.stopping or self._editors is None or not session_id
                or self._editors.get(project_hash) != session_id):
            return False
        del self._editors[project_hash]
        if not self._editors:
            self._on_empty = stop
            self._schedule_quit()
        return True

    def may_reload(self, session: PluginSession) -> bool:
        """A socket closing after a confirmed editor quit is not a potential reload."""
        return self._editors is None or self._editors.get(session.project_hash) == session.session_id

    def cancel_quit(self) -> None:
        self._on_empty = None
        if self._quit_timer is not None:
            self._quit_timer.cancel()
            self._quit_timer = None

    def _schedule_quit(self) -> None:
        if self._on_empty and not (self._quit_timer or self._sessions or self._registering or self.stopping):
            # Coalesce an immediate reconnect. Reload safety comes from _editors.
            self._quit_timer = asyncio.get_running_loop().call_later(0.25, self._stop_if_idle)

    def _stop_if_idle(self) -> None:
        self._quit_timer = None
        # Runs on the ASGI loop. No await between the final check and closing admission.
        if self._on_empty and not (self._sessions or self._editors or self._registering or self.stopping):
            self.stopping = True
            self._on_empty()

    async def register(
        self,
        session_id: str,
        project_name: str,
        project_hash: str,
        unity_version: str,
        project_path: str | None = None,
        user_id: str | None = None,
    ) -> tuple[PluginSession, str | None]:
        """Register (or replace) a plugin session.

        If an existing session already claims the same ``project_hash`` (and ``user_id``
        in remote-hosted mode) it will be replaced, ensuring that reconnect scenarios
        always map to the latest WebSocket connection.

        Returns:
            A tuple of (new_session, evicted_session_id). The evicted ID is None
            when no previous session was replaced.
        """
        if config.http_remote_hosted and not user_id:
            raise ValueError("user_id is required in remote-hosted mode")

        async with self._lock:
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
            )

            # Remove old mapping for this hash if it existed under a different session
            evicted_session_id: str | None = None
            if user_id:
                # Remote-hosted mode: use composite key (user_id, project_hash)
                composite_key = (user_id, project_hash)
                previous_session_id = self._user_hash_to_session.get(
                    composite_key)
                if previous_session_id and previous_session_id != session_id:
                    self._sessions.pop(previous_session_id, None)
                    evicted_session_id = previous_session_id
                self._user_hash_to_session[composite_key] = session_id
            else:
                # Local mode: use project_hash only
                from services.state.external_changes_scanner import external_changes_scanner
                external_changes_scanner.bind_http_project(project_hash, project_path)
                pending = self._watcher_cleanup.pop(project_hash, None)
                if pending is not None:
                    pending.cancel()
                previous_session_id = self._hash_to_session.get(project_hash)
                if previous_session_id and previous_session_id != session_id:
                    self._sessions.pop(previous_session_id, None)
                    evicted_session_id = previous_session_id
                self._hash_to_session[project_hash] = session_id

            if self._editors is not None:
                self.cancel_quit()
                self._editors[project_hash] = session_id
            self._sessions[session_id] = session
            return session, evicted_session_id

    async def touch(self, session_id: str) -> None:
        """Update the ``connected_at`` timestamp when a heartbeat is received."""

        async with self._lock:
            session = self._sessions.get(session_id)
            if session:
                session.connected_at = datetime.now(timezone.utc)

    async def unregister(self, session_id: str) -> None:
        """Remove a plugin session from the registry."""

        async with self._lock:
            session = self._sessions.pop(session_id, None)
            if session:
                self._schedule_quit()
                # Clean up hash mappings
                if session.project_hash in self._hash_to_session:
                    mapped = self._hash_to_session.get(session.project_hash)
                    if mapped == session_id:
                        del self._hash_to_session[session.project_hash]
                        from services.state.external_changes_scanner import external_changes_scanner
                        if external_changes_scanner.has_http_project(session.project_hash):
                            # Keep observing edits across a brief domain reload.
                            loop = asyncio.get_running_loop()
                            self._watcher_cleanup[session.project_hash] = loop.call_later(
                                60, self._release_watcher, session.project_hash)

                # Clean up user-scoped mappings
                if session.user_id:
                    composite_key = (session.user_id, session.project_hash)
                    if composite_key in self._user_hash_to_session:
                        mapped = self._user_hash_to_session.get(composite_key)
                        if mapped == session_id:
                            del self._user_hash_to_session[composite_key]

    def _release_watcher(self, project_hash: str) -> None:
        self._watcher_cleanup.pop(project_hash, None)
        if project_hash not in self._hash_to_session:
            from services.state.external_changes_scanner import external_changes_scanner
            external_changes_scanner.release_http_project(project_hash)

    async def register_tools_for_session(self, session_id: str, tools: list[ToolDefinitionModel]) -> None:
        """Register tools for a specific session."""
        async with self._lock:
            session = self._sessions.get(session_id)
            if session:
                # Replace existing tools or merge? Usually replace for "set state".
                # We will replace the dict but keep the field.
                session.tools.clear()
                for tool in tools:
                    session.tools[tool.name] = tool

    async def get_session(self, session_id: str) -> PluginSession | None:
        """Fetch a session by its ``session_id``."""

        async with self._lock:
            return self._sessions.get(session_id)

    async def get_session_id_by_hash(self, project_hash: str, user_id: str | None = None) -> str | None:
        """Resolve a ``project_hash`` (Unity instance id) to a session id."""

        if user_id:
            async with self._lock:
                return self._user_hash_to_session.get((user_id, project_hash))
        else:
            async with self._lock:
                return self._hash_to_session.get(project_hash)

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
            raise ValueError(
                "list_sessions requires user_id in remote-hosted mode"
            )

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

from __future__ import annotations

import json
import logging
import os
import threading
import time
from dataclasses import dataclass, field
from pathlib import Path

from watchfiles import Change, watch

from core.config import config

logger = logging.getLogger(__name__)
_IGNORED_DIRS = {"library", "temp", "logs", "obj", "node_modules"}


def _in_pytest() -> bool:
    # Keep the scanner inert for integration tests with stub editors.
    return bool(os.environ.get("PYTEST_CURRENT_TEST"))


@dataclass
class ExternalChangesState:
    project_root: Path | None = None
    dirty: bool = False
    dirty_since_unix_ms: int | None = None
    external_changes_last_seen_unix_ms: int | None = None
    last_cleared_unix_ms: int | None = None
    revision: object = field(default_factory=object)
    lock: threading.Lock = field(default_factory=threading.Lock)
    stop: threading.Event = field(default_factory=threading.Event)
    worker: threading.Thread | None = None

    def mark_dirty(self) -> None:
        with self.lock:
            self.revision = object()
            self.external_changes_last_seen_unix_ms = time.time_ns() // 1_000_000
            if not self.dirty:
                self.dirty = True
                self.dirty_since_unix_ms = self.external_changes_last_seen_unix_ms


def _watch_roots(project: Path) -> list[Path]:
    """Resolve local package dependencies on startup and when the manifest changes."""
    packages = project / "Packages"
    paths = [project / "Assets", project / "ProjectSettings", packages]
    try:
        doc = json.loads((packages / "manifest.json").read_text(encoding="utf-8"))
    except (OSError, ValueError):
        doc = {}
    deps = doc.get("dependencies") if isinstance(doc, dict) else None
    if isinstance(deps, dict):
        for version in deps.values():
            if not isinstance(version, str) or not version.strip().startswith("file:"):
                continue
            suffix = version.strip().removeprefix("file:").strip()
            if suffix.startswith("///"):
                suffix = "/" + suffix.lstrip("/")
            try:
                path = (packages / suffix).resolve()
            except (OSError, RuntimeError, ValueError):
                continue
            # Never expand a recursive watch to the whole project or its ancestors.
            if path != project and path not in project.parents and path != path.parent:
                paths.append(path)

    roots = dict.fromkeys(path for path in paths if path.is_dir())
    return [path for path in roots if not any(parent in roots for parent in path.parents)]


def _relevant(change: Change, path: Path, roots: list[Path], log_dir: Path) -> bool:
    # McpLogRecord writes to Assets on every command. Refresh also creates
    # temporary sync markers. Neither should cause the next tool to refresh again.
    if path == log_dir or log_dir in path.parents or path == log_dir.with_suffix(".meta"):
        return False
    if path.name.startswith("~UnityDirMonSyncFile~") and path.name.endswith("~"):
        return False
    for root in roots:
        if path.is_relative_to(root):
            parts = path.relative_to(root).parts
            if any(p.startswith(".") for p in parts):
                return False
            if any(p.lower() in _IGNORED_DIRS for p in parts):
                return False
            return change == Change.deleted or not path.is_dir()
    return False


def _watch_project(project: Path, state: ExternalChangesState) -> None:
    manifest = project / "Packages" / "manifest.json"
    log_dir = project / "Assets" / "UnityMCP" / "Log"
    polling: bool | None = None
    while not state.stop.is_set():
        try:
            roots = _watch_roots(project)
            if not roots:
                state.stop.wait(5)
                continue
            for changes in watch(
                *roots, stop_event=state.stop, debounce=150, step=25,
                watch_filter=None, force_polling=polling, poll_delay_ms=2000,
            ):
                if any(_relevant(kind, Path(path), roots, log_dir) for kind, path in changes):
                    state.mark_dirty()
                if any(Path(path) == manifest for _, path in changes):
                    break  # Rebuild watches for added or removed file: packages.
        except Exception:
            if not polling:
                logger.warning("File notifications failed, switching to polling", exc_info=True)
                state.mark_dirty()  # Changes may have been missed.
            polling = True
            state.stop.wait(5)


class ExternalChangesScanner:
    """One worker per local editor. Only the worker touches the filesystem."""

    def __init__(self) -> None:
        self._states: dict[str, ExternalChangesState] = {}

    def _get_state(self, instance_id: str) -> ExternalChangesState:
        if instance_id not in self._states:
            self._states[instance_id] = ExternalChangesState()
        return self._states[instance_id]

    def set_project_root(self, instance_id: str, project_root: str | None) -> None:
        # Remote projects do not share the server's filesystem. Tests use stub editors.
        if not project_root or config.http_remote_hosted or _in_pytest():
            return
        project = Path(project_root)
        state = self._get_state(instance_id)
        if state.project_root == project and state.worker and state.worker.is_alive():
            return
        if state.project_root is not None:
            self.close(instance_id)
            state = self._get_state(instance_id)
        state.project_root = project
        state.worker = threading.Thread(
            target=_watch_project, args=(project, state), name="unity-file-watch", daemon=True,
        )
        state.worker.start()

    def close(self, instance_id: str) -> None:
        state = self._states.pop(instance_id, None)
        if state:
            state.stop.set()

    def close_all(self) -> None:
        for instance_id in list(self._states):
            self.close(instance_id)

    def revision(self, instance_id: str) -> object:
        state = self._get_state(instance_id)
        with state.lock:
            return state.revision

    def clear_dirty(self, instance_id: str, revision: object) -> None:
        state = self._states.get(instance_id)
        if state is None:
            return
        with state.lock:
            # A later edit or a replacement project was not covered by this refresh.
            if state.revision is revision:
                state.dirty = False
                state.dirty_since_unix_ms = None
                state.last_cleared_unix_ms = time.time_ns() // 1_000_000

    def update_and_get(self, instance_id: str) -> dict[str, int | bool | None]:
        state = self._get_state(instance_id)
        with state.lock:
            return {
                "external_changes_dirty": state.dirty,
                "external_changes_last_seen_unix_ms": state.external_changes_last_seen_unix_ms,
                "dirty_since_unix_ms": state.dirty_since_unix_ms,
                "last_cleared_unix_ms": state.last_cleared_unix_ms,
            }


external_changes_scanner = ExternalChangesScanner()

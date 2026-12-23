from __future__ import annotations

import asyncio
import json
import logging
import os
import stat
import threading
import time
from collections.abc import Iterator
from contextlib import closing
from dataclasses import dataclass, field, replace
from datetime import datetime
from pathlib import Path

from watchfiles import Change, watch

from core.config import config

logger = logging.getLogger(__name__)
_IGNORED_DIRS = {"library", "temp", "logs", "obj", "node_modules"}
_ROOT_CHECK_SECONDS = 2.0


def _in_pytest() -> bool:
    # Keep the scanner inert for integration tests with stub editors.
    return bool(os.environ.get("PYTEST_CURRENT_TEST"))


@dataclass
class ExternalChangesState:
    project_root: Path | None = None
    baseline_ns: int | None = None
    registering: bool = False
    dirty: bool = False
    dirty_since_unix_ms: int | None = None
    external_changes_last_seen_unix_ms: int | None = None
    last_cleared_unix_ms: int | None = None
    revision: object = field(default_factory=object)
    lock: threading.Lock = field(default_factory=threading.Lock)
    stop: threading.Event = field(default_factory=threading.Event)
    worker: threading.Thread | None = None

    def mark_dirty(self, *, restarting: bool = False) -> None:
        with self.lock:
            self.registering = restarting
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

    # Keep missing roots so a checkout that finishes later can be observed.
    return list(dict.fromkeys(paths))


def _root_ids(paths: list[Path]) -> dict[Path, tuple[int, int]]:
    """Probe just the roots, including replacements at the same path."""
    roots = {}
    for path in paths:
        try:
            info = path.stat()
        except OSError:
            # An unavailable package should not disable the other roots.
            continue
        if stat.S_ISDIR(info.st_mode):
            roots[path] = (info.st_dev, info.st_ino)
    return {p: key for p, key in roots.items() if not any(parent in roots for parent in p.parents)}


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
            # Moving a populated directory into a watched tree can emit only
            # one added event. Ignore only directory metadata updates.
            return change != Change.modified or not path.is_dir()
    return False


def _startup_entries(directory: Path, since_ns: int) -> Iterator[tuple[str, bool, bool]]:
    """Yield name, directory flag and whether a file changed during registration."""
    if os.name != "nt":
        with os.scandir(directory) as entries:
            for entry in entries:
                info = entry.stat(follow_symlinks=False)
                changed = max(info.st_mtime_ns, info.st_ctime_ns) >= since_ns
                yield entry.name, stat.S_ISDIR(info.st_mode), changed
        return

    # Windows st_ctime records creation. Read ChangeTime in directory batches
    # so restoring LastWriteTime cannot hide a write, without opening each file.
    import ntsecuritycon
    import pywintypes
    import win32file
    import win32timezone

    # Match pywin32's millisecond precision and UTC object to avoid a time
    # zone conversion for every comparison.
    since = datetime.fromtimestamp((since_ns // 1_000_000) / 1000, win32timezone.TimeZoneInfo.utc())
    share = win32file.FILE_SHARE_READ | win32file.FILE_SHARE_WRITE | win32file.FILE_SHARE_DELETE
    try:
        handle = win32file.CreateFile(
            str(directory), ntsecuritycon.FILE_LIST_DIRECTORY, share, None,
            win32file.OPEN_EXISTING, win32file.FILE_FLAG_BACKUP_SEMANTICS, None,
        )
        try:
            while batch := win32file.GetFileInformationByHandleEx(handle, win32file.FileIdBothDirectoryInfo):
                for item in batch:
                    attrs = item["FileAttributes"]
                    is_dir = bool(attrs & stat.FILE_ATTRIBUTE_DIRECTORY)
                    if is_dir and attrs & stat.FILE_ATTRIBUTE_REPARSE_POINT:
                        continue  # Do not follow junctions into cyclic trees.
                    changed = item["LastWriteTime"] >= since or item["ChangeTime"] >= since
                    yield item["FileName"], is_dir, changed
        finally:
            handle.Close()
    except pywintypes.error as exc:
        raise OSError(str(exc)) from exc


def _changed_during_startup(
    roots: list[Path], log_dir: Path, since_ns: int, stop: threading.Event,
) -> bool:
    """Reconcile the initial registration gap once, while new events queue."""
    pending = roots.copy()
    while pending and not stop.is_set():
        directory = pending.pop()
        try:
            # A changed directory can be the only evidence of a deletion.
            # This can also count a temporary marker removed during setup.
            if directory.stat().st_mtime_ns >= since_ns:
                return True
            with closing(_startup_entries(directory, since_ns)) as entries:
                for name, is_dir, changed in entries:
                    if stop.is_set():
                        return False
                    if name.startswith(".") or name.lower() in _IGNORED_DIRS:
                        continue
                    if is_dir:
                        child = directory / name
                        if child != log_dir:
                            pending.append(child)
                    elif changed and _relevant(Change.added, directory / name, roots, log_dir):
                        return True
        except OSError:
            return True  # Cannot rule out an edit while the watch was starting.
    return False


def _watch_project(project: Path, state: ExternalChangesState, started_ns: int) -> None:
    manifest = project / "Packages" / "manifest.json"
    log_dir = project / "Assets" / "UnityMCP" / "Log"
    polling: bool | None = None
    while not state.stop.is_set():
        try:
            candidates = _watch_roots(project)
            identities = _root_ids(candidates)
            roots = list(identities)
            if not roots:
                state.stop.wait(_ROOT_CHECK_SECONDS)
                continue
            check_at = time.monotonic() + _ROOT_CHECK_SECONDS
            for changes in watch(
                *roots, stop_event=state.stop, debounce=150, step=25,
                watch_filter=None, force_polling=polling, poll_delay_ms=2000,
                yield_on_timeout=True, rust_timeout=250,
            ):
                # The first batch (even an empty timeout) confirms registration.
                # Re-read the manifest here in case it changed during setup.
                if state.registering and candidates != _watch_roots(project):
                    state.mark_dirty(restarting=True)
                    break
                if state.registering or time.monotonic() >= check_at:
                    if identities != _root_ids(candidates):
                        state.mark_dirty(restarting=True)
                        break
                    check_at = time.monotonic() + _ROOT_CHECK_SECONDS
                if any(Path(path) == manifest or (kind == Change.deleted and Path(path) in identities)
                       for kind, path in changes):
                    state.mark_dirty(restarting=True)
                    break
                if any(_relevant(kind, Path(path), roots, log_dir) for kind, path in changes):
                    state.mark_dirty()
                elif state.registering:
                    # Rebuilds are already dirty. Only the first registration
                    # needs to distinguish pre-existing data from a missed edit.
                    if not state.dirty and _changed_during_startup(roots, log_dir, started_ns, state.stop):
                        state.mark_dirty()
                    else:
                        with state.lock:
                            state.registering = False
        except Exception:
            state.mark_dirty(restarting=True)
            if not polling:
                logger.warning("File notifications failed, switching to polling", exc_info=True)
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
        if state.project_root is not None and state.project_root != project:
            self.close(instance_id)
            state = self._get_state(instance_id)
        state.project_root = project
        state.registering = True
        # Reconcile from the last baseline, including the disconnected interval.
        state.baseline_ns = state.baseline_ns or time.time_ns()
        state.worker = threading.Thread(
            target=_watch_project, args=(project, state, state.baseline_ns), name="unity-file-watch", daemon=True,
        )
        state.worker.start()

    def retire(self, instance_id: str) -> None:
        """Stop observing a disconnected editor without acknowledging its edits."""
        state = self._states.get(instance_id)
        if state is None:
            return
        state.stop.set()
        with state.lock:
            # The old worker can still deliver a final batch. Keep its state
            # separate and invalidate refreshes dispatched before disconnect.
            self._states[instance_id] = replace(
                state, worker=None, registering=True, revision=object(),
                stop=threading.Event(), lock=threading.Lock(),
            )

    async def retire_missing_tcp(self) -> None:
        """Probe once for all active TCP watchers, outside the request path."""
        from transport.legacy.port_discovery import PortDiscovery

        watched = {key: state.worker for key, state in self._states.items() if state.worker}
        if not watched:
            return
        instances = await asyncio.to_thread(PortDiscovery.discover_all_unity_instances)
        active = {inst.id for inst in instances}
        for key, worker in watched.items():
            state = self._states.get(key)
            if key not in active and state is not None and state.worker is worker:
                self.retire(key)

    def close(self, instance_id: str) -> None:
        state = self._states.pop(instance_id, None)
        if state:
            state.stop.set()

    def close_all(self) -> None:
        for instance_id in list(self._states):
            self.close(instance_id)

    def revision(self, instance_id: str) -> object | None:
        state = self._get_state(instance_id)
        with state.lock:
            return None if state.registering else state.revision

    def clear_dirty(self, instance_id: str, revision: object) -> None:
        state = self._states.get(instance_id)
        if state is None:
            return
        with state.lock:
            # A later edit or a replacement project was not covered by this refresh.
            if not state.registering and state.revision is revision:
                state.dirty = False
                state.dirty_since_unix_ms = None
                state.baseline_ns = time.time_ns()
                state.last_cleared_unix_ms = state.baseline_ns // 1_000_000

    def update_and_get(self, instance_id: str) -> dict[str, int | bool | None]:
        state = self._get_state(instance_id)
        with state.lock:
            return {
                "external_changes_dirty": None if state.registering and not state.dirty else state.dirty,
                "external_changes_last_seen_unix_ms": state.external_changes_last_seen_unix_ms,
                "dirty_since_unix_ms": state.dirty_since_unix_ms,
                "last_cleared_unix_ms": state.last_cleared_unix_ms,
            }


external_changes_scanner = ExternalChangesScanner()

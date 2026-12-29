from __future__ import annotations

import asyncio
import json
import logging
import os
import stat
import threading
import time
from collections.abc import Callable, Iterator
from contextlib import closing, contextmanager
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
class _ChangeRecord:
    dirty: bool = False
    dirty_since_unix_ms: int | None = None
    external_changes_last_seen_unix_ms: int | None = None
    last_cleared_unix_ms: int | None = None
    edit: int = 0  # Late replies must not release a newer edit's claims.
    pending_refreshes: int = 0  # In flight or unconfirmed for the current edit.

    def observe(self, now_ms: int) -> None:
        self.edit += 1
        self.pending_refreshes = 0
        self.external_changes_last_seen_unix_ms = now_ms
        if self.dirty_since_unix_ms is None:
            self.dirty_since_unix_ms = now_ms
        self.dirty = True

    def confirm(self, now_ms: int) -> None:
        self.edit += 1
        self.pending_refreshes = 0
        self.dirty = False
        self.dirty_since_unix_ms = None
        self.last_cleared_unix_ms = now_ms


@dataclass(frozen=True)
class RefreshRevision:
    token: object
    captured_ns: int
    binding: _ChangeRecord | None = None


@dataclass
class ExternalChangesState(_ChangeRecord):
    project_root: Path | None = None
    baseline_ns: int | None = None
    registering: bool = False
    resuming: bool = False
    revision: object = field(default_factory=object)
    editors: dict[str, _ChangeRecord] = field(default_factory=dict)
    last_importer: str | None = None
    lock: threading.Lock = field(default_factory=threading.Lock)
    stop: threading.Event = field(default_factory=threading.Event)
    worker: threading.Thread | None = None

    def mark_dirty(self, *, restarting: bool = False) -> None:
        with self.lock:
            self.registering = restarting
            if not restarting:
                self.resuming = False
            self.revision = object()
            now_ms = time.time_ns() // 1_000_000
            self.observe(now_ms)
            for record in self.editors.values():
                record.observe(now_ms)

    def editor_record(self, project_hash: str) -> _ChangeRecord:
        """Called under lock. Never copy another editor's activity timestamps."""
        if project_hash not in self.editors:
            # Keep one checkpoint per root, not an unbounded history of retired
            # hashes. Only the last confirmed importer can reuse a clean baseline.
            changed = self.external_changes_last_seen_unix_ms is not None
            pending = self.dirty or (changed and self.last_importer != project_hash)
            self.editors[project_hash] = _ChangeRecord(dirty=pending)
        return self.editors[project_hash]

    def registration_failed(self) -> None:
        # No reconciliation is running during a retry delay. Allow a conservative
        # refresh, but withhold acknowledgements until registration succeeds.
        self.mark_dirty(restarting=True)
        with self.lock:
            self.resuming = False


def _configured_paths(key: str) -> set[Path]:
    paths = (Path(value) for value in os.environ.get(key, "").split(os.pathsep) if value)
    return {p for p in paths if p.is_absolute() and p != p.parent and ".." not in p.parts}


def _watch_roots(project: Path) -> list[Path]:
    """Resolve local package dependencies on startup and when the manifest changes."""
    packages = project / "Packages"
    paths = [project / "Assets", project / "ProjectSettings", packages]
    approved = _configured_paths("UNITY_MCP_WATCH_PACKAGES")
    manifest = packages / "manifest.json"
    try:
        # Never expand a bridge's watch scope from the manifest alone.
        if not approved or manifest.resolve() != manifest:
            return paths
        doc = json.loads(manifest.read_text(encoding="utf-8"))
    except (OSError, RuntimeError, ValueError):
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
                path = Path(os.path.normpath(packages / suffix))
                if path not in approved or path.resolve() != path:
                    continue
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
            if path.resolve() != path:
                continue  # Do not follow a replaced root through a link or junction.
            info = path.stat()
        except (OSError, RuntimeError):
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


@contextmanager
def _scan_directory(directory: Path) -> Iterator[Iterator[os.DirEntry[str]]]:
    """Use no-follow directory handles where available during enumeration."""
    if os.scandir in os.supports_fd and hasattr(os, "O_NOFOLLOW"):
        fd = os.open(directory, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
        try:
            if directory.resolve() != directory or not os.path.samestat(os.fstat(fd), directory.stat()):
                raise NotADirectoryError(str(directory))
            with os.scandir(fd) as entries:
                yield entries
        finally:
            os.close(fd)
    else:
        if directory.resolve() != directory:
            raise NotADirectoryError(str(directory))
        with os.scandir(directory) as entries:
            yield entries


def _startup_entries(directory: Path, since_ns: int) -> Iterator[tuple[str, bool, bool]]:
    """Yield name, directory flag and whether a file changed during registration."""
    if os.name != "nt":
        with _scan_directory(directory) as entries:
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
        if exc.winerror == 5:
            raise PermissionError(str(exc)) from exc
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
        except PermissionError:
            if os.getenv("WATCHFILES_IGNORE_PERMISSION_DENIED"):
                continue
            return True
        except OSError:
            return True  # Cannot rule out an edit while the watch was starting.
    return False


def _watch_directories(roots: list[Path], log_dir: Path, stop: threading.Event) -> set[Path]:
    """Enumerate real directories before registration, never through nested links."""
    paths: set[Path] = set()
    tolerate_denied = bool(os.getenv("WATCHFILES_IGNORE_PERMISSION_DENIED"))
    pending = roots.copy()
    while pending and not stop.is_set():
        directory = pending.pop()
        try:
            children = []
            with _scan_directory(directory) as entries:
                for entry in entries:
                    if entry.name.startswith(".") or entry.name.lower() in _IGNORED_DIRS:
                        continue
                    try:
                        if not entry.is_dir(follow_symlinks=False):
                            continue
                        if (os.name == "nt" and
                                entry.stat(follow_symlinks=False).st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT):
                            continue
                    except PermissionError:
                        if tolerate_denied:
                            continue
                        raise
                    path = directory / entry.name
                    if path != log_dir:
                        children.append(path)
        except PermissionError:
            if tolerate_denied:
                continue
            raise
        except (FileNotFoundError, NotADirectoryError):
            continue
        # Only register a directory after its enumeration succeeded.
        paths.add(directory)
        pending.extend(children)
    return paths


def _watch_project(project: Path, state: ExternalChangesState, started_ns: int) -> None:
    # Keep the spelling supplied by TCP discovery across watch rebuilds. HTTP
    # roots stay pinned to the canonical paths approved at server launch.
    alias = project if config.transport_mode != "http" else None
    polling: bool | None = None
    while not state.stop.is_set():
        try:
            # A local TCP editor may have opened its project through an alias.
            # Canonicalize only the project itself, never its nested links.
            if alias is not None:
                project = alias.resolve(strict=True)
            manifest = project / "Packages" / "manifest.json"
            log_dir = project / "Assets" / "UnityMCP" / "Log"
            candidates = _watch_roots(project)
            identities = _root_ids(candidates)
            roots = list(identities)
            if not roots:
                # A new project without any watchable roots has no previous
                # checkpoint to reconcile. Do not force an import on every read.
                if state.resuming:
                    state.registration_failed()
                state.stop.wait(_ROOT_CHECK_SECONDS)
                continue
            # Filters run too late to stop recursive inotify or polling from
            # traversing a link. Native ReadDirectoryChangesW stays on the
            # watched tree and avoids a Windows handle per directory.
            force_poll = os.getenv("WATCHFILES_FORCE_POLLING", "").lower()
            recursive = os.name == "nt" and not polling and force_poll in ("", "false", "disable", "disabled")
            paths = set(roots) if recursive else _watch_directories(roots, log_dir, state.stop)
            if not paths:
                if state.resuming:
                    state.registration_failed()
                state.stop.wait(_ROOT_CHECK_SECONDS)
                continue
            if state.stop.is_set():
                return
            check_at = time.monotonic() + _ROOT_CHECK_SECONDS
            for changes in watch(
                *paths, stop_event=state.stop, debounce=150, step=25, recursive=recursive,
                watch_filter=None, force_polling=False if recursive else polling, poll_delay_ms=2000,
                yield_on_timeout=True, rust_timeout=250,
            ):
                # The first batch (even an empty timeout) confirms registration.
                # Re-read the manifest here in case it changed during setup.
                if state.registering and (candidates != _watch_roots(project) or
                                          (not recursive and paths != _watch_directories(roots, log_dir, state.stop))):
                    state.mark_dirty(restarting=True)
                    break
                if state.registering or time.monotonic() >= check_at:
                    if ((alias is not None and alias.resolve() != project)
                            or identities != _root_ids(candidates)):
                        state.mark_dirty(restarting=True)
                        break
                    check_at = time.monotonic() + _ROOT_CHECK_SECONDS
                events = [(kind, Path(path)) for kind, path in changes]
                if any(path == manifest or (kind == Change.deleted and path in paths)
                       or (not recursive and kind == Change.added and path.is_dir()
                           and _relevant(kind, path, roots, log_dir))
                       for kind, path in events):
                    state.mark_dirty(restarting=True)
                    break
                if any(_relevant(kind, path, roots, log_dir) for kind, path in events):
                    state.mark_dirty()
                elif state.registering:
                    # Rebuilds are already dirty. Only the first registration
                    # needs to distinguish pre-existing data from a missed edit.
                    if not state.dirty and _changed_during_startup(roots, log_dir, started_ns, state.stop):
                        state.mark_dirty()
                    else:
                        with state.lock:
                            state.registering = False
                            state.resuming = False
        except Exception:
            state.registration_failed()
            if not polling:
                logger.warning("File notifications failed, switching to polling", exc_info=True)
            polling = True
            state.stop.wait(5)


class ExternalChangesScanner:
    """One worker per local editor. Only the worker touches the filesystem."""

    def __init__(self) -> None:
        self._states: dict[str | Path, ExternalChangesState] = {}
        self._http_projects: dict[Path, Path] = {}
        self._http_candidates: dict[str, Path] = {}
        self._http_bindings: dict[str, Path] = {}

    def configure_http_roots(self, host: str, pidfile: str | None) -> None:
        """Select trusted projects at server launch, before accepting any bridges."""
        self.close_all()
        self._http_projects.clear()
        if config.http_remote_hosted or host.lower() not in {"localhost", "127.0.0.1", "::1"}:
            return
        # The launcher's PID path is trusted even if Unity used a directory alias.
        parent = Path(pidfile).absolute().parent if pidfile else None
        launch = (parent.parents[2] if parent and parent.parts[-3:] == ("Library", "MCPForUnity", "RunState")
                  else Path.cwd())
        if "UNITY_MCP_WATCH_PROJECTS" in os.environ:
            projects = _configured_paths("UNITY_MCP_WATCH_PROJECTS")
        else:
            projects = {launch}
        for project in projects:
            try:
                root = project.resolve(strict=True)
                if root != root.parent and root.is_dir():
                    self._http_projects[project] = root
                    self._http_projects[root] = root
            except (OSError, RuntimeError):
                logger.warning("Cannot use configured Unity watch root %s", project)
        if launch not in projects:
            try:
                root = launch.resolve(strict=True)
                if root in self._http_projects:
                    self._http_projects[launch] = root
            except (OSError, RuntimeError):
                logger.debug("Cannot resolve Unity launch path", exc_info=True)

    def bind_http_project(self, project_hash: str, project_path: str | None) -> None:
        if config.transport_mode != "http" or config.http_remote_hosted or "@" in project_hash:
            return
        # Compare lexically before any filesystem access to a bridge-supplied path.
        project = self._http_projects.get(Path(project_path)) if project_path else None
        if project_hash in self._http_candidates and self._http_candidates[project_hash] != project:
            self.release_http_project(project_hash)
        # Registration alone must not reserve a project's only watcher.
        if project is not None:
            self._http_candidates[project_hash] = project

    def has_http_project(self, project_hash: str) -> bool:
        return project_hash in self._http_candidates

    def _unbind_http_project(self, project_hash: str) -> None:
        project = self._http_bindings.pop(project_hash, None)
        if project is None:
            return
        state = self._states.get(project)
        if state is not None:
            with state.lock:
                state.editors.pop(project_hash, None)
        if project not in self._http_bindings.values():
            self.retire(project)

    def release_http_project(self, project_hash: str) -> None:
        # Registry callbacks provide raw hashes, never formatted Name@hash IDs.
        self._http_candidates.pop(project_hash, None)
        self._unbind_http_project(project_hash)

    def _key(self, instance_id: str) -> str | Path | None:
        if config.transport_mode == "http":
            return self._http_bindings.get(instance_id.rpartition("@")[2])
        return instance_id

    def _get_state(self, instance_id: str) -> ExternalChangesState:
        key = self._key(instance_id)
        if key is None:
            raise ValueError("No authorized watch root for this editor")
        if key not in self._states:
            self._states[key] = ExternalChangesState()
        return self._states[key]

    def set_project_root(self, instance_id: str, project_root: str | None) -> None:
        # Remote projects do not share the server's filesystem. Tests use stub editors.
        if not project_root or config.http_remote_hosted or _in_pytest():
            return
        project = Path(project_root)
        if config.transport_mode == "http":
            key = instance_id.rpartition("@")[2]
            registered = self._http_candidates.get(key)
            if registered is None or registered != self._http_projects.get(project):
                self._unbind_http_project(key)
                return
            # All verified sessions share the root's worker, not its acknowledgements.
            self._http_bindings[key] = registered
            project = registered
        state = self._get_state(instance_id)
        if config.transport_mode == "http":
            with state.lock:
                state.editor_record(key)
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

    def retire(self, instance_id: str | Path) -> None:
        """Stop observing a disconnected editor without acknowledging its edits."""
        state = self._states.get(instance_id)
        if state is None:
            return
        state.stop.set()
        with state.lock:
            # The old worker can still deliver a final batch. Keep its state
            # separate and invalidate refreshes dispatched before disconnect.
            self._states[instance_id] = replace(
                state, worker=None, registering=True, resuming=True, revision=object(), editors={},
                pending_refreshes=0,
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

    def close(self, instance_id: str | Path) -> None:
        state = self._states.pop(instance_id, None)
        if state:
            state.stop.set()

    def close_all(self) -> None:
        self._http_candidates.clear()
        self._http_bindings.clear()
        for instance_id in list(self._states):
            self.close(instance_id)

    def preflight_dirty(self, instance_id: str, reported: bool | None) -> bool | None:
        """Only a pending reconnect check blocks tools. Unwatched projects still work."""
        key = self._key(instance_id)
        state = self._states.get(key) if key is not None else None
        if state is None:
            return bool(reported)
        with state.lock:
            if state.resuming and state.registering:
                return None
            record = state.editor_record(instance_id.rpartition("@")[2]) if isinstance(key, Path) else state
            return bool(reported or record.dirty)

    def begin_refresh(self, instance_id: str | None, *, automatic: bool = False) -> Callable[[], None] | None:
        """Claim the pending edit and return its release callback.

        None tells an automatic refresh to skip: there is nothing to import, or
        this edit already has a refresh in flight or unconfirmed. Manual
        requests always proceed.
        """
        key = self._key(instance_id) if instance_id else None
        state = self._states.get(key) if key is not None else None
        if state is None:
            return None if automatic else lambda: None
        with state.lock:
            record = state.editor_record(instance_id.rpartition("@")[2]) if isinstance(key, Path) else state
            if not record.dirty or (automatic and record.pending_refreshes):
                return None if automatic else lambda: None
            record.pending_refreshes += 1
            edit = record.edit

        def release() -> None:
            with state.lock:
                if record.edit == edit:
                    record.pending_refreshes -= 1

        return release

    def refresh_pending(self, instance_id: str) -> bool:
        key = self._key(instance_id)
        state = self._states.get(key) if key is not None else None
        if state is None:
            return False
        with state.lock:
            record = state.editors.get(instance_id.rpartition("@")[2]) if isinstance(key, Path) else state
            return record is not None and record.dirty and record.pending_refreshes > 0

    def revision(self, instance_id: str) -> RefreshRevision | None:
        key = self._key(instance_id)
        if key is None:
            return None
        state = self._get_state(instance_id)
        with state.lock:
            if state.registering:
                return None
            binding = state.editor_record(instance_id.rpartition("@")[2]) if isinstance(key, Path) else None
            return RefreshRevision(state.revision, time.time_ns(), binding)

    def clear_dirty(self, instance_id: str, revision: RefreshRevision | None) -> None:
        key = self._key(instance_id)
        if key is None or revision is None:
            return
        state = self._states.get(key)
        if state is None:
            return
        with state.lock:
            # A later edit or a replacement project was not covered by this refresh.
            if not state.registering and state.revision is revision.token:
                now_ms = time.time_ns() // 1_000_000
                if isinstance(key, Path):
                    owner = instance_id.rpartition("@")[2]
                    record = state.editors.get(owner)
                    if record is None or record is not revision.binding:
                        return
                    record.confirm(now_ms)
                    if any(other.dirty for other in state.editors.values()):
                        return
                    state.last_importer = owner
                state.confirm(now_ms)
                # A queued notification can still be lost at retirement. Recheck
                # everything since dispatch, not just edits after the reply.
                state.baseline_ns = revision.captured_ns

    def update_and_get(self, instance_id: str) -> dict[str, int | bool | None]:
        if config.transport_mode == "http":
            key = self._key(instance_id)
            state = self._states.get(key) if key is not None else None
            if state is None or state.project_root != key:
                return {"external_changes_dirty": None}
        state = self._get_state(instance_id)
        with state.lock:
            record = (state.editor_record(instance_id.rpartition("@")[2])
                      if config.transport_mode == "http" else state)
            return {
                "external_changes_dirty": None if state.registering and not record.dirty else record.dirty,
                "external_changes_last_seen_unix_ms": record.external_changes_last_seen_unix_ms,
                "dirty_since_unix_ms": record.dirty_since_unix_ms,
                "last_cleared_unix_ms": record.last_cleared_unix_ms,
            }


external_changes_scanner = ExternalChangesScanner()

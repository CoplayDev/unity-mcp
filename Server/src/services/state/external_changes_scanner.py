from __future__ import annotations

import asyncio
import json
import os
import time
from dataclasses import dataclass, field
from pathlib import Path
from typing import Iterable


def _now_unix_ms() -> int:
    return int(time.time() * 1000)


def _in_pytest() -> bool:
    # Keep scanner inert during the Python integration suite unless explicitly invoked.
    return bool(os.environ.get("PYTEST_CURRENT_TEST"))


@dataclass
class ExternalChangesState:
    project_root: str | None = None
    last_scan_unix_ms: int | None = None
    last_seen_mtime_ns: int | None = None
    dirty: bool = False
    revision: int = 0  # File timestamps can repeat after a baseline reset.
    pending_refreshes: int = 0  # In flight or unconfirmed for the current edit.
    dirty_since_unix_ms: int | None = None
    external_changes_last_seen_unix_ms: int | None = None
    last_cleared_unix_ms: int | None = None
    scan_lock: asyncio.Lock = field(default_factory=asyncio.Lock, repr=False, compare=False)


class ExternalChangesScanner:
    """
    Lightweight external-changes detector using recursive max-mtime scan.

    This is intentionally conservative:
    - It only marks dirty when it sees a strictly newer mtime than the baseline.
    - It scans at most once per scan_interval_ms per instance to keep overhead bounded.
    """

    def __init__(self, *, scan_interval_ms: int = 1500, max_entries: int = 20000):
        self._states: dict[str, ExternalChangesState] = {}
        self._scan_interval_ms = int(scan_interval_ms)
        self._max_entries = int(max_entries)

    def _get_state(self, instance_id: str) -> ExternalChangesState:
        if instance_id not in self._states:
            self._states[instance_id] = ExternalChangesState()
        return self._states[instance_id]

    def set_project_root(self, instance_id: str, project_root: str | None) -> None:
        st = self._states.get(instance_id)
        if project_root and (st is None or st.project_root != project_root):
            self._states[instance_id] = ExternalChangesState(project_root=project_root)

    def pending_change(self, instance_id: str | None) -> ExternalChangesState | None:
        state = self._states.get(instance_id) if instance_id else None
        return state if state and state.dirty else None

    def clear_dirty(self, instance_id: str) -> None:
        st = self._get_state(instance_id)
        st.dirty = False
        st.revision += 1
        st.pending_refreshes = 0
        st.dirty_since_unix_ms = None
        st.last_cleared_unix_ms = _now_unix_ms()
        # Preserve last_seen_mtime_ns so the next poll can detect intervening edits.

    def _newest_in(self, roots: Iterable[Path], log_dir: Path) -> int:
        newest = 0
        entries = 0
        for root in roots:
            for directory, dirs, files in os.walk(root):
                entries += 1
                if entries > self._max_entries:
                    return newest
                parent = Path(directory)
                dirs[:] = [d for d in dirs if not d.startswith(".")
                           and d.lower() not in {"library", "temp", "logs", "obj", "node_modules"}
                           and parent / d != log_dir]
                for name in files:
                    if name.startswith(".") or (name.startswith("~UnityDirMonSyncFile~") and name.endswith("~")):
                        continue
                    if name == "Log.meta" and parent == log_dir.parent:
                        continue
                    entries += 1
                    if entries > self._max_entries:
                        return newest
                    try:
                        newest = max(newest, os.stat(os.path.join(directory, name)).st_mtime_ns)
                    except OSError:
                        continue
        return newest

    @staticmethod
    def _local_packages(packages: Path) -> Iterable[Path]:
        try:
            manifest = json.loads((packages / "manifest.json").read_text(encoding="utf-8"))
        except (OSError, ValueError):
            return
        deps = manifest.get("dependencies") if isinstance(manifest, dict) else None
        if isinstance(deps, dict):
            for version in deps.values():
                if isinstance(version, str) and version.strip().startswith("file:"):
                    path = version.strip().removeprefix("file:").strip()
                    if path and "\x00" not in path:
                        yield packages / path

    def _scan_paths_max_mtime_ns(self, root: Path) -> int:
        # Bound each group separately so large Assets trees cannot starve the rest.
        # All local dependencies share one budget.
        assets, packages = root / "Assets", root / "Packages"
        groups = ([assets], [root / "ProjectSettings"], [packages], self._local_packages(packages))
        log_dir = assets / "UnityMCP" / "Log"
        return max(self._newest_in(group, log_dir) for group in groups)

    async def update_and_get(self, instance_id: str) -> dict[str, int | bool | None]:
        st = self._get_state(instance_id)
        # Concurrent preflights need the same fresh result. Only filesystem work
        # leaves the event loop, never refresh bookkeeping or editor state.
        async with st.scan_lock:
            last = st.last_scan_unix_ms
            due = last is None or _now_unix_ms() - last >= self._scan_interval_ms
            if due and st.project_root and not _in_pytest():
                newest = await asyncio.to_thread(self._scan_paths_max_mtime_ns, Path(st.project_root))
                st.last_scan_unix_ms = _now_unix_ms()
                if st.last_seen_mtime_ns is not None and newest > st.last_seen_mtime_ns:
                    st.external_changes_last_seen_unix_ms = st.last_scan_unix_ms
                    st.revision += 1
                    st.pending_refreshes = 0
                    if not st.dirty:
                        st.dirty = True
                        st.dirty_since_unix_ms = st.last_scan_unix_ms
                st.last_seen_mtime_ns = newest

        st = self._states[instance_id]
        return {
            "external_changes_dirty": st.dirty,
            "external_changes_last_seen_unix_ms": st.external_changes_last_seen_unix_ms,
            "dirty_since_unix_ms": st.dirty_since_unix_ms,
            "last_cleared_unix_ms": st.last_cleared_unix_ms,
        }


external_changes_scanner = ExternalChangesScanner()

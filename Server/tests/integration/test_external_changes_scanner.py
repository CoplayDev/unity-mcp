import os
import threading
import time
from collections.abc import Iterator
from pathlib import Path

import pytest
from watchfiles import Change, watch

from services.state import external_changes_scanner as scanner
from services.state.external_changes_scanner import ExternalChangesScanner


@pytest.fixture
def project(tmp_path: Path) -> Path:
    root = tmp_path / "Project"
    for name in ("Assets", "Packages", "ProjectSettings"):
        (root / name).mkdir(parents=True)
    return root


@pytest.fixture
def monitor(monkeypatch: pytest.MonkeyPatch) -> Iterator[ExternalChangesScanner]:
    monkeypatch.setattr(scanner, "_in_pytest", lambda: False)
    monkeypatch.setattr(scanner.config, "http_remote_hosted", False)
    instance = ExternalChangesScanner()
    yield instance
    workers = [s.worker for s in instance._states.values() if s.worker]
    instance.close_all()
    for worker in workers:
        worker.join(timeout=5)
        assert not worker.is_alive()


def test_detects_changes_and_clears(
    project: Path, monitor: ExternalChangesScanner, monkeypatch: pytest.MonkeyPatch,
) -> None:
    # The first timeout confirms native registration, without sleeping for a guessed interval.
    ready = threading.Event()
    restarted = threading.Event()

    def observe(*args, **kwargs) -> Iterator[set[tuple[Change, str]]]:
        registered = ready if pkg in args else restarted
        for batch in watch(*args, **kwargs, yield_on_timeout=True, rust_timeout=100):
            registered.set()
            yield batch

    monkeypatch.setattr(scanner, "watch", observe)
    pkg = project.parent / "ExternalPkg"
    pkg.mkdir()
    manifest = project / "Packages" / "manifest.json"
    manifest.write_text('{"dependencies":{"com.example.pkg":"file:../../ExternalPkg"}}')
    target = pkg / "Example.cs"
    target.write_text("// v1")
    # Polling backends can compare mtimes at whole-second resolution.
    earlier = time.time() - 10
    for path in (target, manifest):
        os.utime(path, (earlier, earlier))
    monitor.set_project_root("test", str(project))
    assert ready.wait(5)
    assert not monitor.update_and_get("test")["external_changes_dirty"]

    def wait_for_change() -> None:
        deadline = time.monotonic() + 6
        while time.monotonic() < deadline:
            snapshot = monitor.update_and_get("test")
            if snapshot["external_changes_dirty"]:
                assert isinstance(snapshot["dirty_since_unix_ms"], int)
                assert isinstance(snapshot["external_changes_last_seen_unix_ms"], int)
                return
            time.sleep(0.025)
        pytest.fail("File notification did not arrive")

    target.write_text("// v2")
    wait_for_change()
    monitor.clear_dirty("test", monitor.revision("test"))
    snapshot = monitor.update_and_get("test")
    assert not snapshot["external_changes_dirty"]
    assert isinstance(snapshot["last_cleared_unix_ms"], int)

    manifest.write_text('{"dependencies":{}}')
    wait_for_change()
    assert restarted.wait(5)
    monitor.clear_dirty("test", monitor.revision("test"))
    (project / "Assets" / "New.asset").touch()
    wait_for_change()


def test_state_reads_do_not_wait_for_disk(
    project: Path, monitor: ExternalChangesScanner, monkeypatch: pytest.MonkeyPatch,
) -> None:
    started = threading.Event()
    release = threading.Event()
    threads = []

    def slow_roots(root: Path) -> list[Path]:
        threads.append(threading.current_thread())
        started.set()
        release.wait(5)
        return [root / "Assets"]

    monkeypatch.setattr(scanner, "_watch_roots", slow_roots)
    try:
        monitor.set_project_root("test", str(project))
        assert started.wait(5)
        worker = monitor._states["test"].worker
        for _ in range(5):
            monitor.set_project_root("test", str(project))
            assert not monitor.update_and_get("test")["external_changes_dirty"]
        assert worker is monitor._states["test"].worker
        assert threads == [worker]
        assert worker is not threading.current_thread()
    finally:
        release.set()


def test_filters_editor_writes_and_hidden_paths(project: Path) -> None:
    assets = project / "Assets"
    log = assets / "UnityMCP" / "Log"
    for path in (log / "mcp.log", log.with_suffix(".meta"), assets / "~UnityDirMonSyncFile~1~",
                 assets / ".git" / "index", assets / "obj" / "build.txt"):
        assert not scanner._relevant(Change.deleted, path, [assets], log)
    assert scanner._relevant(Change.deleted, assets / "Example.cs", [assets], log)


def test_does_not_watch_remote_paths(
    project: Path, monitor: ExternalChangesScanner, monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setattr(scanner.config, "http_remote_hosted", True)
    monitor.set_project_root("remote", str(project))
    assert not monitor._states


def test_replacing_project_stops_old_worker(project: Path, monitor: ExternalChangesScanner) -> None:
    monitor.set_project_root("test", str(project))
    previous = monitor._states["test"]
    previous.mark_dirty()
    monitor.set_project_root("test", str(project.parent))
    assert previous.stop.is_set()
    assert previous.worker is not None
    previous.worker.join(timeout=5)
    assert not previous.worker.is_alive()
    assert not monitor.update_and_get("test")["external_changes_dirty"]


@pytest.mark.asyncio
async def test_watcher_survives_reconnect_but_stops_after_disconnect(
    monitor: ExternalChangesScanner, monkeypatch: pytest.MonkeyPatch,
) -> None:
    from transport.plugin_registry import PluginRegistry

    monkeypatch.setattr(scanner, "external_changes_scanner", monitor)
    registry = PluginRegistry()
    await registry.register("first", "Example", "123", "2022")
    state = monitor._get_state("Example@123")
    await registry.unregister("first")
    assert not state.stop.is_set()
    await registry.register("second", "Example", "123", "2022")
    registry._release_watcher("Example", "123")
    assert not state.stop.is_set()
    await registry.unregister("second")
    registry._release_watcher("Example", "123")
    assert state.stop.is_set()

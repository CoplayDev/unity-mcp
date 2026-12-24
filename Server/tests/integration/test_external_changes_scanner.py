import os
import threading
import time
from collections.abc import Iterator
from pathlib import Path

import pytest
from watchfiles import Change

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
    monkeypatch.setattr(scanner.config, "transport_mode", "stdio")
    monkeypatch.setattr(scanner.config, "http_remote_hosted", False)
    instance = ExternalChangesScanner()
    yield instance
    workers = [s.worker for s in instance._states.values() if s.worker]
    instance.close_all()
    for worker in workers:
        worker.join(timeout=5)
        assert not worker.is_alive()


def _wait_for_dirty(monitor: ExternalChangesScanner, expected: bool) -> None:
    deadline = time.monotonic() + 8
    while time.monotonic() < deadline:
        snapshot = monitor.update_and_get("test")
        if snapshot["external_changes_dirty"] is expected and monitor.revision("test") is not None:
            if expected:
                assert isinstance(snapshot["dirty_since_unix_ms"], int)
                assert isinstance(snapshot["external_changes_last_seen_unix_ms"], int)
            return
        time.sleep(0.025)
    pytest.fail(f"Expected dirty={expected}, got {snapshot}")


def _start_clean(monitor: ExternalChangesScanner, project: Path) -> None:
    # Give the fixture a distinct baseline even on coarse Windows clocks
    # and polling backends with whole-second timestamps.
    earlier = time.time() - 10
    for path in project.parent.rglob("*"):
        os.utime(path, (earlier, earlier))
    # utime itself updates the change timestamp, which cannot be backdated.
    time.sleep(0.03)
    monitor.set_project_root("test", str(project))
    _wait_for_dirty(monitor, False)


def test_detects_changes_and_clears(
    project: Path, monitor: ExternalChangesScanner, monkeypatch: pytest.MonkeyPatch,
) -> None:
    pkg = project.parent / "ExternalPkg"
    pkg.mkdir()
    manifest = project / "Packages" / "manifest.json"
    manifest.write_text('{"dependencies":{"com.example.pkg":"file:../../ExternalPkg"}}')
    monkeypatch.delenv("UNITY_MCP_WATCH_PACKAGES", raising=False)
    assert pkg not in scanner._watch_roots(project)
    monkeypatch.setenv("UNITY_MCP_WATCH_PACKAGES", str(pkg))
    target = pkg / "Example.cs"
    target.write_text("// v1")
    _start_clean(monitor, project)

    target.write_text("// v2")
    _wait_for_dirty(monitor, True)
    monitor.clear_dirty("test", monitor.revision("test"))
    snapshot = monitor.update_and_get("test")
    assert not snapshot["external_changes_dirty"]
    assert isinstance(snapshot["last_cleared_unix_ms"], int)

    manifest.write_text('{"dependencies":{}}')
    _wait_for_dirty(monitor, True)
    monitor.clear_dirty("test", monitor.revision("test"))
    (project / "Assets" / "New.asset").touch()
    _wait_for_dirty(monitor, True)


@pytest.mark.parametrize("missing_package", [True, False])
def test_watches_late_package_and_recreated_assets(
    project: Path, monitor: ExternalChangesScanner, monkeypatch: pytest.MonkeyPatch,
    missing_package: bool,
) -> None:
    monkeypatch.setattr(scanner, "_ROOT_CHECK_SECONDS", 0.1)
    target = project / "Assets"
    if missing_package:
        target = project.parent / "Late"
        monkeypatch.setenv("UNITY_MCP_WATCH_PACKAGES", str(target))
        (project / "Packages" / "manifest.json").write_text(
            '{"dependencies":{"com.example.pkg":"file:../../Late"}}')
    _start_clean(monitor, project)
    if not missing_package:
        target.rmdir()
        _wait_for_dirty(monitor, True)
        monitor.clear_dirty("test", monitor.revision("test"))
    target.mkdir()
    _wait_for_dirty(monitor, True)
    monitor.clear_dirty("test", monitor.revision("test"))
    (target / "Added.cs").touch()
    _wait_for_dirty(monitor, True)


def test_state_reads_do_not_wait_for_disk(
    project: Path, monitor: ExternalChangesScanner, monkeypatch: pytest.MonkeyPatch,
) -> None:
    started = threading.Event()
    release = threading.Event()
    threads = []
    target = project / "Assets" / "Example.cs"
    target.write_text("// before")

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
            assert monitor.update_and_get("test")["external_changes_dirty"] is None
        assert monitor.revision("test") is None
        target.write_text("// during registration")
        later = time.time() + 1
        os.utime(target, (later, later))
        assert worker is monitor._states["test"].worker
        assert threads == [worker]
        assert worker is not threading.current_thread()
    finally:
        release.set()
    _wait_for_dirty(monitor, True)


def test_watch_failures_invalidate_each_refresh(
    project: Path, monitor: ExternalChangesScanner, monkeypatch: pytest.MonkeyPatch,
) -> None:
    state = monitor._get_state("test")
    state.registering = True
    attempts = []
    revisions = []

    def failing_watch(*args, **kwargs) -> Iterator[set[tuple[Change, str]]]:
        attempts.append(kwargs["force_polling"])
        yield set()
        revisions.append(monitor.revision("test"))
        monitor.clear_dirty("test", revisions[-1])
        if len(attempts) == 2:
            state.stop.set()
        raise OSError("lost watch")

    monkeypatch.setattr(scanner, "watch", failing_watch)
    monkeypatch.setattr(state.stop, "wait", lambda _: None)
    scanner._watch_project(project, state, time.time_ns())
    assert len(attempts) == 2
    assert attempts[0] is not True and attempts[1] is True
    assert revisions[0].token is not revisions[1].token
    assert state.revision is not revisions[1].token
    assert state.dirty
    assert monitor.revision("test") is None


def test_failed_reconnect_allows_refresh_without_acknowledgement(
    project: Path, monitor: ExternalChangesScanner, monkeypatch: pytest.MonkeyPatch,
) -> None:
    monitor._get_state("test")
    monitor.retire("test")
    state = monitor._get_state("test")
    assert monitor.preflight_dirty("test", None) is None
    attempts = []

    def denied(*args, **kwargs):
        attempts.append(True)
        if len(attempts) == 2:
            state.stop.set()
        raise PermissionError("no access")

    monkeypatch.setattr(scanner, "watch", denied)
    monkeypatch.setattr(state.stop, "wait", lambda _: None)
    scanner._watch_project(project, state, time.time_ns())
    assert len(attempts) == 2
    assert monitor.preflight_dirty("test", None) is True
    assert monitor.revision("test") is None
    assert state.dirty


def test_recovering_watcher_exposes_pending_edit_without_acknowledging_it(
    monitor: ExternalChangesScanner,
) -> None:
    state = monitor._get_state("test")
    state.mark_dirty()
    before_failure = monitor.revision("test")
    state.mark_dirty(restarting=True)
    monitor.clear_dirty("test", before_failure)
    assert monitor.update_and_get("test")["external_changes_dirty"] is True
    assert monitor.revision("test") is None
    assert state.last_cleared_unix_ms is None


def test_retirement_rechecks_edits_between_dispatch_and_acknowledgement(
    project: Path, monitor: ExternalChangesScanner,
) -> None:
    target = project / "Assets" / "Example.cs"
    target.write_text("// old")
    state = monitor._get_state("test")
    state.project_root = project
    state.mark_dirty()
    revision = monitor.revision("test")
    # Hold back the notification until the original worker has been retired.
    time.sleep(0.03)
    target.write_text("// changed")
    time.sleep(0.03)
    monitor.clear_dirty("test", revision)
    assert not state.dirty
    monitor.retire("test")
    state.mark_dirty()
    monitor.set_project_root("test", str(project))
    _wait_for_dirty(monitor, True)


def test_startup_detects_overwrite_with_preserved_mtime(project: Path) -> None:
    assets = project / "Assets"
    log = assets / "UnityMCP" / "Log"
    # Exercise multiple batches of Windows directory entries.
    for i in range(64):
        (assets / f"Example{i}.cs").touch()
    target = assets / "Z.cs"
    target.write_text("// v1")
    old = target.stat()
    stop = threading.Event()
    # Separate the initial files and the overwrite by filesystem clock ticks.
    time.sleep(0.03)
    started = time.time_ns()
    assert not scanner._changed_during_startup([assets], log, started, stop)
    time.sleep(0.03)
    target.write_text("// v2")
    os.utime(target, ns=(old.st_atime_ns, old.st_mtime_ns))
    assert target.stat().st_mtime_ns == old.st_mtime_ns
    assert scanner._changed_during_startup([assets], log, started, stop)


def test_filters_editor_writes_and_hidden_paths(project: Path) -> None:
    assets = project / "Assets"
    log = assets / "UnityMCP" / "Log"
    for path in (log / "mcp.log", log.with_suffix(".meta"), assets / "~UnityDirMonSyncFile~1~",
                 assets / ".git" / "index", assets / "obj" / "build.txt"):
        assert not scanner._relevant(Change.deleted, path, [assets], log)
    assert scanner._relevant(Change.deleted, assets / "Example.cs", [assets], log)


def test_directory_moved_into_assets_is_not_filtered(project: Path) -> None:
    assets = project / "Assets"
    incoming = project / "Prefabs"
    incoming.mkdir()
    (incoming / "Example.prefab").touch()
    moved = incoming.rename(assets / incoming.name)
    log = assets / "UnityMCP" / "Log"
    # inotify can report just the directory, without any child events.
    assert scanner._relevant(Change.added, moved, [assets], log)
    assert not scanner._relevant(Change.modified, moved, [assets], log)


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
    assert monitor.update_and_get("test")["external_changes_dirty"] is None


@pytest.mark.asyncio
async def test_watcher_survives_reconnect_but_stops_after_disconnect(
    project: Path, monitor: ExternalChangesScanner, monkeypatch: pytest.MonkeyPatch,
) -> None:
    from transport.plugin_registry import PluginRegistry

    monkeypatch.setattr(scanner, "external_changes_scanner", monitor)
    monkeypatch.setattr(scanner.config, "transport_mode", "http")
    monkeypatch.setenv("UNITY_MCP_WATCH_PROJECTS", str(project))
    monitor.configure_http_roots("localhost", None)
    registry = PluginRegistry()
    await registry.register("first", "Example", "123", "2022", str(project))
    monitor.set_project_root("Example@123", str(project))
    state = monitor._get_state("Example@123")
    state.mark_dirty()
    revision = monitor.revision("Example@123")
    await registry.unregister("first")
    first_timeout = registry._watcher_cleanup["123"]
    assert not state.stop.is_set()
    await registry.register("second", "Example", "123", "2022", str(project))
    assert first_timeout.cancelled()
    assert not state.stop.is_set()
    await registry.unregister("second")
    assert not registry._watcher_cleanup["123"].cancelled()
    registry._release_watcher("123")
    assert "123" not in registry._watcher_cleanup
    assert state.stop.is_set()
    assert state.worker is not None
    state.worker.join(timeout=5)
    assert not state.worker.is_alive()
    await registry.register("third", "Example", "123", "2022", str(project))
    monitor.set_project_root("Example@123", str(project))
    monitor.clear_dirty("Example@123", revision)
    assert monitor.update_and_get("Example@123")["external_changes_dirty"] is True
    assert monitor._get_state("Example@123").revision is not revision.token


@pytest.mark.asyncio
@pytest.mark.parametrize("during_grace", [False, True])
async def test_http_rename_keeps_one_watcher_and_releases_it(
    project: Path, monitor: ExternalChangesScanner, monkeypatch: pytest.MonkeyPatch, during_grace: bool,
) -> None:
    from transport.plugin_registry import PluginRegistry

    monkeypatch.setattr(scanner.config, "transport_mode", "http")
    monkeypatch.setattr(scanner, "external_changes_scanner", monitor)
    monkeypatch.delenv("UNITY_MCP_WATCH_PROJECTS", raising=False)
    pidfile = project / "Library" / "MCPForUnity" / "RunState" / "mcp_http_8080.pid"
    monitor.configure_http_roots("127.0.0.1", str(pidfile))
    registry = PluginRegistry()
    await registry.register("a", "Before", "123", "2022", str(project))
    monitor.set_project_root("Before@123", str(project))
    state = monitor._get_state("Before@123")
    assert state.worker is not None
    if during_grace:
        await registry.unregister("a")
    await registry.register("b", "After", "123", "2022", str(project))
    monitor.set_project_root("After@123", str(project))
    assert monitor._get_state("After@123") is state
    await registry.unregister("b")
    registry._release_watcher("123")
    state.worker.join(timeout=5)
    assert not state.worker.is_alive()


@pytest.mark.asyncio
async def test_http_watcher_owns_one_checkpoint_per_root(
    project: Path, monitor: ExternalChangesScanner, monkeypatch: pytest.MonkeyPatch,
) -> None:
    from transport.plugin_registry import PluginRegistry

    monkeypatch.setattr(scanner.config, "transport_mode", "http")
    monkeypatch.setenv("UNITY_MCP_WATCH_PROJECTS", str(project))
    monkeypatch.setattr(scanner, "external_changes_scanner", monitor)
    monitor.configure_http_roots("localhost", None)
    registry = PluginRegistry()
    await registry.register("one", "Example", "123", "2022", str(project))
    monitor.set_project_root("Example@123", str(project))
    owner = monitor._get_state("Example@123")
    owner.mark_dirty()

    for alias in ("extra", "other@123"):
        await registry.register(alias, "Alias", alias, "2022", str(project))
        monitor.set_project_root(f"Alias@{alias}", str(project))
        await registry.unregister(alias)
        registry._release_watcher(alias)
        assert not owner.stop.is_set()
        assert len(monitor._states) == 1
        assert monitor.update_and_get("Example@123")["external_changes_dirty"] is True

    await registry.unregister("one")
    registry._release_watcher("123")
    assert owner.stop.is_set()
    assert owner.worker is not None
    owner.worker.join(timeout=5)
    await registry.register("two", "Example", "456", "2022", str(project))
    monitor.set_project_root("Example@456", str(project))
    assert len(monitor._states) == 1
    assert monitor.update_and_get("Example@456")["external_changes_dirty"] is True


def test_http_requires_local_authorization_for_projects_and_packages(
    project: Path, monitor: ExternalChangesScanner, monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setattr(scanner.config, "transport_mode", "http")
    monkeypatch.setenv("UNITY_MCP_WATCH_PROJECTS", str(project))
    monkeypatch.delenv("UNITY_MCP_WATCH_PACKAGES", raising=False)
    other = project.parent / "Package"
    other.mkdir()
    (project / "Packages" / "manifest.json").write_text(
        '{"dependencies":{"com.example":"file:../../Package"}}')
    monitor.configure_http_roots("0.0.0.0", None)
    monitor.bind_http_project("123", str(project))
    monitor.set_project_root("Test@123", str(project))
    assert monitor.revision("Test@123") is None
    assert monitor.update_and_get("Test@123")["external_changes_dirty"] is None
    assert not monitor._states
    monitor.configure_http_roots("localhost", None)
    monitor.bind_http_project("123", str(other))
    monitor.set_project_root("Test@123", str(other))
    monitor.bind_http_project("123", str(project))
    monitor.set_project_root("Test@123", str(other))
    assert monitor.update_and_get("Test@123")["external_changes_dirty"] is None
    assert not monitor._states
    assert other not in scanner._watch_roots(project)
    monkeypatch.setenv("UNITY_MCP_WATCH_PACKAGES", str(other))
    assert other in scanner._watch_roots(project)
    monitor.set_project_root("Test@123", str(project))
    state = monitor._get_state("Test@123")
    assert state.worker is not None
    monitor.bind_http_project("123", str(other))
    state.worker.join(timeout=5)
    assert not state.worker.is_alive()


def test_http_manual_launch_rejects_redirected_watch_roots(
    project: Path, monitor: ExternalChangesScanner, monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setattr(scanner.config, "transport_mode", "http")
    monkeypatch.delenv("UNITY_MCP_WATCH_PROJECTS", raising=False)
    monkeypatch.chdir(project)
    monitor.configure_http_roots("::1", None)
    monitor.bind_http_project("abc", str(project))
    assert monitor._http_candidates["abc"] == project
    assert not monitor._http_bindings
    other = project.parent / "Elsewhere"
    other.mkdir()
    link = project / "LinkedPackage"
    try:
        link.symlink_to(other, target_is_directory=True)
    except OSError:
        pytest.skip("Creating directory symlinks is unavailable")
    assert scanner._root_ids([link]) == {}
    monkeypatch.setenv("UNITY_MCP_WATCH_PACKAGES", str(link))
    (project / "Packages" / "manifest.json").write_text(
        '{"dependencies":{"com.example":"file:../LinkedPackage"}}')
    assert other not in scanner._watch_roots(project)


def test_verified_editors_share_one_watcher_but_acknowledge_independently(
    project: Path, monitor: ExternalChangesScanner, monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setattr(scanner.config, "transport_mode", "http")
    monkeypatch.setenv("UNITY_MCP_WATCH_PROJECTS", str(project))
    monitor.configure_http_roots("localhost", None)
    monitor.bind_http_project("first", str(project))
    monitor.bind_http_project("second", str(project))
    monitor.set_project_root("A@first", str(project.parent))
    monitor.set_project_root("B@second", str(project))
    assert monitor._http_bindings == {"second": project}
    monitor.set_project_root("A@first", str(project))
    state = monitor._get_state("B@second")
    assert state is monitor._get_state("A@first")
    worker = state.worker
    assert worker is not None
    state.mark_dirty()
    monitor.clear_dirty("B@second", monitor.revision("B@second"))
    assert monitor.preflight_dirty("A@first", None) is True
    assert monitor.preflight_dirty("B@second", None) is False
    assert monitor.update_and_get("A@first")["external_changes_dirty"] is True
    assert monitor.update_and_get("B@second")["external_changes_dirty"] is False
    monitor.release_http_project("second")
    assert not state.stop.is_set()
    assert monitor._http_bindings == {"first": project}
    assert len(monitor._states) == 1
    monitor.clear_dirty("A@first", monitor.revision("A@first"))
    assert not state.dirty
    monitor.release_http_project("first")
    worker.join(timeout=5)
    assert not worker.is_alive()


def test_http_refresh_history_is_private_and_pending_work_survives_release(
    project: Path, monitor: ExternalChangesScanner, monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setattr(scanner.config, "transport_mode", "http")
    monkeypatch.setenv("UNITY_MCP_WATCH_PROJECTS", str(project))
    monitor.configure_http_roots("localhost", None)

    def attach(key: str) -> None:
        monitor.bind_http_project(key, str(project))
        monitor.set_project_root(key, str(project))

    attach("test")
    root = monitor._get_state("test")
    root.mark_dirty()
    monitor.clear_dirty("test", monitor.revision("test"))
    first = monitor.update_and_get("test")
    assert first["last_cleared_unix_ms"] is not None
    assert first["external_changes_last_seen_unix_ms"] is not None
    attach("second")
    other = monitor.update_and_get("second")
    assert other["external_changes_last_seen_unix_ms"] is None
    assert other["last_cleared_unix_ms"] is None
    assert other["dirty_since_unix_ms"] is None

    root.mark_dirty()
    monitor.clear_dirty("test", monitor.revision("test"))
    first_clear = monitor.update_and_get("test")["last_cleared_unix_ms"]
    time.sleep(0.03)
    monitor.clear_dirty("second", monitor.revision("second"))
    assert monitor.update_and_get("second")["last_cleared_unix_ms"] > first_clear
    assert monitor.update_and_get("test")["last_cleared_unix_ms"] == first_clear

    root.mark_dirty()
    stale = monitor.revision("second")
    monitor.release_http_project("second")
    monitor.clear_dirty("test", monitor.revision("test"))
    attach("second")
    monitor.clear_dirty("second", stale)
    assert monitor.preflight_dirty("second", None) is True
    assert monitor.preflight_dirty("test", None) is False
    assert monitor.update_and_get("second")["external_changes_dirty"] is True
    assert monitor.update_and_get("second")["last_cleared_unix_ms"] is None
    monitor.clear_dirty("second", monitor.revision("second"))
    assert monitor.preflight_dirty("second", None) is False


def test_stdio_follows_retargeted_project_alias(
    project: Path, monitor: ExternalChangesScanner, monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setattr(scanner, "_ROOT_CHECK_SECONDS", 0.1)
    alias = project.parent / "Current"
    replacement = project.parent / "Other"
    (replacement / "Assets").mkdir(parents=True)
    try:
        alias.symlink_to(project, target_is_directory=True)
    except OSError:
        pytest.skip("Directory links not supported")
    time.sleep(0.03)
    monitor.set_project_root("test", str(alias))
    _wait_for_dirty(monitor, False)
    alias.unlink()
    alias.symlink_to(replacement, target_is_directory=True)
    _wait_for_dirty(monitor, True)
    monitor.clear_dirty("test", monitor.revision("test"))
    (replacement / "Assets" / "New.cs").touch()
    _wait_for_dirty(monitor, True)


@pytest.mark.parametrize("transport", ["http", "stdio", "launcher"])
def test_project_opened_through_approved_ancestor_alias(
    project: Path, monitor: ExternalChangesScanner, monkeypatch: pytest.MonkeyPatch, transport: str,
) -> None:
    alias = project.parent / "Alias"
    try:
        alias.symlink_to(project.parent, target_is_directory=True)
    except OSError:
        pytest.skip("Directory links not supported")
    path = alias / project.name
    if transport != "stdio":
        monkeypatch.setattr(scanner.config, "transport_mode", "http")
        pidfile = path / "Library" / "MCPForUnity" / "RunState" / "mcp_http_8080.pid"
        monkeypatch.setenv("UNITY_MCP_WATCH_PROJECTS", str(project if transport == "launcher" else path))
        monitor.configure_http_roots("localhost", str(pidfile) if transport == "launcher" else None)
        monitor.bind_http_project("test", str(path))
    time.sleep(0.03)
    monitor.set_project_root("test", str(path))
    _wait_for_dirty(monitor, False)
    (project / "Assets" / "Local.asset").touch()
    _wait_for_dirty(monitor, True)


def test_http_watcher_skips_nested_links_and_tracks_new_directories(
    project: Path, monitor: ExternalChangesScanner, monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setattr(scanner.config, "transport_mode", "http")
    monkeypatch.setenv("UNITY_MCP_WATCH_PROJECTS", str(project))
    monkeypatch.setenv("WATCHFILES_POLL_DELAY_MS", "75")
    monitor.configure_http_roots("localhost", None)
    monitor.bind_http_project("test", str(project))
    outside = project.parent / "Other"
    outside.mkdir()
    nested = project / "Assets" / "Nested"
    nested.mkdir()
    try:
        (nested / "Linked").symlink_to(outside, target_is_directory=True)
    except OSError:
        pytest.skip("Creating directory symlinks is unavailable")
    registrations = []
    watch = scanner.watch

    def record(*paths, **kwargs):
        registrations.append((set(paths), kwargs["recursive"]))
        return watch(*paths, **kwargs)

    monkeypatch.setattr(scanner, "watch", record)
    _start_clean(monitor, project)
    paths, recursive = registrations[0]
    assert nested / "Linked" not in paths and outside not in paths
    if not recursive:
        assert nested in paths
    (outside / "Unrelated.cs").touch()
    time.sleep(0.5)
    assert monitor.update_and_get("test")["external_changes_dirty"] is False
    added = nested / "New"
    added.mkdir()
    _wait_for_dirty(monitor, True)
    monitor.clear_dirty("test", monitor.revision("test"))
    (added / "Local.cs").touch()
    _wait_for_dirty(monitor, True)


def test_permission_denied_skips_only_unreadable_directory(
    project: Path, monitor: ExternalChangesScanner, monkeypatch: pytest.MonkeyPatch,
) -> None:
    assets = project / "Assets"
    denied = assets / "Denied"
    sibling = assets / "Readable"
    denied.mkdir()
    sibling.mkdir()
    original = scanner._scan_directory

    def scan(directory: Path):
        if directory == denied:
            raise PermissionError(directory)
        return original(directory)

    monkeypatch.setattr(scanner, "_scan_directory", scan)
    monkeypatch.delenv("WATCHFILES_IGNORE_PERMISSION_DENIED", raising=False)
    log = assets / "UnityMCP" / "Log"
    with pytest.raises(PermissionError):
        scanner._watch_directories([assets], log, threading.Event())
    monkeypatch.setenv("WATCHFILES_IGNORE_PERMISSION_DENIED", "1")
    monkeypatch.setenv("WATCHFILES_FORCE_POLLING", "true")
    monkeypatch.setenv("WATCHFILES_POLL_DELAY_MS", "75")
    assert scanner._watch_directories([assets], log, threading.Event()) == {assets, sibling}
    assert scanner._watch_directories([denied], log, threading.Event()) == set()
    _start_clean(monitor, project)
    (sibling / "New.asset").touch()
    _wait_for_dirty(monitor, True)


@pytest.mark.asyncio
async def test_tcp_retirement_reconciles_edits_made_while_disconnected(
    project: Path, monitor: ExternalChangesScanner, monkeypatch: pytest.MonkeyPatch,
) -> None:
    from transport.legacy.port_discovery import PortDiscovery
    from types import SimpleNamespace

    _start_clean(monitor, project)
    monitor.set_project_root("other", str(project.parent))
    worker = monitor._states["test"].worker
    other = monitor._states["other"]
    caller = threading.current_thread()

    def discover() -> list[SimpleNamespace]:
        assert threading.current_thread() is not caller
        return [SimpleNamespace(id="other")]

    monkeypatch.setattr(PortDiscovery, "discover_all_unity_instances", discover)
    await monitor.retire_missing_tcp()
    assert worker is not None
    worker.join(timeout=5)
    assert not worker.is_alive()
    assert not other.stop.is_set()
    assert monitor.update_and_get("test")["external_changes_dirty"] is None

    (project / "Assets" / "Offline.cs").touch()
    monitor.set_project_root("test", str(project))
    _wait_for_dirty(monitor, True)
    monitor.clear_dirty("test", monitor.revision("test"))
    _wait_for_dirty(monitor, False)

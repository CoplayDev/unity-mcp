import asyncio
import os
import threading
from pathlib import Path

import pytest

from services.state.external_changes_scanner import ExternalChangesScanner


@pytest.mark.asyncio
async def test_scan_detects_edits_between_refresh_and_next_poll(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.delenv("PYTEST_CURRENT_TEST")
    assets = tmp_path / "Assets"
    log = assets / "UnityMCP/Log/mcp.log"
    log.parent.mkdir(parents=True)
    asset = assets / "file.asset"
    asset.touch()
    scanner = ExternalChangesScanner(scan_interval_ms=0)
    scanner.set_project_root("editor", str(tmp_path))

    assert not (await scanner.update_and_get("editor"))["external_changes_dirty"]
    timestamp = asset.stat().st_mtime + 10
    for ignored in (log, log.parent.with_suffix(".meta"), assets / "~UnityDirMonSyncFile~1~"):
        ignored.touch()
        os.utime(ignored, (timestamp, timestamp))
    assert not (await scanner.update_and_get("editor"))["external_changes_dirty"]

    for stamp in (timestamp, timestamp + 10):
        os.utime(asset, (stamp, stamp))
        state = await scanner.update_and_get("editor")
        assert state["external_changes_dirty"] and state["dirty_since_unix_ms"]
        scanner.clear_dirty("editor")
    cleared = await scanner.update_and_get("editor")
    assert not cleared["external_changes_dirty"] and cleared["last_cleared_unix_ms"]


@pytest.mark.asyncio
async def test_large_assets_tree_does_not_hide_other_roots(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.delenv("PYTEST_CURRENT_TEST")
    project = tmp_path / "Project"
    for folder in ("Assets", "ProjectSettings", "Packages"):
        (project / folder).mkdir(parents=True)
    for i in range(8):
        (project / "Assets" / str(i)).touch()
    settings = project / "ProjectSettings/TagManager.asset"
    settings.touch()
    package = tmp_path / "Local/Editor/script.cs"
    package.parent.mkdir(parents=True)
    package.touch()
    manifest = project / "Packages/manifest.json"
    manifest.write_text('{"dependencies":{"demo":"file:../../Local"}}')

    scanner = ExternalChangesScanner(scan_interval_ms=0, max_entries=4)
    scanner.set_project_root("editor", str(project))
    assert not (await scanner.update_and_get("editor"))["external_changes_dirty"]
    for i, target in enumerate((settings, manifest, package), 1):
        stamp = manifest.stat().st_mtime + 10 * i
        os.utime(target, (stamp, stamp))
        assert (await scanner.update_and_get("editor"))["external_changes_dirty"], target
        scanner.clear_dirty("editor")


@pytest.mark.asyncio
async def test_concurrent_reads_share_one_scan_off_the_event_loop(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.delenv("PYTEST_CURRENT_TEST")
    scanner = ExternalChangesScanner()
    scanner.set_project_root("editor", str(tmp_path))
    loop_thread = threading.get_ident()
    workers = []

    def scan(root: Path) -> int:
        workers.append(threading.get_ident())
        return 1

    monkeypatch.setattr(scanner, "_scan_paths_max_mtime_ns", scan)
    await asyncio.gather(scanner.update_and_get("editor"), scanner.update_and_get("editor"))
    assert len(workers) == 1 and workers[0] != loop_thread

"""Offline checks for launch, reuse and stale entries in a shared bridge registry."""
from datetime import datetime, timezone
import json
from pathlib import Path
import sys
from types import SimpleNamespace
from unittest.mock import Mock

import pytest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import local_harness as lh


def _heartbeat(folder, project, key="1234abcd", **overrides):
    stamp = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%f0Z")
    data = dict(unity_port=6401, reason="ready", reloading=False, last_heartbeat=stamp,
                project_path=str(project / "Assets"))
    path = folder / f"unity-mcp-status-{key}.json"
    path.write_text(json.dumps({**data, **overrides}))
    return path


@pytest.mark.parametrize("invalid", [
    {"reason": "port_busy"}, {"reason": "starting"}, {"reason": "start_failed"},
    {"reason": "stopped"}, {"reason": "reloading"}, {"reloading": True},
    {"last_heartbeat": "2021-01-01T00:00:00.0000000Z"}, {"last_heartbeat": None},
    {"last_heartbeat": "not a timestamp"}, {"unity_port": -1}, {"unity_port": 65536},
    {"unity_port": True},
])
def test_unready_or_stale_status_never_probes_a_listener(tmp_path, monkeypatch, invalid):
    _heartbeat(tmp_path, tmp_path, **invalid)
    monkeypatch.setattr(lh, "_live_project_matches", Mock(side_effect=AssertionError("unexpected probe")))
    assert lh._ready_for_project(tmp_path, tmp_path) is None


def test_launch_waits_for_this_project_to_bind_the_fallback_port(tmp_path, monkeypatch):
    project = tmp_path / "one" / "Same"
    _heartbeat(tmp_path, project, reason="port_busy", unity_port=6400)
    _heartbeat(tmp_path, tmp_path / "two" / "Same", key="fedcba98", unity_port=6400)
    probe = Mock(return_value=True)
    monkeypatch.setattr(lh, "_live_project_matches", probe)
    monkeypatch.setattr(lh.time, "sleep", lambda _: _heartbeat(tmp_path, project))
    launcher = Mock()
    now = lh.time.time()
    ready = lh.wait_for_ready(launcher, lh.Handle(), tmp_path, 10, now - 1, now + 10, project)
    assert ready.instance_id == "Same@1234abcd"
    assert ready.port == 6401
    probe.assert_called_once_with(6401, project.resolve(), tmp_path / "unity-mcp-status-1234abcd.json")


def test_relaunch_cannot_use_the_previous_process_heartbeat(tmp_path, monkeypatch):
    _heartbeat(tmp_path, tmp_path)
    monkeypatch.setattr(lh, "_live_project_matches", Mock(side_effect=AssertionError("unexpected probe")))
    assert lh._ready_for_project(tmp_path, tmp_path, launched_at=lh.time.time() + 1) is None


@pytest.mark.parametrize("matches", [False, True])
def test_reuse_verifies_live_owner_on_exact_port_before_smoke(tmp_path, monkeypatch, matches):
    project = tmp_path / "new" / "Same"
    _heartbeat(tmp_path, project)
    conn = Mock()
    actual = project if matches else tmp_path / "other" / "Same"
    conn.send_command.return_value = {"success": True, "data": {"projectRoot": str(actual)}}
    factory = Mock(return_value=conn)
    monkeypatch.setitem(sys.modules, "transport.legacy.unity_connection", SimpleNamespace(UnityConnection=factory))
    monkeypatch.setattr(lh.signal, "signal", Mock())
    monkeypatch.setattr(lh, "compile_probe", Mock(return_value=True))
    monkeypatch.setenv("UNITY_MCP_STATUS_DIR", "original")
    monkeypatch.setenv("UNITY_MCP_DEFAULT_INSTANCE", "original")
    smoke = Mock(return_value=lh.LegOutcome("smoke", "pass", True))
    monkeypatch.setattr(lh, "run_smoke_leg", smoke)
    rc = lh.main(["--reuse", "--project-path", str(project), "--legs", "smoke",
                  "--status-dir", str(tmp_path), "--reports", str(tmp_path),
                  "--junit", str(tmp_path / "smoke.xml")])
    assert rc == (0 if matches else 2)
    assert smoke.called is matches
    factory.assert_called_once_with(host="127.0.0.1", port=6401,
                                    status_file=tmp_path / "unity-mcp-status-1234abcd.json")
    assert conn.send_command.call_args.args == ("get_project_info", {})
    conn.disconnect.assert_called_once()


def test_docker_runs_never_force_remove_another_container(tmp_path, monkeypatch):
    run = Mock()
    monkeypatch.setattr(lh.subprocess, "run", run)
    launcher = lh.DockerLauncher(SimpleNamespace())
    other = lh.DockerLauncher(SimpleNamespace())
    assert launcher.container != other.container
    handle = launcher.launch("editor", tmp_path, tmp_path, tmp_path / "editor.log", [])
    launcher.teardown(lh.Handle(container=other.container))
    assert run.call_count == 1
    argv = run.call_args.args[0]
    assert argv[argv.index("--name") + 1] == handle.container
    launcher.teardown(handle)
    assert run.call_args.args[0] == ["docker", "rm", "-f", handle.container]


def test_reuse_identity_error_fails_closed_and_writes_setup_report(tmp_path, monkeypatch):
    import xml.etree.ElementTree as ET

    project = tmp_path / "Project"
    _heartbeat(tmp_path, project)
    conn = Mock()
    conn.send_command.side_effect = ValueError("invalid bridge envelope")
    monkeypatch.setitem(sys.modules, "transport.legacy.unity_connection",
                        SimpleNamespace(UnityConnection=Mock(return_value=conn)))
    monkeypatch.setattr(lh.signal, "signal", Mock())
    smoke = Mock()
    monkeypatch.setattr(lh, "run_smoke_leg", smoke)
    rc = lh.main(["--reuse", "--project-path", str(project), "--legs", "smoke",
                  "--status-dir", str(tmp_path), "--reports", str(tmp_path),
                  "--junit", str(tmp_path / "smoke.xml")])
    assert rc == 2
    smoke.assert_not_called()
    assert ET.parse(tmp_path / "junit-all.xml").find(".//testcase[@name='setup.reuse']/failure") is not None

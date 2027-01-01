"""Prevent an unnamed dirty smoke scene from silently cancelling UTF in batch mode."""
import subprocess
import sys
from pathlib import Path

import pytest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import local_harness as lh


@pytest.mark.parametrize("argv", [
    ["--project-path", "consumer"], ["--ci", "--project-path", "consumer"],
    ["--reuse"], ["--ci", "--reuse"], ["--keep-alive"],
])
def test_scene_preparation_does_not_touch_user_editors(argv):
    def unexpected(*args, **kwargs):
        pytest.fail("must not save or replace existing project scenes")

    assert lh.prepare_harness_scene(lh.build_arg_parser().parse_args(argv), "inst@hash", [], send=unexpected)


@pytest.mark.parametrize("argv", [[], ["--ci"]])
def test_owned_test_project_creates_unique_scene_through_the_selected_bridge(argv):
    calls = []

    def send(command, params, **kwargs):
        calls.append((command, params, kwargs))
        if params["action"] == "get_loaded_scenes":
            return {"success": True, "data": {"scenes": [{"isDirty": False}]}}
        return {"success": True}

    args = lh.build_arg_parser().parse_args(argv)
    scratch = []
    for _ in range(2):
        assert lh.prepare_harness_scene(args, "inst@hash", scratch, send=send)
    assert len(set(scratch)) == 2
    for command, params, kwargs in calls:
        assert command == "manage_scene"
        assert kwargs["instance_id"] == "inst@hash"
        assert params["action"] in ("get_loaded_scenes", "create")
        if params["action"] == "create":
            assert params["path"] == "Assets/Scenes"
            assert params["name"] in [path.stem for path in scratch]


@pytest.mark.parametrize("scenes", [[], [{}], [{"isDirty": False}, {"isDirty": True}]])
def test_dirty_or_unknown_loaded_scenes_cannot_be_replaced(scenes):
    def send(command, params, **kwargs):
        assert params["action"] == "get_loaded_scenes"
        return {"success": True, "data": {"scenes": scenes}}

    scratch = []
    assert not lh.prepare_harness_scene(lh.build_arg_parser().parse_args([]), "inst", scratch, send=send)
    assert not scratch


@pytest.mark.parametrize("raises", [False, True])
def test_ci_scene_failure_cannot_be_treated_as_ready(raises, capsys):
    def send(*args, **kwargs):
        if raises:
            raise RuntimeError("sensitive transport output")
        return {"success": False, "message": "save failed"}

    assert not lh.prepare_harness_scene(lh.build_arg_parser().parse_args(["--ci"]), "inst@hash", [], send=send)
    output = capsys.readouterr().out
    assert "tests were not started" in output
    assert "sensitive transport output" not in output


@pytest.mark.parametrize("fail_on_relaunch", [False, True])
def test_setup_failure_preserves_results_before_editor_teardown(tmp_path, monkeypatch, fail_on_relaunch):
    from types import SimpleNamespace
    import xml.etree.ElementTree as ET

    reports = tmp_path / "reports"
    snapshots = []
    launcher = SimpleNamespace(
        resolve_editor=lambda *_: lh.EditorSpec("fake-editor", "2021"),
        launch=lambda *_: lh.Handle(container="owned-editor", log_path="Editor.log"),
        tail_log=lambda *_: "scene setup diagnostics",
        teardown=lambda *_: snapshots.append((reports / "junit-all.xml").exists()),
    )
    monkeypatch.setenv("UNITY_IMAGE", "fake-image")
    monkeypatch.setattr(lh, "make_launcher", lambda *_: launcher)
    monkeypatch.setattr(lh, "wait_for_ready", lambda *_: lh.ReadyInfo(6400, "instance", "status.json"))
    monkeypatch.setattr(lh, "compile_probe", lambda *_: True)
    monkeypatch.setattr(lh.time, "sleep", lambda *_: None)
    monkeypatch.setattr(lh.signal, "signal", lambda *_: None)
    # main sets these in the process; monkeypatch restores their original values.
    monkeypatch.setenv("UNITY_MCP_STATUS_DIR", "test-original-status")
    monkeypatch.setenv("UNITY_MCP_DEFAULT_INSTANCE", "test-original-instance")
    preparations = iter([True, False] if fail_on_relaunch else [False])
    monkeypatch.setattr(lh, "prepare_harness_scene", lambda *_: next(preparations))

    def passed_leg(name):
        return lh.LegOutcome(name, "pass", True, "passed", 0,
                             lh.JUnitSuite(name=name, cases=[lh.JUnitCase(name=f"{name}.passed")]))

    monkeypatch.setattr(lh, "run_smoke_leg", lambda *_a, **_kw: passed_leg("smoke"))
    monkeypatch.setattr(lh, "run_utf_leg", lambda *_a, **_kw: passed_leg("editmode"))
    monkeypatch.setattr(lh, "run_playmode_with_retry", lambda *_a, **kw: kw["relaunch"]())
    result = lh.main(["--ci", "--project-path", str(tmp_path / "project"),
                      "--status-dir", str(tmp_path / "status"), "--reports", str(reports),
                      "--junit", str(reports / "junit-smoke.xml")])

    assert result == 2
    root = ET.parse(reports / "junit-all.xml").getroot()
    assert root.get("failures") == "1"
    assert root.get("tests") == "4"
    assert root.get("skipped") == ("1" if fail_on_relaunch else "3")
    assert root.find(".//testcase[@name='setup.scene']/failure") is not None
    assert snapshots[-1], "reports must exist before the failing Editor is removed"


@pytest.mark.parametrize("suffix", [".unity", ".unity.meta"])
def test_scene_preparation_never_claims_existing_files(tmp_path, monkeypatch, suffix):
    from uuid import UUID

    monkeypatch.setattr(lh, "REPO_ROOT", tmp_path)
    fixed = UUID(int=1)
    monkeypatch.setattr(lh.uuid, "uuid4", lambda: fixed)
    scenes = tmp_path / lh.DEFAULT_PROJECT_PATH / "Assets/Scenes"
    scenes.mkdir(parents=True)
    existing = scenes / f"__MCPHarness_{fixed.hex}{suffix}"
    existing.write_text("existing")

    def send(command, params, **kwargs):
        if params["action"] != "get_loaded_scenes":
            pytest.fail("must not dispatch a create for an existing path")
        return {"success": True, "data": {"scenes": [{"isDirty": False}]}}

    scratch = []
    assert not lh.prepare_harness_scene(lh.build_arg_parser().parse_args([]), "inst", scratch, send=send)
    assert not scratch
    assert existing.read_text() == "existing"


@pytest.mark.parametrize("lost_reply", [False, True])
def test_teardown_only_removes_scratch_assets_after_owned_editor_exits(tmp_path, monkeypatch, lost_reply):
    from types import SimpleNamespace
    from unittest.mock import Mock

    monkeypatch.setattr(lh, "REPO_ROOT", tmp_path)
    scenes = tmp_path / lh.DEFAULT_PROJECT_PATH / "Assets/Scenes"
    scenes.mkdir(parents=True)
    user_scene = scenes / "Existing.unity"
    user_scene.write_text("existing project scene")
    created = []

    def send(cmd, params, **kwargs):
        if params["action"] == "get_loaded_scenes":
            return {"success": True, "data": {"scenes": [{"isDirty": False}]}}
        assert params["action"] == "create"
        scene = scenes / (params["name"] + ".unity")
        created.extend([scene, scene.with_suffix(".unity.meta")])
        for asset in created:
            asset.write_text("scratch")
        if lost_reply:
            raise TimeoutError("reply lost after creating the scene")
        return {"success": True}

    monkeypatch.setitem(sys.modules, "transport.legacy.unity_connection",
                        SimpleNamespace(send_command_with_retry=send))
    launcher = Mock()
    launcher.tail_log.return_value = ""
    launcher.resolve_editor.return_value = lh.EditorSpec("editor", "2021")
    at_teardown = []
    launcher.teardown.side_effect = lambda *_: at_teardown.extend(asset.exists() for asset in created)
    monkeypatch.setattr(lh, "make_launcher", lambda *_: launcher)
    monkeypatch.setattr(lh, "wait_for_ready", lambda *_: lh.ReadyInfo(6401, "instance", "status.json"))
    monkeypatch.setattr(lh, "compile_probe", lambda *_: True)
    monkeypatch.setattr(lh.signal, "signal", Mock())
    monkeypatch.setenv("UNITY_MCP_STATUS_DIR", "original")
    monkeypatch.setenv("UNITY_MCP_DEFAULT_INSTANCE", "original")
    monkeypatch.setattr(lh, "run_utf_leg", Mock(return_value=lh.LegOutcome("editmode", "pass", True)))
    assert lh.main(["--no-warmup", "--legs", "editmode"]) == (2 if lost_reply else 0)
    assert at_teardown == [True, True]
    assert list(scenes.iterdir()) == [user_scene]
    assert user_scene.read_text() == "existing project scene"


@pytest.mark.parametrize("after_smoke", [False, True])
def test_watchdog_replaces_stale_reports_and_keeps_completed_legs(tmp_path, monkeypatch, after_smoke):
    import xml.etree.ElementTree as ET
    from types import SimpleNamespace
    from unittest.mock import Mock

    report = tmp_path / "junit-all.xml"
    lh.merge_junit([lh.JUnitSuite("stale", [lh.JUnitCase("old.pass")])]).write(report)

    # Fire the actual watchdog at a deterministic point without starting a thread
    # or terminating the test process. Observe the report before editor teardown.
    watchdogs = []
    real_thread = lh.threading.Thread

    def thread(*, target, name, **kwargs):
        if name == "harness-watchdog":
            return SimpleNamespace(start=lambda: watchdogs.append(target))
        return real_thread(target=target, name=name, **kwargs)

    monkeypatch.setattr(lh.threading, "Thread", thread)
    exit_process = Mock(side_effect=SystemExit(2))
    monkeypatch.setattr(lh.os, "_exit", exit_process)
    monkeypatch.setattr(lh.signal, "signal", Mock())
    monkeypatch.setenv("UNITY_MCP_STATUS_DIR", "original")
    monkeypatch.setenv("UNITY_MCP_DEFAULT_INSTANCE", "original")
    snapshots = []
    launcher = Mock()
    launcher.teardown.side_effect = lambda *_: snapshots.append(ET.parse(report).getroot())
    monkeypatch.setattr(lh, "make_launcher", lambda *_: launcher)

    def timeout(*args, **kwargs):
        watchdogs[0]()

    monkeypatch.setattr(lh, "wait_for_ready", Mock(return_value=lh.ReadyInfo(6401, "id", "file"))
                        if after_smoke else timeout)
    monkeypatch.setattr(lh, "compile_probe", Mock(return_value=True))
    monkeypatch.setattr(lh, "prepare_harness_scene", Mock(return_value=True))
    smoke = lh.JUnitSuite("smoke", [lh.JUnitCase("smoke.pass")])
    monkeypatch.setattr(lh, "run_smoke_leg", Mock(return_value=lh.LegOutcome("smoke", "pass", True, junit_suite=smoke)))
    monkeypatch.setattr(lh, "run_utf_leg", timeout)

    assert lh.main(["--no-warmup", "--overall-timeout", "0", "--legs", "smoke,editmode",
                    "--junit", str(tmp_path / "smoke.xml")]) == 2
    exit_process.assert_called_once_with(2)
    launcher.tail_log.assert_not_called()
    assert len(snapshots) == 1
    root = snapshots[0]
    assert root.get("tests") == "3" and root.get("failures") == "1"
    assert root.get("skipped") == ("1" if after_smoke else "2")
    assert root.find(".//testcase[@name='setup.timeout']/failure") is not None
    assert root.find(".//testcase[@name='old.pass']") is None
    assert (root.find(".//testcase[@name='smoke.pass']") is not None) is after_smoke
    assert root.find(".//testcase[@name='editmode.skipped']/skipped") is not None


@pytest.mark.parametrize("failure", ["nonzero", "timeout"])
def test_docker_cleanup_failure_preserves_scenes_and_blocks_relaunch(tmp_path, monkeypatch, failure):
    import subprocess
    import xml.etree.ElementTree as ET
    from types import SimpleNamespace
    from unittest.mock import Mock

    monkeypatch.setenv("UNITY_IMAGE", "test-image")
    monkeypatch.setenv("UNITY_MCP_STATUS_DIR", "original")
    monkeypatch.setenv("UNITY_MCP_DEFAULT_INSTANCE", "original")
    monkeypatch.setattr(lh.signal, "signal", Mock())
    monkeypatch.setattr(lh, "_ready_for_project", Mock(return_value=lh.ReadyInfo(6401, "id", "file")))
    monkeypatch.setattr(lh, "compile_probe", Mock(return_value=True))
    monkeypatch.setattr(lh, "preserve_editor_diagnostics", Mock())
    commands = []

    def docker(argv, **kwargs):
        commands.append(argv)
        if argv[1] == "run":
            return SimpleNamespace(returncode=0)
        if argv[1] == "inspect":
            return SimpleNamespace(stdout="running")
        if failure == "timeout":
            raise subprocess.TimeoutExpired(argv, kwargs["timeout"])
        return SimpleNamespace(returncode=1)

    monkeypatch.setattr(lh.subprocess, "run", docker)
    scene = tmp_path / "owned.unity"
    meta = scene.with_suffix(".unity.meta")

    def prepare(args, instance, scratch):
        scene.write_text("still open")
        meta.write_text("guid")
        scratch.append(scene)
        return True

    monkeypatch.setattr(lh, "prepare_harness_scene", prepare)
    monkeypatch.setattr(lh, "run_playmode_with_retry", lambda *args, **kwargs: kwargs["relaunch"]())
    assert lh.main(["--ci", "--legs", "playmode", "--status-dir", str(tmp_path),
                    "--reports", str(tmp_path)]) == 2
    launched = [cmd[cmd.index("--name") + 1] for cmd in commands if cmd[1] == "run"]
    assert len(launched) == 1
    assert ["docker", "rm", "-f", launched[0]] in commands
    assert all("chmod" not in cmd for cmd in commands)
    assert scene.read_text() == "still open" and meta.read_text() == "guid"
    root = ET.parse(tmp_path / "junit-all.xml").getroot()
    assert root.find(".//testcase[@name='setup.teardown']/failure") is not None


@pytest.mark.parametrize("fault", [
    "checkpoint", "both", "replace", "late-replace", "during-teardown", "teardown-report",
])
def test_watchdog_tears_down_even_if_junit_cannot_be_written(tmp_path: Path, fault: str) -> None:
    """A wedged filesystem must not keep either the Editor or the harness alive."""
    import subprocess
    import xml.etree.ElementTree as ET

    script = """
import sys, threading
from pathlib import Path
from unittest.mock import Mock
sys.path.insert(0, sys.argv[1])
import local_harness as h

fault = sys.argv[2]
published = threading.Event()
resumed = threading.Event()

def hang(*args, **kwargs):
    threading.Event().wait(30)

def stop(*args):
    with Path("stopped").open("a") as f:
        f.write("x")
    if fault == "during-teardown":
        assert published.wait(4)
        Path("finished").touch()
    return fault != "teardown-report"

launcher = Mock()
launcher.teardown.side_effect = stop
h.make_launcher = lambda args: launcher
h.wait_for_ready = lambda *args: h.ReadyInfo(6401, "instance", "status")
h.compile_probe = lambda *args: True
h.run_smoke_leg = lambda *a, **kw: h.LegOutcome("smoke", "pass", True,
    junit_suite=h.JUnitSuite("smoke", [h.JUnitCase("smoke.pass")]))
if fault in ("checkpoint", "both"):
    h.write_reports = hang
if fault == "both":
    h.ET.ElementTree.write = hang
if fault in ("replace", "late-replace", "during-teardown"):
    replace = Path.replace
    def pause(source, target):
        if threading.current_thread() is threading.main_thread():
            if fault == "during-teardown":
                return replace(source, target)
            Path("entered").touch()
            if fault == "replace":
                hang()
            # Resume a previously approved checkpoint after the timeout was published.
            assert published.wait(4)
            try:
                return replace(source, target)
            finally:
                Path("resumed").touch()
                resumed.set()
        result = replace(source, target)
        published.set()
        if fault == "late-replace":
            resumed.wait(1)
        return result
    Path.replace = pause
if fault == "teardown-report":
    write = h.write_reports
    def stall_final(path, directory, outcomes, *args, **kwargs):
        if outcomes[-1].name == "setup":
            Path("entered").touch()
            hang()
        write(path, directory, outcomes, *args, **kwargs)
    h.write_reports = stall_final
sys.exit(h.main(["--no-warmup", "--overall-timeout", "1", "--legs", "smoke",
                 "--junit", str(Path.cwd() / "smoke.xml"), "--status-dir", str(Path.cwd() / "status")]))
"""
    report = tmp_path / "junit-all.xml"
    lh.merge_junit([lh.JUnitSuite("old", [lh.JUnitCase("stale.pass")])]).write(report)
    child = subprocess.run([sys.executable, "-c", script, str(Path(lh.__file__).parent),
                            fault], cwd=tmp_path, timeout=5, capture_output=True)
    assert child.returncode == 2, child.stderr
    assert (tmp_path / "stopped").read_text() == "x"
    if fault in ("replace", "late-replace", "teardown-report"):
        assert (tmp_path / "entered").exists()
    if fault == "late-replace":
        assert (tmp_path / "resumed").exists()
    if fault == "during-teardown":
        assert (tmp_path / "finished").exists()
    if fault == "both":
        assert not report.exists(), "do not publish an old pass while the timeout report is stuck"
    else:
        root = ET.parse(report)
        assert root.find(".//testcase[@name='setup.timeout']/failure") is not None
        assert root.find(".//testcase[@name='smoke.pass']") is not None
        assert root.find(".//testcase[@name='stale.pass']") is None
        if fault == "teardown-report":
            assert root.find(".//testcase[@name='setup.teardown']/failure") is not None


@pytest.mark.parametrize("delay", ["bad", -1, "NaN", True, 10**500])
def test_invalid_busy_delay_is_bounded(monkeypatch, delay):
    from unittest.mock import Mock

    send = Mock(side_effect=[{"success": False, "error": "tests_running", "retry_after_ms": delay},
                             {"success": True, "job_id": "job"}])
    sleep = Mock()
    monkeypatch.setattr(lh.time, "sleep", sleep)
    assert lh._start_utf(send, "EditMode", "inst", None, 0, 0)[0] == "job"
    sleep.assert_called_once_with(1.0)


@pytest.mark.parametrize("identifier", [" ", "", True, False])
def test_invalid_job_id_cannot_start_polling(identifier):
    send = lambda *a, **kw: {"success": True, "job_id": identifier}
    assert lh._start_utf(send, "EditMode", "inst", None, 0, 0)[0] is None


@pytest.mark.parametrize("counts,duration", [
    ('tests="7"', "1"), ('failures="1"', "1"), ('skipped="1"', "1"),
    ('errors="1"', "1"), ('tests="1"', "NaN"), ('tests="1"', "-0.1"),
])
def test_invalid_smoke_report_cannot_pass(tmp_path, monkeypatch, counts, duration):
    from types import SimpleNamespace

    def run(argv, **kwargs):
        report = Path(argv[argv.index("--junit") + 1])
        report.write_text(f'<testsuites><testsuite {counts}><testcase name="one" time="{duration}"/>'
                          '</testsuite></testsuites>')
        return SimpleNamespace(returncode=0)

    monkeypatch.setattr(lh.subprocess, "run", run)
    assert lh.run_smoke_leg("id", tmp_path / "smoke.xml", 0, 0).exit_code == 2


def test_smoke_reaps_its_child_before_the_watchdog(tmp_path, monkeypatch):
    from unittest.mock import Mock

    monkeypatch.setattr(lh.time, "time", lambda: 10.0)
    run = Mock(side_effect=lh.subprocess.TimeoutExpired("smoke", 0.5))
    monkeypatch.setattr(lh.subprocess, "run", run)
    assert lh.run_smoke_leg("id", tmp_path / "smoke.xml", 0, 0, deadline=10.5).exit_code == 2
    assert 0 < run.call_args.kwargs["timeout"] < 0.5
    assert lh.run_smoke_leg("id", tmp_path / "smoke.xml", 0, 0, deadline=10).exit_code == 2
    run.assert_called_once()


def test_junit_keeps_diagnostics_parseable_with_xml_control_characters():
    import xml.etree.ElementTree as ET

    suite = lh.JUnitSuite("edit", [lh.JUnitCase("one\x00", failure="bad\x1b[1m\n中文")])
    root = ET.fromstring(ET.tostring(lh.merge_junit([suite]).getroot()))
    assert root.find(".//testcase").get("name").startswith("one")
    assert "中文" in root.findtext(".//failure")


@pytest.mark.parametrize("stop", [False, OSError("could not stop")])
def test_unconfirmed_final_shutdown_cannot_report_success(tmp_path, monkeypatch, stop):
    from unittest.mock import Mock
    import xml.etree.ElementTree as ET

    launcher = Mock()
    launcher.teardown.side_effect = [stop]
    launcher.tail_log.return_value = ""
    monkeypatch.setattr(lh, "make_launcher", lambda args: launcher)
    monkeypatch.setattr(lh.signal, "signal", Mock())
    monkeypatch.setenv("UNITY_MCP_STATUS_DIR", "original")
    monkeypatch.setenv("UNITY_MCP_DEFAULT_INSTANCE", "original")
    monkeypatch.setattr(lh, "wait_for_ready", lambda *args: lh.ReadyInfo(6401, "instance", "status"))
    monkeypatch.setattr(lh, "compile_probe", lambda *args: True)
    monkeypatch.setattr(lh, "run_smoke_leg", lambda *a, **kw: lh.LegOutcome(
        "smoke", "pass", True, junit_suite=lh.JUnitSuite("smoke", [lh.JUnitCase("smoke.pass")])))
    assert lh.main(["--no-warmup", "--legs", "smoke", "--junit", str(tmp_path / "smoke.xml"),
                    "--status-dir", str(tmp_path / "status")]) == 2
    launcher.teardown.assert_called_once()
    assert ET.parse(tmp_path / "junit-all.xml").find(".//testcase[@name='setup.teardown']/failure") is not None


@pytest.mark.parametrize("rc", [0, 1])
@pytest.mark.parametrize("xml", [
    '<?xml version="1.0" encoding="broken-charset"?><testsuite/>',
    '<testsuites><testcase name="one"/></testsuites>',
    '<testsuite><testcase name="one" status="failed"/></testsuite>',
    '<report><testcase name="one"/></report>',
    '<testsuite time="NaN"><testcase name="one"/></testsuite>',
    '<testsuites time="-1"><testsuite><testcase name="one"/></testsuite></testsuites>',
    '<testsuite errors="1"><error>setup</error><testcase name="one"/></testsuite>',
    '<testsuite><failure>cleanup</failure><testcase name="one"/></testsuite>',
    '<testsuite><testcase name="one" skipped="true"/></testsuite>',
])
def test_smoke_rejects_unrepresentable_reports(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, xml: str, rc: int,
) -> None:
    def run(argv: list[str], **kwargs: object) -> subprocess.CompletedProcess:
        Path(argv[argv.index("--junit") + 1]).write_text(xml)
        return subprocess.CompletedProcess(argv, rc)

    monkeypatch.setattr(lh.subprocess, "run", run)
    outcome = lh.run_smoke_leg("id", tmp_path / "smoke.xml", 0, 0)
    assert outcome.blocking and outcome.exit_code == 2

"""The CLI must read Unity's reply in the shape /api/command returns it.

TransportCommandDispatcher.cs wraps every tool result in {"status": "success", "result": ...},
also when the tool itself failed. These tests fake the HTTP response, not run_command.
"""

import io
import json
import sys
from unittest.mock import AsyncMock, MagicMock, patch

import httpx
import pytest
from click.testing import CliRunner

from cli.main import cli
from cli.utils import config as cli_config
from cli.utils.output import format_as_table, print_error, print_success


def _ok(data=None):
    return {"status": "success", "result": {"success": True, "message": "ok", "data": data or {}}}


def _refused(error, data=None):
    return {"status": "success", "result": {"success": False, "code": error, "error": error, "data": data}}


@pytest.fixture(autouse=True)
def default_config(monkeypatch):
    monkeypatch.setattr(cli_config, "_config", cli_config.CLIConfig())


@pytest.fixture
def unity():
    """Run a CLI command against canned /api/command bodies; returns (result, payloads sent)."""
    def run(args, answer):
        sent = []

        async def post(url, json, timeout):
            sent.append(json)
            response = MagicMock(status_code=200)
            response.json.return_value = answer(json["type"], json["params"])
            return response

        with patch("httpx.AsyncClient") as client:
            client.return_value.__aenter__.return_value.post = AsyncMock(side_effect=post)
            return CliRunner().invoke(cli, args), sent
    return run


def test_lighting_create_runs_every_step(unity):
    result, sent = unity(
        ["lighting", "create", "Sun", "--type", "Spot", "--color", "1", "0", "0", "--intensity", "2"],
        lambda *_: _ok({"instanceID": 1}))
    assert result.exit_code == 0, result.output
    assert [(c["params"]["action"], c["params"].get("property")) for c in sent] == [
        ("create", None), ("add", None), ("set_property", "type"),
        ("set_property", "color"), ("set_property", "intensity")]
    assert [c["params"]["target"] for c in sent[1:]] == [1, 1, 1, 1]
    assert "Created Spot light: Sun" in result.output


def test_batch_run_reports_failed_commands(unity, tmp_path):
    commands = tmp_path / "commands.json"
    commands.write_text('[{"tool": "manage_scene"}, {"tool": "manage_gameobject"}]')
    data = {"results": [{"tool": "manage_scene", "callSucceeded": True},
                        {"tool": "manage_gameobject", "callSucceeded": False, "error": "boom"}]}
    result, _ = unity(["batch", "run", str(commands)], lambda *_: _refused("One or more commands failed.", data))
    assert "1 succeeded, 1 failed" in result.output
    assert "completed successfully" not in result.output


@pytest.mark.parametrize("reply", [
    _ok({"results": []}),
    _refused("A maximum of 25 commands are allowed per batch."),
    {"status": "error", "error": "Tool 'batch_execute' is disabled in the Unity Editor."},
])
def test_batch_run_requires_results_before_claiming_success(unity, tmp_path, reply):
    commands = tmp_path / "commands.json"
    commands.write_text('[{"tool": "manage_scene"}]')
    result, _ = unity(["batch", "run", str(commands)], lambda *_: reply)
    assert result.exit_code == 0, result.output
    assert "completed successfully" not in result.output


@pytest.mark.parametrize("args", [
    ["gameobject", "create", "Item", "--parent", "Nope", "--components", "Rigidbody"],
    ["ui", "create-canvas", "Item"],
    ["ui", "create-text", "Item", "--parent", "Nope"],
    ["ui", "create-button", "Item", "--parent", "Nope"],
    ["ui", "create-image", "Item", "--parent", "Nope"],
])
def test_create_stops_when_unity_refuses_the_object(unity, args):
    result, sent = unity(args, lambda *_: _refused("Parent 'Nope' not found."))
    assert "Parent 'Nope' not found." in result.output
    assert "Created" not in result.output
    assert len(sent) == 1  # a later step would change an existing object with that name


def test_gameobject_create_names_the_components_unity_refused(unity):
    result, sent = unity(
        ["gameobject", "create", "Item", "--components", "Rigidbody,Nope"],
        lambda _, params: _refused("not found") if params.get("componentType") == "Nope" else _ok({"instanceID": -42}))
    assert [c["params"]["target"] for c in sent[1:]] == [-42, -42]
    assert "Failed to add components: Nope" in result.output


@pytest.mark.parametrize("args", [
    ["script", "read", "Assets/P.cs"], ["code", "read", "Assets/P.cs"], ["shader", "read", "Assets/P.shader"]])
def test_read_prints_the_source_and_json_prints_the_envelope(unity, args):
    reply = _ok({"path": "Assets/P", "contents": "line 1\nline 2\n"})
    result, _ = unity(args, lambda *_: reply)
    assert result.output.rstrip() == "line 1\nline 2"
    result, _ = unity(["-f", "json", *args], lambda *_: reply)
    assert json.loads(result.stdout) == reply
    result, _ = unity(["-f", "table", *args], lambda *_: reply)
    assert result.output.rstrip() == format_as_table(reply).rstrip()


def test_json_output_stays_the_documented_envelope(unity):
    result, _ = unity(["-f", "json", "scene", "save"], lambda *_: _ok({"a": 1}))
    assert json.loads(result.stdout) == _ok({"a": 1})
    assert "Scene saved" in result.stderr


@pytest.mark.parametrize("args", [
    ["create", "Lab"],
    ["create", "Lab", "--template", "empty"],
    ["load", "Assets/Lab.unity"],
    ["load", "Lab"],
    ["load", "0", "--by-index"],
    ["open-additive", "Assets/Lab.unity"],
])
@pytest.mark.parametrize("wrapped", [False, True])
def test_scene_change_refusal_stops_shell_chains_and_preserves_json(unity, args, wrapped):
    if args[0] == "open-additive":
        reply = _refused("Scene already loaded")
    else:
        reply = _refused("Cannot replace scenes with unsaved changes", {
            "reason": "unsaved_scenes", "dirtyScenes": ["Assets/Source.unity"]})
    if not wrapped:
        reply = reply["result"]

    result, sent = unity(["-f", "json", "scene", *args], lambda *_: reply)
    assert result.exit_code == 1, result.output
    assert json.loads(result.stdout) == reply
    assert not result.stderr
    assert len(sent) == 1


@pytest.mark.parametrize("output_format", ["text", "table"])
def test_scene_refusal_does_not_print_transport_success(unity, output_format):
    result, _ = unity(["-f", output_format, "scene", "load", "Lab"],
                      lambda *_: _refused("Unsaved changes"))
    assert result.exit_code == 1, result.output
    assert "Unsaved changes" in result.output
    assert "status" not in result.output
    assert "Loaded scene" not in result.output


@pytest.mark.parametrize("wrapped", [False, True])
def test_scene_change_success_keeps_original_json(unity, wrapped):
    reply = _ok({"scenePath": "Assets/Lab.unity"})
    if not wrapped:
        reply = reply["result"]
    result, _ = unity(["-f", "json", "scene", "create", "Lab", "--template", "empty"], lambda *_: reply)
    assert result.exit_code == 0, result.output
    assert json.loads(result.stdout) == reply
    if not wrapped:
        assert "Created scene from template 'empty': Lab" in result.stderr


def test_status_lines_use_the_destination_encoding(monkeypatch):
    raw = io.BytesIO()
    monkeypatch.setattr(sys, "stdout", io.TextIOWrapper(raw, encoding="cp1252", write_through=True))
    print_success("Scene saved")
    assert b"Scene saved" in raw.getvalue()
    errors = io.BytesIO()
    monkeypatch.setattr(sys, "stderr", io.TextIOWrapper(errors, encoding="ascii", write_through=True))
    print_error("Café")
    assert b"Caf\\xe9" in errors.getvalue()


def test_batch_run_keeps_stdout_valid_json(unity, tmp_path):
    commands = tmp_path / "commands.json"
    commands.write_text('[{"tool": "manage_scene"}]')
    reply = _ok({"results": [{"tool": "manage_scene", "callSucceeded": True}]})
    result, _ = unity(["-f", "json", "batch", "run", str(commands)], lambda *_: reply)
    assert json.loads(result.stdout) == reply
    assert "Executing 1 commands" in result.stderr


def test_create_canvas_does_not_claim_success_without_its_components(unity):
    result, _ = unity(
        ["ui", "create-canvas", "Item"],
        lambda _, params: _refused("not found") if params.get("componentType") == "CanvasScaler" else _ok({"instanceID": 3}))
    assert "Failed to add components: CanvasScaler" in result.output
    assert "Created Canvas" not in result.output


def test_missing_create_id_never_falls_back_to_name(unity) -> None:
    result, sent = unity(["lighting", "create", "Sun"], lambda *_: _ok())
    assert len(sent) == 1
    assert "instanceID" in result.output
    assert "Created Point light" not in result.output


def test_button_requires_its_own_label_before_setting_text(unity) -> None:
    def reply(_, params):
        if params.get("name") == "Item_Label":
            return _refused("Label creation failed")
        return _ok({"instanceID": -10})

    result, sent = unity(["ui", "create-button", "Item", "--parent", "Canvas"], reply)
    assert [c["params"].get("target") for c in sent[1:3]] == [-10, -10]
    assert len(sent) == 4 and sent[-1]["params"]["parent"] == -10
    assert "Label creation failed" in result.output and "Created Button" not in result.output


def test_cancelled_job_with_no_result_keeps_json_intact(unity) -> None:
    reply = _ok({"status": "failed", "result": None, "error": "Test job canceled"})
    result, _ = unity(["-f", "json", "editor", "poll-test", "job-1"], lambda *_: reply)
    assert result.exit_code == 0
    assert json.loads(result.stdout) == reply
    result, _ = unity(["editor", "poll-test", "job-1"], lambda *_: reply)
    assert result.exit_code == 0
    assert "Test job canceled" in result.output and "0 failures" not in result.output


def test_editor_job_commands_preserve_table_output(unity) -> None:
    reply = _ok({"job_id": "job-1", "status": "running"})
    for args in (["tests", "--async"], ["poll-test", "job-1"]):
        result, _ = unity(["-f", "table", "editor", *args], lambda *_: reply)
        assert result.exit_code == 0, result.output
        assert result.output.rstrip() == format_as_table(reply).rstrip()


def test_save_prefab_skips_component_writes_to_legacy_asset_ids(unity) -> None:
    reply = _ok({"instanceID": 42, "scenePath": None})
    result, sent = unity(
        ["-f", "json", "gameobject", "create", "Item", "--save-prefab",
         "--prefab-path", "Assets/Item.prefab", "--components", "BoxCollider"],
        lambda *_: reply)
    assert len(sent) == 1
    assert json.loads(result.stdout) == reply
    assert "Skipped components" in result.stderr


@pytest.mark.parametrize("command", ["script", "code"])
def test_read_line_range_is_text_only(unity, command: str) -> None:
    source = _ok({"contents": "a\r\nb\r\n\rd\n"})
    args = [command, "read", "Assets/P.cs", "-s", "2", "-n", "2"]
    result, sent = unity(args, lambda *_: source)
    assert result.stdout == "b\n\n"
    assert sent[0]["params"] == {"action": "read", "name": "P", "path": "Assets"}
    result, _ = unity(["-f", "json", *args], lambda *_: source)
    assert json.loads(result.stdout) == source
    result, _ = unity([*args[:3], "-s", "5"], lambda *_: source)
    assert result.exit_code == 0 and result.stdout == ""
    result, sent = unity([*args[:3], "-n", "0"], lambda *_: source)
    assert result.exit_code == 2 and not sent


def test_wait_starts_one_job_and_polls_until_done(unity) -> None:
    running = _ok({"job_id": "j", "status": "running"})
    done = _ok({"job_id": "j", "status": "succeeded"})
    with patch("cli.commands.editor.time") as clock:
        clock.monotonic.return_value = 0

        def advance(seconds):
            clock.monotonic.return_value += seconds

        clock.sleep.side_effect = advance
        result, sent = unity(["-f", "json", "editor", "tests", "--wait", "2", "--failed-only"],
                             lambda *_: running if clock.monotonic() < 1.25 else done)
    assert [r["type"] for r in sent] == ["run_tests", "get_test_job", "get_test_job"]
    assert all(r["params"] == {"job_id": "j", "include_failed_tests": True} for r in sent[1:])
    assert json.loads(result.stdout) == done
    assert "Test job started: j" in result.stderr


def test_polling_is_opt_in_and_stops_on_expiry(unity) -> None:
    running = _ok({"job_id": "j", "status": "running"})
    for args in (["poll-test", "j"], ["tests", "--async", "--wait", "5"]):
        result, sent = unity(["-f", "json", "editor", *args], lambda *_: running)
        assert len(sent) == 1 and json.loads(result.stdout) == running
    with patch("cli.commands.editor.time") as clock:
        clock.monotonic.side_effect = [0, 0.1, 5]
        result, sent = unity(["editor", "poll-test", "j", "--wait", "5"], lambda *_: running)
    assert result.exit_code == 0 and len(sent) == 1
    clock.sleep.assert_called_once()


def test_wait_rechecks_running_job_after_reload_and_read_timeout(unity) -> None:
    running = _ok({"job_id": "j", "status": "running"})
    done = _ok({"job_id": "j", "status": "succeeded"})
    request = httpx.Request("POST", "http://localhost/api/command")
    unavailable = httpx.HTTPStatusError("reloading", request=request, response=httpx.Response(503))
    replies = MagicMock(side_effect=[
        running, unavailable, {"success": False, "hint": "retry"}, httpx.ReadTimeout("stall"), done,
    ])
    with patch("cli.commands.editor.time.sleep"):
        result, sent = unity(["-f", "json", "editor", "poll-test", "j", "--wait", "60"], replies)
    assert result.exit_code == 0 and json.loads(result.stdout) == done
    assert [r["type"] for r in sent] == ["get_test_job"] * 5

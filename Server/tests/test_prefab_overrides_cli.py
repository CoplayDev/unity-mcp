import json
from types import SimpleNamespace

import pytest
from click.testing import CliRunner
from cli.commands import prefab as module


@pytest.fixture
def commands(monkeypatch):
    sent = []
    monkeypatch.setattr(module, "get_config", lambda: SimpleNamespace(format="json"))
    def send(tool, params, config):
        sent.append((tool, params))
        return {"success": True, "data": {}}
    monkeypatch.setattr(module, "run_command", send)
    return CliRunner(), sent


def test_overrides_filters_forward_without_contacting_server(commands):
    runner, sent = commands
    result = runner.invoke(module.prefab, ["overrides", "HUD", "--child-path", "Health",
        "--component", "RectTransform", "--property-prefix", "m_Anchor", "--include-defaults"])
    assert result.exit_code == 0, result.output
    assert sent == [("manage_prefabs", {"action": "list_overrides", "target": "HUD",
        "childPath": "Health", "componentType": "RectTransform", "propertyPrefix": "m_Anchor",
        "includeDefaultOverrides": True})]


@pytest.mark.parametrize("command,action", [("apply-overrides", "apply_overrides"), ("revert-overrides", "revert_overrides")])
def test_property_commands_select_exact_scope(commands, command, action):
    runner, sent = commands
    result = runner.invoke(module.prefab, [command, "Player", "--component", "Rigidbody", "--property-path", "m_Mass"])
    assert result.exit_code == 0, result.output
    assert sent == [("manage_prefabs", {"action": action, "target": "Player",
        "componentType": "Rigidbody", "propertyPath": "m_Mass", "overrideType": "property"})]


def test_structural_apply_accepts_index_zero_and_source_prefab(commands):
    runner, sent = commands
    result = runner.invoke(module.prefab, ["apply-overrides", "Player", "--override-type",
        "added_component", "--override-index", "0", "--prefab-path", "Assets/Player.prefab"])
    assert result.exit_code == 0, result.output
    assert sent[0][1] == {"action": "apply_overrides", "target": "Player",
        "overrideType": "added_component", "overrideIndex": 0, "prefabPath": "Assets/Player.prefab"}


@pytest.mark.parametrize("options", [["--override-index", "-1"], ["--property-prefix", "m_Anchor"]])
def test_invalid_write_options_do_not_send(commands, options):
    runner, sent = commands
    result = runner.invoke(module.prefab, ["revert-overrides", "HUD", *options])
    assert result.exit_code == 2
    assert sent == []



def _run(monkeypatch, response, *arguments, format_type="text"):
    monkeypatch.setattr(module, "get_config", lambda: SimpleNamespace(format=format_type))
    monkeypatch.setattr(module, "run_command", lambda tool, params, config: response)
    return CliRunner().invoke(module.prefab, list(arguments))


def _wrapped(reply):
    """What /api/command returns: Unity's envelope around the tool's reply."""
    return {"status": "success", "result": reply}


def _listing(**changes):
    data = {"instanceId": 42, "instanceName": "Player", "prefabPath": "Assets/Player.prefab", "childPath": "",
            "propertyOverrides": [], "addedComponents": [], "removedComponents": [], "addedGameObjects": [],
            "removedGameObjects": [], "removedGameObjectsSupported": True}
    return {"success": True, "message": "Prefab instance overrides listed.", "data": {**data, **changes}}


def _entry(kind, index, path, component=None, **extra):
    return {"overrideType": kind, "overrideIndex": index, "childPath": "", "objectPath": path, "objectName": path.split("/")[-1],
            "componentType": component, "instanceId": 7, "prefabAssetPath": "Assets/Player.prefab", **extra}


def _change(path, instance, prefab, **extra):
    return {"propertyPath": path, "valueType": "Float", "instanceValue": instance, "prefabValue": prefab, "valueAvailable": True,
            "instanceValueAvailable": True, "prefabValueAvailable": True, "isDefaultOverride": False, **extra}


LISTED = _listing(
    propertyOverrides=[_entry("property", 3, "Player", "UnityEngine.Rigidbody", modifications=[
        _change("m_Mass", 5.0, 1.0),
        _change("m_Constraints", None, "None", instanceValueAvailable=False)])],
    addedComponents=[_entry("added_component", 0, "Player/Arm", "UnityEngine.BoxCollider")],
    removedGameObjects=[_entry("removed_gameobject", 0, "Player/Hat")])


@pytest.mark.parametrize("response", [_wrapped(LISTED), LISTED], ids=["wrapped", "direct"])
def test_text_listing_shows_every_property_with_both_values(monkeypatch, response):
    result = _run(monkeypatch, response, "overrides", "Player")
    assert result.exit_code == 0, result.output
    assert result.output.splitlines() == [
        "Instance: Player (ID: 42)",
        "Prefab: Assets/Player.prefab",
        "[property 3] Player (UnityEngine.Rigidbody)",
        "  m_Mass: 5.0 (prefab: 1.0)",
        '  m_Constraints: (not readable) (prefab: "None")',
        "[added_component 0] Player/Arm (UnityEngine.BoxCollider)",
        "[removed_gameobject 0] Player/Hat"]


@pytest.mark.parametrize("changes,expected", [
    ({}, ["No overrides."]),
    ({"removedGameObjectsSupported": False}, ["No overrides.", "Removed GameObjects can't be listed in this Unity version."]),
])
def test_text_listing_says_when_there_is_nothing_or_unity_cannot_tell(monkeypatch, changes, expected):
    result = _run(monkeypatch, _wrapped(_listing(**changes)), "overrides", "Player")
    assert result.output.splitlines()[2:] == expected


def test_json_listing_is_the_reply_as_it_came(monkeypatch):
    result = _run(monkeypatch, _wrapped(LISTED), "overrides", "Player", format_type="json")
    assert json.loads(result.output) == _wrapped(LISTED)


def test_refused_listing_shows_the_reason_and_exits_with_an_error(monkeypatch):
    refused = _wrapped({"success": False, "error": "Target is not a prefab instance."})
    result = _run(monkeypatch, refused, "overrides", "Player")
    assert result.exit_code == 1, result.output
    assert "Error: Target is not a prefab instance." in result.output


@pytest.mark.parametrize("command", ["apply-overrides", "revert-overrides"])
@pytest.mark.parametrize("response,exit_code,shown", [
    (_wrapped({"success": True, "message": "Done.", "data": {"changed": 2}}), 0, "changed: 2"),
    (_wrapped({"success": False, "error": "1 of 2 overrides were applied before failure.", "data": {"changed": 1}}), 1, "1 of 2 overrides"),
    ({"status": "error", "error": "Unknown command."}, 1, "Unknown command."),
], ids=["done", "partial", "unity-error"])
def test_write_commands_exit_with_an_error_unless_the_write_completed(monkeypatch, command, response, exit_code, shown):
    result = _run(monkeypatch, response, command, "Player")
    assert result.exit_code == exit_code, result.output
    assert shown in result.output


@pytest.mark.parametrize("command", ["apply-overrides", "revert-overrides"])
def test_partial_write_shows_its_details_in_full(monkeypatch, command):
    path = "Assets/Characters/Heroes/Seasonal/WinterFestival/Warriors/Armored/PlayerWithShieldAndLance.prefab"
    partial = {"success": False, "error": "1 of 2 overrides were applied before failure.", "data": {
        "changed": 1, "total": 2, "failedIndex": 1, "overrideType": "property", "childPath": "Arm", "overrideIndex": 4,
        "prefabPaths": [path, "Assets/Base.prefab"]}}
    result = _run(monkeypatch, _wrapped(partial), command, "Player")
    assert result.exit_code == 1, result.output
    assert result.output.splitlines() == [
        "❌ Error: 1 of 2 overrides were applied before failure.",
        "changed: 1", "total: 2", "failedIndex: 1", "overrideType: property", "childPath: Arm", "overrideIndex: 4",
        f"prefabPaths: {path}, Assets/Base.prefab"]


@pytest.mark.parametrize("action", ["apply_overrides", "revert_overrides"])
def test_timeout_does_not_imply_override_write_was_cancelled(monkeypatch, action):
    import asyncio
    from unittest.mock import AsyncMock
    from cli.utils import connection

    monkeypatch.setattr(connection.httpx.AsyncClient, "post", AsyncMock(side_effect=connection.httpx.ReadTimeout("lost")))
    config = SimpleNamespace(host="localhost", port=8080, timeout=1, unity_instance=None, verbose=False)
    with pytest.raises(connection.UnityConnectionError, match="unknown.*prefab overrides"):
        asyncio.run(connection.send_command("manage_prefabs", {"action": action}, config))

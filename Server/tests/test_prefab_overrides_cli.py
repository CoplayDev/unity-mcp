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


def _show(monkeypatch, response, format_type):
    monkeypatch.setattr(module, "get_config", lambda: SimpleNamespace(format=format_type))
    monkeypatch.setattr(module, "run_command", lambda tool, params, config: response)
    result = CliRunner().invoke(module.prefab, ["overrides", "Player"])
    assert result.exit_code == 0, result.output
    return result.output


LISTED = _listing(
    propertyOverrides=[_entry("property", 3, "Player", "UnityEngine.Rigidbody", modifications=[
        _change("m_Mass", 5.0, 1.0),
        _change("m_Constraints", None, "None", instanceValueAvailable=False)])],
    addedComponents=[_entry("added_component", 0, "Player/Arm", "UnityEngine.BoxCollider")],
    removedGameObjects=[_entry("removed_gameobject", 0, "Player/Hat")])


def test_text_listing_shows_every_property_with_both_values(monkeypatch):
    assert _show(monkeypatch, LISTED, "text").splitlines() == [
        "Instance: Player (ID: 42)",
        "Prefab: Assets/Player.prefab",
        "[property 3] Player (UnityEngine.Rigidbody)",
        "  m_Mass: 5.0 (prefab: 1.0)",
        '  m_Constraints: (not readable) (prefab: "None")',
        "[added_component 0] Player/Arm (UnityEngine.BoxCollider)",
        "[removed_gameobject 0] Player/Hat"]


def test_text_listing_says_when_there_is_nothing_or_unity_cannot_tell(monkeypatch):
    assert _show(monkeypatch, _listing(), "text").splitlines()[2:] == ["No overrides."]
    assert _show(monkeypatch, _listing(removedGameObjectsSupported=False), "text").splitlines()[2:] == [
        "No overrides.", "Removed GameObjects can't be listed in this Unity version."]


def test_other_listing_output_is_unchanged(monkeypatch):
    assert json.loads(_show(monkeypatch, LISTED, "json")) == LISTED
    refused = {"success": False, "error": "Target is not a prefab instance."}
    assert _show(monkeypatch, refused, "text") == "❌ Error: Target is not a prefab instance.\n"

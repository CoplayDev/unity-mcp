import json
from types import SimpleNamespace
from unittest.mock import Mock

import pytest
from click.testing import CliRunner

import cli.commands.asset as module


@pytest.mark.parametrize("command,action", [
    ("bundles", "list_asset_bundles"), ("bundle-info", "get_asset_bundle_info"),
])
@pytest.mark.parametrize("paging,limit,page", [([], 25, 1), (["--limit", "2", "--page", "3"], 2, 3)])
def test_bundle_cli_sends_the_read_only_action(monkeypatch, command, action, paging, limit, page):
    config = SimpleNamespace(format="json")
    monkeypatch.setattr(module, "get_config", lambda: config)
    send = Mock(return_value={"success": True, "data": {"entries": []}})
    monkeypatch.setattr(module, "run_command", send)

    result = CliRunner().invoke(module.asset, [command, "Builds/AssetBundles", *paging])

    assert result.exit_code == 0, result.output
    assert json.loads(result.output)["success"]
    send.assert_called_once_with("manage_asset", {
        "action": action, "path": "Builds/AssetBundles",
        "pageSize": limit, "pageNumber": page,
    }, config)


@pytest.mark.parametrize("command", ["bundles", "bundle-info"])
@pytest.mark.parametrize("option", [["--limit", "0"], ["--limit", "201"], ["--page", "0"]])
def test_invalid_bundle_cli_paging_never_sends_a_command(monkeypatch, command, option):
    send = Mock()
    monkeypatch.setattr(module, "run_command", send)

    result = CliRunner().invoke(module.asset, [command, "Builds", *option])

    assert result.exit_code == 2
    send.assert_not_called()


@pytest.mark.parametrize("command", ["bundles", "bundle-info"])
@pytest.mark.parametrize("response,exit_code", [
    ({"status": "success", "result": {"success": True, "message": "Done.", "data": {"entries": []}}}, 0),
    ({"status": "success", "result": {"success": False, "error": "Not a bundle."}}, 1),
    ({"status": "error", "error": "Not a bundle."}, 1),
], ids=["done", "refused", "unity-error"])
def test_bundle_cli_exits_with_an_error_unless_unity_answered(monkeypatch, command, response, exit_code):
    monkeypatch.setattr(module, "get_config", lambda: SimpleNamespace(format="text"))
    monkeypatch.setattr(module, "run_command", lambda *_: response)

    result = CliRunner().invoke(module.asset, [command, "Builds"])

    assert result.exit_code == exit_code, result.output
    assert ("Not a bundle." in result.output) == bool(exit_code)


FOLDER = "Builds/AssetBundles/StandaloneOSX/characters/heroes/seasonal/winter-festival/warrior"
LISTED = {"path": "Builds", "entries": [{"type": "directory", "path": FOLDER, "sizeBytes": None}]
          + [{"type": "bundle", "path": f"{FOLDER}/part-{i}", "sizeBytes": i} for i in range(24)],
          "totalEntries": 30, "pageSize": 25, "pageNumber": 1, "nextPageNumber": 2}
INSPECTED = {"path": f"{FOLDER}/part-1", "bundleName": "part-1", "entries": [{"type": "asset", "name": f"{FOLDER}/{i}.png"} for i in range(25)],
             "totalEntries": 25, "pageSize": 25, "pageNumber": 1, "nextPageNumber": None}


@pytest.mark.parametrize("wrapped", [True, False], ids=["wrapped", "direct"])
@pytest.mark.parametrize("command,data,expected", [
    ("bundles", LISTED, ["path: Builds", "totalEntries: 30", "pageSize: 25", "pageNumber: 1", "nextPageNumber: 2", f"[directory] {FOLDER}"]
     + [f"[bundle] {FOLDER}/part-{i} ({i} bytes)" for i in range(24)]),
    ("bundle-info", INSPECTED, [f"path: {FOLDER}/part-1", "bundleName: part-1", "totalEntries: 25", "pageSize: 25", "pageNumber: 1",
                                "nextPageNumber: None"] + [f"[asset] {FOLDER}/{i}.png" for i in range(25)]),
])
def test_text_output_lists_every_entry_of_the_page_in_full(monkeypatch, command, data, expected, wrapped):
    reply = {"success": True, "message": "Done.", "data": data}
    monkeypatch.setattr(module, "get_config", lambda: SimpleNamespace(format="text"))
    monkeypatch.setattr(module, "run_command", lambda *_: {"status": "success", "result": reply} if wrapped else reply)

    result = CliRunner().invoke(module.asset, [command, "Builds"])

    assert result.exit_code == 0, result.output
    assert result.output.splitlines() == expected


@pytest.mark.parametrize("command,field", [("bundles", "path"), ("bundle-info", "name")])
def test_bundle_names_stay_on_one_line_in_text_only(monkeypatch, command, field):
    name = "雪\n[asset] extra\t\x1b"
    reply = {"success": True, "data": {"path": name, "entries": [{"type": "asset", field: name}]}}
    config = SimpleNamespace(format="text")
    monkeypatch.setattr(module, "get_config", lambda: config)
    monkeypatch.setattr(module, "run_command", lambda *_: reply)

    result = CliRunner().invoke(module.asset, [command, "Builds"])
    assert result.exit_code == 0, result.output
    assert result.output.splitlines() == [f"path: {name!r}", f"[asset] {name!r}"]

    config.format = "json"
    result = CliRunner().invoke(module.asset, [command, "Builds"])
    assert json.loads(result.output) == reply

"""Tests for the path handling of create_script and the reported edit limit."""

import re
from pathlib import Path
from unittest.mock import AsyncMock

import pytest

from services.tools import manage_script as module

MANAGE_SCRIPT = Path(__file__).parents[2] / "MCPForUnity/Editor/Tools/ManageScript.cs"


@pytest.fixture
def send(monkeypatch):
    send = AsyncMock(return_value={"success": True})
    monkeypatch.setattr(module, "get_unity_instance_from_context", AsyncMock(return_value=None))
    monkeypatch.setattr(module, "send_mutation", send)
    return send


@pytest.mark.asyncio
@pytest.mark.parametrize("path, directory", [
    ("Assets/Scripts/My.cs", "Assets/Scripts"),
    ("Assets\\Scripts\\My.cs", "Assets/Scripts"),
    ("Assets\\Scripts/UI\\My.cs", "Assets/Scripts/UI"),
    ("./Assets/My.cs", "Assets"),
    ("Assets/Generated.cs/Sub Folder/My.cs", "Assets/Generated.cs/Sub Folder"),
])
async def test_create_script_normalizes_the_path(send, path, directory):
    response = await module.create_script(AsyncMock(), path, "class My {}")

    assert response["success"]
    params = send.call_args.args[3]
    assert (params["name"], params["path"]) == ("My", directory)


@pytest.mark.asyncio
@pytest.mark.parametrize("path", [
    "Scripts/My.cs", "My.cs", "", "/Assets/My.cs", "Assets/../My.cs", "Assets\\..\\..\\My.cs", "..\\Assets\\My.cs", "C:\\Assets\\My.cs",
])
async def test_create_script_rejects_paths_outside_assets(send, path):
    response = await module.create_script(AsyncMock(), path, "class My {}")

    assert response["code"] == "path_outside_assets"
    send.assert_not_called()


@pytest.mark.asyncio
@pytest.mark.parametrize("path, code", [
    ("Assets/My.cs/", "bad_extension"),
    ("Assets/My.cs/.", "bad_extension"),
    (r"Assets\Generated.CS\My.cs", "bad_path"),
    ("./Assets/Dir /My.cs", "bad_path"),
])
async def test_create_script_rejects_ambiguous_paths(send: AsyncMock, path: str, code: str) -> None:
    response = await module.create_script(AsyncMock(), path, "class My {}")

    send.assert_not_called()
    assert response["code"] == code


@pytest.mark.asyncio
async def test_reported_edit_limit_matches_unity():
    limit = re.search(r"MaxEditPayloadBytes = (\d+) \* 1024;", MANAGE_SCRIPT.read_text(encoding="utf-8"))
    response = await module.manage_script_capabilities(AsyncMock())

    assert response["data"]["max_edit_payload_bytes"] == int(limit[1]) * 1024

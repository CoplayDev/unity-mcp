from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest
from click.testing import CliRunner

from cli.commands.shader import shader
from services.tools.manage_shader import manage_shader


@pytest.mark.asyncio
async def test_diagnostics_routes_the_complete_path_without_a_shader_name(monkeypatch):
    path = "Packages/com.example.shaders/Runtime/Pen Trail.shader"
    data = {"path": path, "messages": [{"severity": "Error", "line": 12, "message": "Test error"}]}
    get_instance = AsyncMock(return_value="TestEditor")
    send = AsyncMock(return_value={"success": True, "data": data})
    monkeypatch.setattr("services.tools.manage_shader.get_unity_instance_from_context", get_instance)
    monkeypatch.setattr("services.tools.manage_shader.send_with_unity_instance", send)

    result = await manage_shader(SimpleNamespace(), action="diagnostics", path=path)

    assert send.await_args.args[1:] == (
        "TestEditor", "manage_shader", {"action": "diagnostics", "path": path},
    )
    assert result["data"] == data


def test_cli_diagnostics_preserves_package_path(monkeypatch):
    path = "Packages/com.example.shaders/Runtime/Pen Trail.shader"
    config = SimpleNamespace(format="json")
    observed = []

    def run_command(tool, params, passed_config):
        observed.append((tool, params, passed_config))
        return {"success": True, "data": {"path": path, "messages": []}}

    monkeypatch.setattr("cli.commands.shader.get_config", lambda: config)
    monkeypatch.setattr("cli.commands.shader.run_command", run_command)
    result = CliRunner().invoke(shader, ["diagnostics", path])

    assert result.exit_code == 0, result.output
    assert observed == [("manage_shader", {"action": "diagnostics", "path": path}, config)]

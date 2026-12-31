"""Exercise the server entry point without opening a socket or discovering editors."""

import os
import sys
from pathlib import Path
from unittest.mock import Mock, patch

import pytest
import yaml


@pytest.fixture
def launch(monkeypatch):
    import main

    server = Mock()
    monkeypatch.setattr(main, "create_mcp_server", lambda project_scoped_tools: server)
    monkeypatch.setattr(main, "_unity_instance_token", "")

    def start(*args, **env):
        monkeypatch.setattr(sys, "argv", ["mcp-for-unity", *args])
        # Keep machine settings out and restore the host/port that main() exports.
        with patch.dict(os.environ, {"UNITY_MCP_PROJECT_SCOPED_TOOLS": "true", **env}, clear=True):
            main.main()
        return server.run

    return start


@pytest.mark.parametrize(
    "args,env,expected",
    [
        ([], {}, "stdio"),
        ([], {"UNITY_MCP_TRANSPORT": "http"}, "http"),
        (["--transport", "stdio"], {"UNITY_MCP_TRANSPORT": "http"}, "stdio"),
        (["--transport", "http"], {"UNITY_MCP_TRANSPORT": "stdio"}, "http"),
        (["--transport", "stdio"], {"UNITY_MCP_TRANSPORT": "htp"}, "stdio"),
    ],
)
def test_transport_precedence(launch, args, env, expected):
    run = launch(*args, **env)
    if expected == "http":
        run.assert_called_once_with(transport="http", host="127.0.0.1", port=8080)
    else:
        run.assert_called_once_with(transport="stdio")


def test_remote_http_from_environment_uses_configured_port(launch):
    run = launch(
        UNITY_MCP_TRANSPORT="http",
        UNITY_MCP_HTTP_PORT="9090",
        UNITY_MCP_HTTP_REMOTE_HOSTED="true",
        UNITY_MCP_API_KEY_VALIDATION_URL="https://auth.example.com/validate",
    )
    run.assert_called_once_with(transport="http", host="127.0.0.1", port=9090)


def test_remote_http_from_environment_requires_auth(launch):
    with pytest.raises(SystemExit) as error:
        launch(UNITY_MCP_TRANSPORT="http", UNITY_MCP_HTTP_REMOTE_HOSTED="true")
    assert error.value.code == 1


def test_invalid_transport_environment_is_reported(launch, capsys):
    with pytest.raises(SystemExit) as error:
        launch(UNITY_MCP_TRANSPORT="htp")
    assert error.value.code == 2
    assert "UNITY_MCP_TRANSPORT" in capsys.readouterr().err


def test_compose_supplies_server_arguments_and_publishes_only_on_loopback(launch):
    root = Path(__file__).resolve().parents[2]
    service = yaml.safe_load((root / "docker-compose.yml").read_text())["services"]["unity-mcp-server"]
    # The Dockerfile entry point already invokes mcp-for-unity.
    run = launch(*service["command"])
    run.assert_called_once_with(transport="http", host="0.0.0.0", port=8080)
    assert service["ports"] == ["127.0.0.1:8080:8080"]

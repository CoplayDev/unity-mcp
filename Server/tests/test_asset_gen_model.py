"""Tests for the generate_model asset-gen tool and CLI command.

These are pass-through tools: they carry NO API keys and NO file bytes. The Unity
transport is fully mocked, mirroring test_manage_packages.py.
"""

import asyncio
import json
import pytest
from unittest.mock import patch, MagicMock, AsyncMock
from click.testing import CliRunner

from cli.commands.asset_gen import asset_gen
from cli.utils.config import CLIConfig
from cli.utils.connection import UnityConnectionError
from services.registry import get_registered_tools

# Importing the module registers the tool in the global registry.
from services.tools import generate_model as generate_model_module
from services.tools.generate_model import generate_model


COMMAND = "generate_model"
# Every camelCase key the tool is allowed to send. Crucially, no key/secret param.
ALLOWED_KEYS = {
    "action", "provider", "mode", "prompt", "imagePath", "imageUrl",
    "format", "targetSize", "texture", "tier", "model", "name", "outputFolder", "jobId", "authMode",
}


# =============================================================================
# Helpers / fixtures
# =============================================================================

def _call_tool(**kwargs):
    """Invoke generate_model with the Unity transport mocked; return (result, sent_args)."""
    ctx = MagicMock()
    with patch.object(generate_model_module, "get_unity_instance_from_context",
                      new=AsyncMock(return_value="unity-1")):
        with patch.object(generate_model_module, "send_with_unity_instance",
                          new=AsyncMock(return_value={"success": True, "data": {}})) as mock_send:
            result = asyncio.run(generate_model(ctx, **kwargs))
    return result, mock_send.call_args.args


def _sent_command(sent_args):
    return sent_args[2]


def _sent_params(sent_args):
    return sent_args[3]


@pytest.fixture
def runner():
    return CliRunner()


@pytest.fixture
def mock_config():
    return CLIConfig(host="127.0.0.1", port=8080, timeout=30, format="text", unity_instance=None)


@pytest.fixture
def cli_runner(runner, mock_config):
    def _invoke(args):
        with patch("cli.commands.asset_gen.get_config", return_value=mock_config):
            with patch("cli.commands.asset_gen.run_command",
                       return_value={"success": True, "message": "OK", "data": {}}) as mock_run:
                result = runner.invoke(asset_gen, args)
                return result, mock_run
    return _invoke


# =============================================================================
# Registration
# =============================================================================

class TestGenerateModelRegistration:
    def test_tool_registered_under_asset_gen_group(self):
        tools = get_registered_tools()
        tool = next((t for t in tools if t["name"] == "generate_model"), None)
        assert tool is not None
        assert tool["group"] == "asset_gen"


# =============================================================================
# Action routing + param mapping
# =============================================================================

class TestGenerateModelRouting:
    def test_rodin_requires_no_bridge_credentials(self):
        _, sent = _call_tool(action="generate", provider="rodin", mode="text", prompt="oak stool", auth_mode="public_trial")
        assert _sent_params(sent) == {
            "action": "generate", "provider": "rodin", "mode": "text", "prompt": "oak stool", "authMode": "public_trial",
        }

    def test_generate_routes_to_command(self):
        _, sent = _call_tool(action="generate", provider="tripo", mode="text", prompt="a chair")
        assert _sent_command(sent) == COMMAND
        assert _sent_params(sent)["action"] == "generate"

    def test_status_routes_with_job_id(self):
        _, sent = _call_tool(action="status", job_id="abc123")
        assert _sent_command(sent) == COMMAND
        params = _sent_params(sent)
        assert params["action"] == "status"
        assert params["jobId"] == "abc123"

    def test_cancel_routes_with_job_id(self):
        _, sent = _call_tool(action="cancel", job_id="zzz")
        assert _sent_params(sent) == {"action": "cancel", "jobId": "zzz"}

    def test_list_providers_routes(self):
        _, sent = _call_tool(action="list_providers")
        assert _sent_params(sent) == {"action": "list_providers"}

    def test_action_is_lowercased(self):
        _, sent = _call_tool(action="STATUS", job_id="abc")
        assert _sent_params(sent)["action"] == "status"

    def test_param_camelcase_mapping(self):
        _, sent = _call_tool(
            action="generate",
            image_path="Assets/ref.png",
            image_url="http://x/y.png",
            target_size=1.5,
            output_folder="Assets/Generated/Models",
            job_id="j1",
        )
        params = _sent_params(sent)
        assert params["imagePath"] == "Assets/ref.png"
        assert params["imageUrl"] == "http://x/y.png"
        assert params["targetSize"] == 1.5
        assert params["outputFolder"] == "Assets/Generated/Models"
        assert params["jobId"] == "j1"
        # snake_case keys must never reach Unity
        for snake in ("image_path", "image_url", "target_size", "output_folder", "job_id"):
            assert snake not in params

    def test_model_param_passthrough(self):
        _, sent = _call_tool(action="generate", provider="tripo", prompt="x", model="v3.1-20260211")
        params = _sent_params(sent)
        assert params["model"] == "v3.1-20260211"

    def test_model_omitted_is_dropped(self):
        _, sent = _call_tool(action="generate", provider="tripo", prompt="x")
        assert "model" not in _sent_params(sent)

    def test_none_values_stripped(self):
        _, sent = _call_tool(action="generate", provider="tripo", prompt="x")
        params = _sent_params(sent)
        assert params == {"action": "generate", "provider": "tripo", "prompt": "x"}
        assert all(v is not None for v in params.values())

    def test_no_secret_keys_in_payload(self):
        """The payload must never carry a key/secret; keys are a subset of the allowed set."""
        _, sent = _call_tool(
            action="generate", provider="tripo", mode="image", prompt="p",
            image_path="a.png", image_url="b", format="fbx", target_size=2.0,
            texture=True, tier="standard", name="Chair",
            output_folder="Assets/Generated/Models", job_id="j",
        )
        params = _sent_params(sent)
        assert set(params.keys()).issubset(ALLOWED_KEYS)
        joined = " ".join(params.keys()).lower()
        for forbidden in ("key", "secret", "token", "apikey", "password"):
            assert forbidden not in joined

    def test_non_dict_response_guarded(self):
        ctx = MagicMock()
        with patch.object(generate_model_module, "get_unity_instance_from_context",
                          new=AsyncMock(return_value="u")):
            with patch.object(generate_model_module, "send_with_unity_instance",
                              new=AsyncMock(return_value="oops")):
                result = asyncio.run(generate_model(ctx, action="status", job_id="j"))
        assert result["success"] is False
        assert "oops" in result["message"]


# =============================================================================
# CLI smoke
# =============================================================================

class TestGenerateModelCLI:
    def test_generate_model_cli(self, cli_runner):
        result, mock_run = cli_runner([
            "generate-model", "--provider", "tripo", "--mode", "text",
            "--prompt", "a chair", "--target-size", "1.5",
        ])
        assert result.exit_code == 0
        command = mock_run.call_args.args[0]
        params = mock_run.call_args.args[1]
        assert command == COMMAND
        assert params["action"] == "generate"
        assert params["provider"] == "tripo"
        assert params["targetSize"] == 1.5
        assert set(params.keys()).issubset(ALLOWED_KEYS)

    def test_status_cli(self, cli_runner):
        result, mock_run = cli_runner(["status", "--job-id", "abc123"])
        assert result.exit_code == 0
        command = mock_run.call_args.args[0]
        params = mock_run.call_args.args[1]
        assert command == COMMAND
        assert params == {"action": "status", "jobId": "abc123"}


@pytest.mark.parametrize("provider", [None, "tripo"])
def test_trial_confirmation_cannot_reach_a_different_provider(provider):
    with patch.object(generate_model_module, "get_unity_instance_from_context", new=AsyncMock(return_value="u")), \
            patch.object(generate_model_module, "send_with_unity_instance", new=AsyncMock()) as send:
        result = asyncio.run(generate_model(MagicMock(), action="generate", provider=provider, auth_mode="public_trial"))
    send.assert_not_awaited()
    assert not result["success"] and "auth_mode" in result["error"]


@pytest.mark.parametrize("provider,action,allow_retry", [
    ("rodin", "generate", False), ("RODIN", "generate", False),
    ("tripo", "generate", True), ("rodin", "status", True),
])
def test_rodin_submission_not_replayed(provider, action, allow_retry):
    with patch.object(generate_model_module, "get_unity_instance_from_context", new=AsyncMock(return_value="u")), \
            patch.object(generate_model_module, "send_with_unity_instance", new=AsyncMock(
                return_value={"success": False, "hint": "retry"})) as send:
        result = asyncio.run(generate_model(MagicMock(), action=action, provider=provider))
        send.assert_awaited_once()
        assert send.call_args.kwargs["retry_on_reload"] is allow_retry
        if not allow_retry:
            assert "hint" not in result
            assert "Do not resubmit" in result["error"]


@pytest.mark.parametrize("mode,flag,allowed", [
    ("public_trial", None, True), ("personal", "personal", True),
    ("personal", None, False), ("personal", "public_trial", False),
    ("public_trial", "personal", False), ("unavailable", None, False),
])
def test_rodin_cli_preflight(runner, mock_config, mode, flag, allowed):
    mock_config.unity_instance = "Game@bbb"
    args = ["generate-model", "--provider", "rodin", "--prompt", "oak stool"]
    if flag:
        args.extend(["--auth-mode", flag])
    provider = {"id": "rodin", "enabled": True, "auth_mode": mode}
    responses = [
        {"status": "success", "result": {"success": True, "data": {"providers": [provider]}}},
        {"status": "success", "result": {"success": True, "data": {"job_id": "abc123"}}},
    ]
    with patch("cli.commands.asset_gen.get_config", return_value=mock_config), \
            patch("cli.commands.asset_gen.run_command", side_effect=responses) as send:
        result = runner.invoke(asset_gen, args)
    assert send.call_args_list[0].args[1] == {"action": "list_providers"}
    assert send.call_count == (2 if allowed else 1)
    assert (result.exit_code == 0) is allowed
    if allowed:
        assert send.call_args.args[1]["authMode"] == mode
        assert ("Charges may apply" if mode == "personal" else "rate limits") in result.output
        assert "--instance Game@bbb asset-gen status --job-id abc123" in result.output


@pytest.mark.parametrize("response", [
    {"status": "success", "result": {"success": False, "error": "lookup failed"}},
    {"success": True, "data": {"providers": []}},
])
def test_rodin_cli_failed_lookup_is_not_disabled(runner, mock_config, response):
    with patch("cli.commands.asset_gen.get_config", return_value=mock_config), \
            patch("cli.commands.asset_gen.run_command", return_value=response) as send:
        result = runner.invoke(asset_gen, ["generate-model", "--provider", "rodin", "--prompt", "stool"])
    send.assert_called_once_with(COMMAND, {"action": "list_providers"}, mock_config)
    assert result.exit_code == 1
    assert "Cannot check Rodin" in result.output


def test_resume_sends_only_local_id(cli_runner):
    result, send = cli_runner(["resume", "--job-id", "local"])
    assert result.exit_code == 0
    assert send.call_args.args[1] == {"action": "resume", "jobId": "local"}


def test_rodin_legacy_lost_ack_no_second_attempt():
    with patch.object(generate_model_module, "get_unity_instance_from_context", new=AsyncMock(return_value="u")), \
            patch("transport.unity_transport._is_http_transport", return_value=False), \
            patch("transport.legacy.unity_connection.get_unity_connection") as get_connection:
        send = get_connection.return_value.send_command
        send.side_effect = ConnectionResetError("lost ack")
        result = asyncio.run(generate_model(MagicMock(), action="generate", provider="rodin", auth_mode="personal"))
    send.assert_called_once()
    assert send.call_args.kwargs["max_attempts"] == 0
    assert "Do not resubmit" in result["error"]


@pytest.mark.parametrize("reply", [
    {"hint": "retry", "result": {"success": False}},
    {"status": "error", "result": {"hint": "retry"}},
    UnityConnectionError("lost acknowledgement"),
])
def test_rodin_cli_does_not_replay_uncertain_submission(runner, mock_config, reply):
    data = {"providers": [{"id": "rodin", "enabled": True, "auth_mode": "public_trial"}]}
    with patch("cli.commands.asset_gen.get_config", return_value=mock_config), \
            patch("cli.commands.asset_gen.run_command", side_effect=[{"success": True, "data": data}, reply]) as send:
        result = runner.invoke(asset_gen, ["generate-model", "--provider", "rodin", "--prompt", "stool"])
    assert [c.args[1]["action"] for c in send.call_args_list] == ["list_providers", "generate"]
    assert result.exit_code == 1 and "Do not resubmit" in result.stderr


def test_rodin_cli_json_keeps_warnings_on_stderr(runner, mock_config):
    mock_config.format = "json"
    data = {"providers": [{"id": "rodin", "enabled": True, "auth_mode": "public_trial"}]}
    pending = {"success": True, "data": {"job_id": "j1"}}
    with patch("cli.commands.asset_gen.get_config", return_value=mock_config), \
            patch("cli.commands.asset_gen.run_command", side_effect=[{"success": True, "data": data}, pending]):
        result = runner.invoke(asset_gen, ["generate-model", "--provider", "rodin", "--prompt", "stool"])
    assert json.loads(result.stdout) == pending
    assert "public trial" in result.stderr and "j1" in result.stderr

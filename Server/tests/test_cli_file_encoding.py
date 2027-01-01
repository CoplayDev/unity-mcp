"""Files the CLI sends to Unity are read by their own encoding, not by the locale's (cp125x on Windows)."""

import json
from unittest.mock import patch

import pytest
from click.testing import CliRunner

from cli.main import cli

SHADER = 'Shader "Custom/Işık" { // 光 – ü\n}\n'


# PowerShell's ">" writes UTF-16, or UTF-8 with a BOM, depending on its version and settings.
ENCODINGS = ["utf-8", "utf-8-sig", "utf-16"]


@pytest.mark.parametrize("args", [["create", "Glow"], ["update", "Assets/Shaders/Glow.shader"]])
@pytest.mark.parametrize("encoding", ENCODINGS)
def test_shader_file_reaches_unity_unchanged(tmp_path, args, encoding):
    source = tmp_path / "Glow.shader"
    source.write_text(SHADER, encoding=encoding)
    with patch("cli.commands.shader.run_command", return_value={"success": True}) as mock_run:
        result = CliRunner().invoke(cli, ["shader", *args, "--file", str(source)])
    assert result.exit_code == 0, result.output
    assert mock_run.call_args[0][1]["contents"] == SHADER


@pytest.mark.parametrize(
    "data",
    ["// ü\n".encode("cp1252"), "// ü\n".encode("utf-32"), b"\xef", b"\xef\xbb"],
    ids=["cp1252", "utf-32", "bom-1-byte", "bom-2-bytes"],
)
def test_shader_file_that_is_not_utf8_is_refused(tmp_path, data):
    source = tmp_path / "Glow.shader"
    source.write_bytes(data)
    with patch("cli.commands.shader.run_command") as mock_run:
        result = CliRunner().invoke(cli, ["shader", "create", "Glow", "--file", str(source)])
    assert result.exit_code == 1
    assert "is not UTF-8" in result.output
    mock_run.assert_not_called()


@pytest.mark.parametrize("encoding", ENCODINGS)
def test_batch_file_reaches_unity_unchanged(tmp_path, encoding):
    commands = [{"tool": "manage_gameobject", "params": {"action": "create", "name": "Işık 光"}}]
    batch_file = tmp_path / "commands.json"
    batch_file.write_text(json.dumps(commands, ensure_ascii=False), encoding=encoding)
    with patch("cli.commands.batch.run_command", return_value={"success": True, "data": {"results": []}}) as mock_run:
        result = CliRunner().invoke(cli, ["batch", "run", str(batch_file)])
    assert result.exit_code == 0, result.output
    assert mock_run.call_args[0][1]["commands"] == commands

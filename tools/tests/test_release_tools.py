"""Exercise the release tools without publishing a package or editing the checkout."""
import json
from pathlib import Path
import shutil
import subprocess
import sys
from unittest.mock import Mock

import pytest

TOOLS = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(TOOLS))
import generate_mcpb as bundle
import prepare_unity_asset_store_release as store
import update_versions as versions


def test_version_bump_and_dry_run(tmp_path):
    # The CLI resolves every output relative to its own file.
    script = tmp_path / "tools/update_versions.py"
    script.parent.mkdir()
    shutil.copyfile(versions.__file__, script)
    files = {
        "MCPForUnity/package.json": '{"name": "unity", "version": "1.0.0"}',
        "manifest.json": '{"name": "bundle", "version": "1.0.0"}',
        "Server/pyproject.toml": '[project]\nversion = "1.0.0"\n[tool.other]\nversion = "4.0.0"\n',
        "Server/uv.lock": '[[package]]\nname = "mcpforunityserver"\nversion = "1.0.0"\n',
        "Server/README.md": "git+https://github.com/CoplayDev/unity-mcp@v1.0.0#subdirectory=Server",
    }
    for name, content in files.items():
        path = tmp_path / name
        path.parent.mkdir(exist_ok=True)
        path.write_text(content, encoding="utf-8")

    command = [sys.executable, "-I", "-X", "utf8", str(script), "--version", "2.0.0"]
    subprocess.run([*command, "--dry-run"], check=True)
    for name, content in files.items():
        assert (tmp_path / name).read_text(encoding="utf-8") == content

    subprocess.run(command, check=True)
    for name, content in files.items():
        updated = (tmp_path / name).read_text(encoding="utf-8")
        expected = content.replace("1.0.0", "2.0.0")
        if name.endswith(".json"):
            assert json.loads(updated) == json.loads(expected)
        else:
            assert updated == expected


def test_package_version_requires_valid_metadata(tmp_path, monkeypatch):
    package = tmp_path / "package.json"
    monkeypatch.setattr(versions, "PACKAGE_JSON", package)
    with pytest.raises(FileNotFoundError):
        versions.load_package_version()
    package.write_text("{invalid", encoding="utf-8")
    with pytest.raises(json.JSONDecodeError):
        versions.load_package_version()
    package.write_text('{"version": "2.0.0"}', encoding="utf-8")
    assert versions.load_package_version() == "2.0.0"


def test_fixed_package_link_preserves_branch_links(tmp_path, monkeypatch):
    readme = tmp_path / "README.md"
    url = "https://github.com/CoplayDev/unity-mcp.git?path=/MCPForUnity#"
    readme.write_text(f"{url}v1.0.0\n{url}beta", encoding="utf-8")
    monkeypatch.setattr(versions, "REPO_ROOT", tmp_path)
    monkeypatch.setattr(versions, "ROOT_README", readme)
    versions.update_root_readme("2.0.0")
    assert readme.read_text(encoding="utf-8") == f"{url}v2.0.0\n{url}beta"


def test_pack_stages_the_release_files(tmp_path, monkeypatch):
    output = tmp_path / "test.mcpb"
    icon = tmp_path / "custom.png"
    icon.write_bytes(b"test icon")

    def pack(command, *, cwd, check, **kwargs):
        assert command == ["npx", "@anthropic-ai/mcpb", "pack", ".", str(output)]
        assert check
        manifest = json.loads((cwd / "manifest.json").read_text(encoding="utf-8"))
        assert manifest["version"] == "2.0.0"
        assert manifest["icon"] == icon.name
        assert (cwd / icon.name).read_bytes() == icon.read_bytes()
        for name in ("LICENSE", "README.md"):
            assert (cwd / name).read_bytes() == (bundle.REPO_ROOT / name).read_bytes()
        output.write_bytes(b"packed")
        return subprocess.CompletedProcess(command, 0, stdout="ok")

    monkeypatch.setattr(bundle.subprocess, "run", pack)
    assert bundle.generate_mcpb("2.0.0", output, icon) == output


def test_pack_fails_on_cli_error_or_missing_output(tmp_path, monkeypatch):
    output = tmp_path / "test.mcpb"
    run = Mock(side_effect=subprocess.CalledProcessError(1, "npx"))
    monkeypatch.setattr(bundle.subprocess, "run", run)
    with pytest.raises(subprocess.CalledProcessError):
        bundle.generate_mcpb("2.0.0", output, bundle.DEFAULT_ICON)
    run.side_effect = None
    with pytest.raises(RuntimeError, match="not created"):
        bundle.generate_mcpb("2.0.0", output, bundle.DEFAULT_ICON)


def test_asset_store_stages_edits_and_backs_up_previous_package(tmp_path, monkeypatch):
    source = tmp_path / "MCPForUnity/Editor"
    project = tmp_path / "Upload"
    dest = project / "Assets/MCPForUnity"
    dest.mkdir(parents=True)
    (dest / "old").write_text("previous", encoding="utf-8")
    setup = "Setup/SetupWindowService.cs"
    http = "Helpers/HttpEndpointUtility.cs"
    connection = "Windows/Components/Connection/McpConnectionSection.cs"
    for name in (setup, http, connection, "MenuItems/MCPForUnityMenu.cs"):
        (source / name).parent.mkdir(parents=True)
        shutil.copyfile(TOOLS.parent / "MCPForUnity/Editor" / name, source / name)

    argv = [
        "prepare", "--repo-root", str(tmp_path), "--asset-project", str(project),
        "--remote-url", "https://example.org", "--backup",
    ]
    monkeypatch.setattr(sys, "argv", [*argv, "--dry-run"])
    assert store.main() == 0
    assert (dest / "old").exists()
    assert not (project / "AssetStoreBackups").exists()

    monkeypatch.setattr(sys, "argv", argv)
    assert store.main() == 0
    assert not (dest / "old").exists()
    assert next(project.glob("AssetStoreBackups/*/old")).read_text() == "previous"
    staged = dest / "Editor"
    assert "[InitializeOnLoad]" not in store.read_text(staged / setup)
    assert 'DefaultRemoteBaseUrl = "https://example.org"' in store.read_text(staged / http)
    assert "transportDropdown.Init(TransportProtocol.HTTPRemote)" in store.read_text(staged / connection)
    assert 'scope = "remote";' in store.read_text(staged / connection)
    for name in (setup, http, connection):
        assert (source / name).read_bytes() == (TOOLS.parent / "MCPForUnity/Editor" / name).read_bytes()


@pytest.mark.parametrize("content", ["unrelated\n", "target\ntarget\n"])
def test_asset_store_rejects_missing_or_ambiguous_edits(tmp_path, content):
    path = tmp_path / "source.cs"
    store.write_text(path, content)
    with pytest.raises(RuntimeError):
        store.replace_once(path, "target", "new")
    with pytest.raises(RuntimeError):
        store.remove_line_exact(path, "target")
    assert store.read_text(path) == content

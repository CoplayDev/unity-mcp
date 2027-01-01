"""Exercise the maintainer command with real local refs and no GitHub credentials."""
import os
from pathlib import Path
import shutil
import subprocess

import pytest


SCRIPT = Path(__file__).resolve().parents[1] / "verify-fork-pr.sh"
pytestmark = pytest.mark.skipif(not (shutil.which("bash") and shutil.which("jq")), reason="needs bash and jq")


@pytest.fixture
def verify(tmp_path, monkeypatch):
    monkeypatch.chdir(tmp_path)
    monkeypatch.setenv("GIT_ALLOW_PROTOCOL", "file")
    monkeypatch.setenv("GIT_CONFIG_GLOBAL", os.devnull)
    monkeypatch.setenv("PATH", str(tmp_path) + os.pathsep + os.environ["PATH"])

    def git(*args):
        return subprocess.check_output(["git", *args], text=True).strip()

    git("init", "-q")
    git("config", "user.name", "Test")
    git("config", "user.email", "test@example.invalid")
    git("config", f"url.{tmp_path}.insteadOf", "https://github.com/CoplayDev/unity-mcp.git")
    Path("tools").mkdir()
    Path("tools/unity-versions.json").write_text('{"versions":[{"id":"6"}]}')
    git("add", "tools")
    git("commit", "-qm", "base")
    monkeypatch.setenv("BASE", git("rev-parse", "HEAD"))
    Path("gh").write_text(r'''#!/bin/bash
set -eu
case "$2" in
  */pulls/42)
    if [[ $CASE == changed && -f ../started ]]; then HEAD_SHA=$BASE; fi
    echo '{"state":"open","base":{"ref":"beta"},"head":{"repo":{"fork":true,"full_name":"fork/repo"},"sha":"'$HEAD_SHA'"}}' ;;
  */git/ref/heads/beta) echo "$BASE" ;;
  */git/refs)
    git update-ref "${4#ref=}" "${6#sha=}"
    touch ../started
    if [[ $CASE == lost_response ]]; then exit 1; fi ;;
  */unity-tests.yml/dispatches) echo '{"workflow_run_id":1}' ;;
  */e2e-bridge.yml/dispatches) echo '{"workflow_run_id":2}' ;;
  */runs/1|*/runs/2)
    echo '{"head_sha":"'$HEAD_SHA'","event":"workflow_dispatch","status":"completed","conclusion":"success"}' ;;
  */runs/1/jobs*) echo '{"jobs":[{"name":"Test in editmode on Unity 6","conclusion":"success"}]}' ;;
  */runs/2/jobs*)
    if [[ $CASE == skipped ]]; then echo '{"jobs":[{"name":"e2e-bridge","conclusion":"skipped"}]}'
    else echo '{"jobs":[{"name":"e2e-bridge","conclusion":"success"}]}'; fi ;;
  *) exit 2 ;;
esac
''')
    Path("gh").chmod(0o755)

    def run(case):
        git("commit", "-qam", "candidate", "--allow-empty")
        sha = git("rev-parse", "HEAD")
        result = subprocess.run(["bash", SCRIPT, "42", "--reviewed", sha], cwd="tools",
                                env=dict(os.environ, CASE=case, HEAD_SHA=sha), text=True, capture_output=True)
        assert not git("tag"), result.stderr
        return result

    return run


def test_workflow_guard_from_subdirectory(verify):
    Path(".github/workflows").mkdir(parents=True)
    Path(".github/workflows/new.yml").write_text("on: push")
    subprocess.run(["git", "add", ".github"], check=True)
    result = verify("success")
    assert result.returncode and not Path("started").exists(), result.stderr


@pytest.mark.parametrize("case", ["success", "skipped", "changed", "lost_response"])
def test_requires_test_jobs_and_unchanged_head(verify, case):
    result = verify(case)
    assert Path("started").exists(), result.stderr
    assert (result.returncode == 0) == (case == "success"), result.stderr
    assert ("Verified #42" in result.stdout) == (case == "success")

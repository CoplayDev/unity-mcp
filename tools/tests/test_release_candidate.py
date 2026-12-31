"""Offline release checks. No branch, tag or remote is modified."""

import json
from pathlib import Path
import shutil
import subprocess
import sys

import pytest
import yaml

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tools"))
import verify_release as release  # noqa: E402


def jobs(name):
    return yaml.safe_load((ROOT / ".github/workflows" / name).read_text(encoding="utf-8"))["jobs"]


def test_publishers_use_the_tested_commits():
    stable = jobs("release.yml")
    beta = jobs("beta-release.yml")
    candidate = "${{ needs.candidate.outputs.sha }}"
    push = "${{ github.sha }}"
    for workflow, ref in ((stable, candidate), (beta, push)):
        for gate in ("unity_tests", "python_tests"):
            assert workflow[gate]["with"]["ref"] == ref
        assert workflow["unity_tests"]["with"]["require_execution"] is True
    assert stable["bump"]["steps"][0]["with"]["ref"] == candidate
    for publisher in ("publish_docker", "publish_pypi", "publish_mcpb"):
        assert stable[publisher]["steps"][0]["with"]["ref"] == "${{ needs.bump.outputs.merge_sha }}"
    for publisher in ("publish_pypi_prerelease", "update_unity_beta_version"):
        assert beta[publisher]["steps"][0]["with"]["ref"] == push
    tag = next(step for step in stable["bump"]["steps"] if step.get("id") == "tag")
    assert tag["env"]["MERGE_SHA"] == "${{ steps.promote.outputs.merge_sha }}"
    assert tag["run"].index("verify_release.py merge") < tag["run"].index('git tag -a "$TAG" "$MERGE_SHA"')


def test_skipped_unity_matrix_blocks_only_opted_in_callers():
    gate = jobs("unity-tests.yml")["release_gate"]
    assert gate["needs"] == "testAllModes"
    assert "!cancelled()" in gate["if"] and "inputs.require_execution" in gate["if"]
    step = gate["steps"][0]
    assert step["env"]["RESULT"] == "${{ needs.testAllModes.result }}"
    assert '"$RESULT" != "success"' in step["run"] and "exit 1" in step["run"]


@pytest.mark.parametrize("branch", ["beta", "main"])
def test_branch_advance_after_tests_aborts_promotion(monkeypatch, branch):
    refs = {"beta": "tested", "main": "base"}
    monkeypatch.setattr(release, "git", lambda *args: "\n".join(
        f"{sha}\trefs/heads/{ref}" for ref, sha in refs.items()))
    release.check_branches("tested", "base")
    refs[branch] = "new-untested-commit"
    with pytest.raises(ValueError, match=branch):
        release.check_branches("tested", "base")


def test_merge_must_have_exact_parents_and_release_tree(monkeypatch):
    results = {
        ("show", "-s", "--format=%P", "merge"): "base verified",
        ("rev-parse", "merge^{tree}"): "versioned-tree",
        ("rev-parse", "verified^{tree}"): "versioned-tree",
    }
    monkeypatch.setattr(release, "git", lambda *args: results[args])
    release.check_merge("base", "verified", "merge")
    for base, head in (("moved", "verified"), ("base", "other")):
        with pytest.raises(ValueError, match="base or head"):
            release.check_merge(base, head, "merge")
    results["rev-parse", "merge^{tree}"] = "unexpected-tree"
    with pytest.raises(ValueError, match="content"):
        release.check_merge("base", "verified", "merge")


def test_version_commit_rejects_changes_even_inside_a_manifest(monkeypatch):
    before = {
        "MCPForUnity/package.json": '{"version":"1.0.1-beta.2"}',
        "manifest.json": '{"version":"1.0.0"}',
        "Server/pyproject.toml": '[project]\nversion = "1.0.0"\ndependencies = ["click"]',
        "Server/uv.lock": '[[package]]\nname = "mcpforunityserver"\nversion = "1.0.0"',
        "Server/README.md": "git+https://github.com/CoplayDev/unity-mcp@v1.0.0#subdirectory=Server",
    }
    after = {path: text.replace("1.0.0", "1.0.1") for path, text in before.items()}
    after["MCPForUnity/package.json"] = json.dumps({"version": "1.0.1"})

    head = "version-commit"

    def fake_git(*args):
        if args[0] == "rev-parse":
            return head
        if args[0] == "diff":
            return "\n".join(after) if "--name-only" in args else ""
        if args[1] == "-s":
            return "candidate"
        ref, path = args[1].split(":")
        return (before if ref == "candidate" else after)[path]

    monkeypatch.setattr(release, "git", fake_git)
    release.check_bump("candidate", "1.0.1")
    # A stable candidate with no version changes can still be promoted with "none".
    head = "candidate"
    before = after.copy()
    release.check_bump("candidate", "1.0.1")
    with pytest.raises(ValueError, match="package.json"):
        release.check_bump("candidate", "1.0.2")
    head = "version-commit"
    after["Server/pyproject.toml"] += '\nother = "changed"'
    with pytest.raises(ValueError, match="pyproject.toml"):
        release.check_bump("candidate", "1.0.1")
    after["Server/src/main.py"] = "untested"
    with pytest.raises(ValueError, match="Unexpected paths"):
        release.check_bump("candidate", "1.0.1")


@pytest.mark.parametrize("scenario", [
    "ready", "timeout", "head_moved", "base_moved", "beta_moved", "denied", "unmerged",
])
def test_promotion_waits_then_requests_at_most_one_immediate_merge(tmp_path, scenario):
    """Run the real Bash step with only shell builtins and local command doubles."""
    bash = shutil.which("bash")
    if not bash:
        pytest.skip("the release job runs on Ubuntu with bash")
    steps = jobs("release.yml")["bump"]["steps"]
    promote = next(step for step in steps if step.get("id") == "promote")
    assert promote["timeout-minutes"] > 0
    assert "--auto" not in promote["run"] and "--admin" not in promote["run"]
    stubs = r'''
    sleep() { :; }
    python3() {
      echo "verify $*" >> calls
      [[ "$SCENARIO" != beta_moved ]]
    }
    gh() {
      if [[ "$1 $2" == "pr view" ]]; then
        echo poll >> calls
        status=CLEAN
        base="$GITHUB_SHA"
        head="$HEAD_SHA"
        if [[ ! -e polled || "$SCENARIO" == timeout ]]; then
          status=BLOCKED
          : > polled
        elif [[ "$SCENARIO" == head_moved ]]; then
          head=changed
        elif [[ "$SCENARIO" == base_moved ]]; then
          base=changed
        fi
        printf 'OPEN\tfalse\tmain\t%s\t%s\t%s\n' "$base" "$head" "$status"
      elif [[ "$1" == api ]]; then
        echo "merge $*" >> calls
        if [[ "$SCENARIO" == denied ]]; then return 1; fi
        if [[ "$SCENARIO" != unmerged ]]; then echo "$MERGED"; fi
      else
        echo unexpected >> calls
        return 1
      fi
    }
    '''
    output = tmp_path / "outputs"
    merged = "e" * 40
    result = subprocess.run(
        [bash, "-c", stubs + promote["run"]], cwd=tmp_path, timeout=10,
        env={"PATH": "", "SCENARIO": scenario, "GITHUB_OUTPUT": str(output), "MERGED": merged,
             "GITHUB_REPOSITORY": "owner/repo", "PR_NUMBER": "42", "HEAD_SHA": "verified",
             "CANDIDATE_SHA": "tested", "GITHUB_SHA": "base"},
        text=True, capture_output=True,
    )
    calls = (tmp_path / "calls").read_text().splitlines()
    assert "unexpected" not in calls
    assert calls.count("poll") == (120 if scenario == "timeout" else 2)
    if scenario in {"ready", "denied", "unmerged"}:
        assert calls[:-1] == ["poll", "poll", "verify tools/verify_release.py branches tested base"]
        assert calls[-1].startswith("merge api --method PUT repos/owner/repo/pulls/42/merge ")
        assert "-f merge_method=merge -f sha=verified" in calls[-1]
        assert "select(.merged == true) | .sha" in calls[-1]
    else:
        assert not any(line.startswith("merge ") for line in calls)
    if scenario == "ready":
        assert result.returncode == 0, result.stderr
        assert output.read_text().strip() == f"merge_sha={merged}"
    else:
        assert result.returncode != 0
        assert not output.exists()

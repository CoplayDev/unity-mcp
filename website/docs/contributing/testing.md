---
id: testing
slug: /contributing/testing
title: Testing
sidebar_label: Testing
description: How to run Python and Unity tests locally, what CI runs, and how to add new tests.
---

# Testing

Choose checks for the code you changed. The harness unit tests can run offline after dependency installation. The live bridge harness requires an activated Unity Editor.

## Python tests

Run from the repository root. The `dev` extra includes pytest and its plugins. The `--locked` flag checks the environment against `Server/uv.lock`.

```bash
# Server tests
uv run --project Server --locked --extra dev python -m pytest Server/tests/ -v

# Harness, CI and release tooling tests
uv run --project Server --locked --extra dev python -m pytest tools/tests/ -v

# Single file
uv run --project Server --locked --extra dev python -m pytest Server/tests/test_manage_material.py -v
```

CI workflow: `.github/workflows/python-tests.yml`. It runs the tests on Python 3.10 and 3.14; coverage is uploaded to Codecov from the 3.10 job.

### Adding a Python test

For a new tool `manage_<domain>`, add `Server/tests/test_manage_<domain>.py`. Existing tests are the best template — most are integration-style: they spin up a fake Unity bridge, call the tool, and assert on the dispatched payload.

## Unity tests

Location: `TestProjects/UnityMCPTests/Assets/Tests/`

- **EditMode** (60+ files): tool validation, parser edge cases, scene paging, domain reload resilience, batch execution, AI property matching, scriptable objects, animation, physics, gameobject lifecycle
- **PlayMode**: basic integration smoke tests

To run locally, open `TestProjects/UnityMCPTests` in Unity, then **Window → General → Test Runner**.

The Unity matrix in `.github/workflows/unity-tests.yml` runs EditMode and a separate domain reload pass. The bridge workflow in `.github/workflows/e2e-bridge.yml` runs smoke, EditMode and PlayMode on its pinned Editor. Both workflows require Unity license secrets.

### Local headless test harness

Close `TestProjects/UnityMCPTests` before launching a new Editor. Run from the repository root with a Hub-activated Editor installed. The harness uses the locked server dependencies for bridge communication.

```bash
# Run all three legs and treat PlayMode failures as blocking.
uv run --project Server --locked --extra dev python tools/local_harness.py --strict-playmode

# Run a subset without the initial warm-up import.
uv run --project Server --locked --extra dev python tools/local_harness.py --legs smoke,editmode --no-warmup
```

By default, the harness opens `TestProjects/UnityMCPTests` in a headless Editor with an isolated stdio registry and closes it after the run. Use `--project-path` to select a different project by absolute path or by path relative to the repository root. It checks the project path, a fresh ready heartbeat and the live Editor's project root before dispatching tests.

**Protect your scenes.** Smoke creates and deletes GameObjects, and tests can change project state. Use a disposable checkout. When the harness starts and closes the default test project for EditMode or PlayMode, it checks that every open scene is clean. It then creates a named scratch scene and removes its scene file and metadata after teardown. If it cannot verify a clean scene set, setup fails.

**Reuse an Editor.** To attach to an existing stdio bridge, use `--reuse`. The default registry for reuse is `~/.unity-mcp`. If you started the Editor with `--keep-alive`, use the printed `--status-dir` and the same `--project-path`. The harness leaves the Editor running in either case. Custom projects and both of these modes skip automatic scene preparation. Start with a clean, saved scene before running smoke and Unity tests together.

```bash
# Existing bridge for the default test project
uv run --project Server --locked --extra dev python tools/local_harness.py --reuse --legs smoke

# Inspect flags and defaults without starting Unity
uv run --project Server --locked --extra dev python tools/local_harness.py --help
```

**Read the results.** Each completed leg updates `reports/junit-all.xml`. Smoke writes to `reports/junit-e2e-bridge.xml` by default. Set `--junit` for a different smoke file. Other reports and diagnostic logs go beside it unless you set `--reports`. PlayMode assertion failures appear in the XML even when the default exit code is zero.
The harness always blocks if it cannot confirm an idle editor, start a test job, retrieve its
result or validate the report. A lost start reply may mean the job already started. Check the
editor before retrying.

**When a run times out.** The watchdog stays active through shutdown and the final report.
After `--overall-timeout`, it allows up to 0.5 seconds to publish `setup.timeout` and up to
11 seconds for cleanup, then exits with code 2. If the filesystem stalls, the aggregate
report may be missing or stale. Check the exit code. If shutdown cannot be confirmed,
the harness preserves the scratch scene and registry so you can inspect the Editor.

| Exit | Meaning |
|---|---|
| `0` | All blocking legs passed. PlayMode test failures block with `--strict-playmode`. |
| `1` | A blocking test leg failed. |
| `2` | Setup or job tracking failed, the report was malformed, the bridge was unavailable or the overall timeout expired. |
| `3` | The project failed to compile, including on a PlayMode-only run. |
| `4` | Unity reported a license or Hub seat failure. |
| `5` | No matching Editor was found. |

### Adding a Unity test

Mirror the C# tool you're adding. For `ManageNavigation.cs` in `MCPForUnity/Editor/Tools/`, create `TestProjects/UnityMCPTests/Assets/Tests/EditMode/Editor/ManageNavigationTests.cs`. Use the existing assembly definition (`MCPForUnityTests.Editor.asmdef`) so the suite picks it up automatically.

## Multi-version compile matrix

This is the most common pre-push surprise: code that builds on your Unity version fails on another supported version because of an API rename. The local matrix check prevents that.

```bash
tools/check-unity-versions.sh           # compile-only across installed Unity Hub editors
tools/check-unity-versions.sh --full    # full EditMode test run on each version
```

The matrix is `tools/unity-versions.json`. The script discovers Unity installations via Unity Hub's standard locations on macOS, Windows, and Linux.

When you touch anything in `MCPForUnity/Runtime/Helpers/Unity*Compat.cs` or any `#if UNITY_*_OR_NEWER` block, run this. The [Unity Compat Shims](/architecture/unity-compat) doc explains the policy.

## Pre-push hook

`tools/install-hooks.sh` installs a pre-push hook that runs `check-unity-versions.sh` in compile-only mode when your push touches Unity-relevant paths. One-time setup:

```bash
tools/install-hooks.sh
```

To bypass for a single push: `git push --no-verify`. Use this when you're pushing docs-only or pure Python changes.

## Pre-commit hook (docs reference)

The same install script wires a pre-commit hook that regenerates `website/docs/reference/` whenever you stage a change under `Server/src/services/{tools,resources,registry}/`. CI fails if you skip this and the committed reference drifts — see `.github/workflows/docs-generate.yml`.

## Stress / load testing

Two scripts under `tools/`:

- `stress_mcp.py` — concurrent MCP tool calls; surfaces middleware contention
- `stress_editor_state.py` — hammers the `editor_state` resource; surfaces serialization hotspots

These are not part of CI; run them when you change transport, middleware, or hot-path serialization.

## What CI actually runs on every PR

| Workflow | Trigger | Duration | What it asserts |
|---|---|---|---|
| `python-tests.yml` | Server, tools, manifest, skills or workflow changes | ~2 min | Server and tooling tests pass, coverage uploaded |
| `unity-tests.yml` | Unity package or test project changes | ~15 min × N versions | EditMode and explicit domain reload tests on selected versions |
| `e2e-bridge.yml` | Bridge, server or harness changes | 40 min job timeout | Smoke and EditMode block on failure. PlayMode is reported separately. |
| `docs-deploy.yml` | `website/**`, `docs/**`, tool/resource registry changes | ~1 min (build) | Docusaurus build succeeds; on push to `beta`, deploys to GitHub Pages |
| `docs-generate.yml` | same triggers as docs-deploy | ~1 min | Reference docs are not stale; decorator count matches MD count |

Skip-equivalent: if the only files you changed are README, governance, or unrelated metadata, only the relevant subset of these fires.

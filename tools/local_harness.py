#!/usr/bin/env python3
"""Local headless test harness for MCP for Unity.

Run from the repository root with the dependencies pinned by Server/uv.lock.
Local runs need an activated Unity Editor. The Python unit tests use doubles
for the editor and transport. CI invokes this entry point in e2e-bridge.yml.

The harness starts an isolated stdio bridge unless --reuse is set. Both paths
verify a fresh ready heartbeat and the live project root before running tests.
Only a harness-owned launch of TestProjects/UnityMCPTests with a Unity test
leg creates a scratch scene. Shared editors, --keep-alive, and other projects
skip scene preparation. Smoke still creates and deletes objects, so use a
disposable project with clean scenes.

Exit-code contract:
    0  All blocking legs passed. PlayMode test failures are reported but
       do not block unless --strict-playmode is set.
    1  A valid report showed a blocking test failure.
    2  Setup, bridge or job tracking failed, a report was missing or
       malformed, or the overall watchdog timed out.
    3  Project does not compile (read_console compile probe OR compile_fatal
       log-grep).
    4  No Unity license / Hub seat (license_fatal log-grep after warm-up grace).
    5  Editor binary/version not found (discovery layer, before any boot; lists
       every searched path).

From the repository root::

    # Run smoke, EditMode and PlayMode. Make PlayMode failures blocking.
    uv run --project Server --locked --extra dev python tools/local_harness.py --strict-playmode

    # Attach to the default test project's existing stdio bridge.
    uv run --project Server --locked --extra dev python tools/local_harness.py --reuse --legs smoke

    # Run the offline harness tests without launching an editor.
    uv run --project Server --locked --extra dev python -m pytest tools/tests/test_local_harness.py
"""

from __future__ import annotations

import argparse
import json
import os
import re
import shutil
import signal
import subprocess
import sys
import tempfile
import threading
import time
import uuid
import xml.etree.ElementTree as ET
from dataclasses import dataclass, field
from datetime import datetime
from pathlib import Path, PurePath, PurePosixPath, PureWindowsPath
from typing import Any, Callable, Literal

# ---------------------------------------------------------------------------
# Repo geometry. This file lives at <repo>/tools/local_harness.py, so the repo
# root is parents[1] and Server/src is <repo>/Server/src. We compute these once
# but only mutate sys.path lazily inside the live functions (see _ensure_src_on_path).
# ---------------------------------------------------------------------------
_THIS = Path(__file__).resolve()
REPO_ROOT = _THIS.parents[1]
SERVER_SRC = REPO_ROOT / "Server" / "src"

DEFAULT_PROJECT_PATH = "TestProjects/UnityMCPTests"
BOOT_METHOD = "MCPForUnity.Editor.McpCiBoot.StartStdioForCi"

# Socket-release delay before any resident re-launch, matching StdioBridgeHost's
# own toWait.Wait(2000) for the #688/#692/#1173 Windows TcpListener leak fix.
SOCKET_RELEASE_MS = 2000

# License-fatal grace: tolerate transient Licensing chatter for this long after
# boot (matches claude-nl-suite.yml fatal_after = boot_start + 120 s).
LICENSE_GRACE_S = 120

# StdioBridgeHost publishes every 500 ms. Allow for slow editor updates while
# rejecting a previous session's status even when its port has been reused.
HEARTBEAT_MAX_AGE_S = 10
SMOKE_REAP_GRACE_S = 0.2

# PlayMode init-timeout (ms). C# default is 15000; 120000 is only a docstring
# recommendation, so the harness passes it explicitly.
DEFAULT_PLAYMODE_INIT_TIMEOUT_MS = 120000


# ===========================================================================
# Dataclasses / exceptions (Unity-free)
# ===========================================================================
@dataclass
class EditorNotFound(Exception):
    """Raised when no Unity editor binary can be resolved.

    Carries the full list of absolute paths probed so main() can print a
    remediation hint and exit 5.
    """

    searched: list[str] = field(default_factory=list)

    def __str__(self) -> str:  # pragma: no cover - trivial
        return "No Unity editor binary found. Searched:\n  " + "\n  ".join(self.searched)


@dataclass
class EditorSpec:
    """A resolved editor binary plus the Unity version it satisfies."""

    binary: str
    version: str


@dataclass
class ReadyInfo:
    """Result of bridge discovery: the port, the instance id, and the status file."""

    port: int
    instance_id: str
    status_file: str


@dataclass
class JUnitCase:
    name: str
    time_s: float = 0.0
    failure: str | None = None
    skipped: bool = False


@dataclass
class JUnitSuite:
    name: str
    cases: list[JUnitCase] = field(default_factory=list)


@dataclass
class LegOutcome:
    """The result of running one leg.

    status is one of: "pass", "fail", "skip", "error".
    blocking marks whether a failure here can raise the top-level exit code.
    exit_code carries a specific severity (1/2/3/4) a failing leg maps to.
    """

    name: str
    status: str
    blocking: bool
    detail: str = ""
    exit_code: int = 0
    junit_suite: JUnitSuite | None = None
    retry_reason: Literal["initialization", "wedge"] | None = None


# ===========================================================================
# Pure helpers: version resolution
# ===========================================================================
def read_project_version(project_path: str | Path) -> str | None:
    """Parse <P>/ProjectSettings/ProjectVersion.txt for the m_EditorVersion line.

    Returns the trimmed token after the colon, or None if the file/line is
    absent or malformed (BOM, garbled). Tolerant: never raises.
    """
    try:
        pv = Path(project_path) / "ProjectSettings" / "ProjectVersion.txt"
        text = pv.read_text(encoding="utf-8-sig", errors="replace")
    except OSError:
        return None
    for raw in text.splitlines():
        line = raw.lstrip("﻿").strip()
        if line.startswith("m_EditorVersion:"):
            token = line.split(":", 1)[1].strip()
            return token or None
    return None


def read_default_version(versions_json: str | Path | None = None) -> str | None:
    """Read defaultVersion from tools/unity-versions.json. Tolerant: returns None
    rather than raising on a missing/garbled file."""
    path = Path(versions_json) if versions_json else (REPO_ROOT / "tools" / "unity-versions.json")
    try:
        data = json.loads(Path(path).read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return None
    val = data.get("defaultVersion")
    return val if isinstance(val, str) and val else None


def resolve_version(project_path: str | Path, versions_json: str | Path | None = None) -> str | None:
    """Version precedence: ProjectVersion.txt, else unity-versions.json defaultVersion."""
    return read_project_version(project_path) or read_default_version(versions_json)


def parse_version(version: str) -> tuple[int, int, int, str]:
    """Parse '6000.0.75f1' -> (6000, 0, 75, 'f1').

    Tolerant of partial versions; missing numeric parts default to 0 and a
    missing suffix to "". Used for comparison and nearest-patch selection.
    """
    m = re.match(r"^\s*(\d+)(?:\.(\d+))?(?:\.(\d+))?\s*([A-Za-z]\w*)?", version or "")
    if not m:
        return (0, 0, 0, "")
    major = int(m.group(1))
    minor = int(m.group(2)) if m.group(2) else 0
    patch = int(m.group(3)) if m.group(3) else 0
    suffix = m.group(4) or ""
    return (major, minor, patch, suffix)


# ===========================================================================
# Pure helpers: editor binary discovery
# ===========================================================================
def editor_relpath(platform: str | None = None) -> str:
    """Per-OS path of the Unity binary relative to a Hub/<version> directory."""
    plat = platform or sys.platform
    if plat == "darwin":
        return "Unity.app/Contents/MacOS/Unity"
    if plat.startswith("win"):
        return "Editor/Unity.exe"
    return "Editor/Unity"  # linux + everything else


def _pure_path(platform: str) -> type[PurePath]:
    """Path flavour for the *target* platform, not the host.

    Discovery is parameterised by platform so it can be unit-tested for every OS
    from any OS. `Path` would silently use the host's separator, which turns
    "/home/dev/Unity" into "\\home\\dev\\Unity" when the tests run on Windows.
    """
    return PureWindowsPath if platform.startswith("win") else PurePosixPath


def hub_roots(platform: str | None = None, environ: dict[str, str] | None = None) -> list[str]:
    """Per-OS Hub Editor install roots (the directory that holds <version>/ dirs).

    Mirrors check-unity-versions.{sh,ps1}. On Windows, both ProgramFiles roots
    are iterated.
    """
    plat = platform or sys.platform
    env = environ if environ is not None else os.environ
    home = env.get("HOME") or env.get("USERPROFILE") or str(Path.home())
    P = _pure_path(plat)
    if plat == "darwin":
        return ["/Applications/Unity/Hub/Editor"]
    if plat.startswith("win"):
        roots: list[str] = []
        for var in ("ProgramFiles", "ProgramFiles(x86)"):
            base = env.get(var)
            if base:
                roots.append(str(P(base) / "Unity" / "Hub" / "Editor"))
        if not roots:
            roots.append(r"C:\Program Files\Unity\Hub\Editor")
        return roots
    # linux + everything else
    return [str(P(home) / "Unity" / "Hub" / "Editor")]


def read_secondary_install_path(platform: str | None = None,
                                environ: dict[str, str] | None = None,
                                read_text: Callable[[str], str] | None = None) -> str | None:
    """Read Hub's secondaryInstallPath JSON-encoded string.

    macOS: ~/Library/Application Support/UnityHub/secondaryInstallPath.json
    Windows: %APPDATA%/UnityHub/secondaryInstallPath.json
    Linux: ~/.config/UnityHub/secondaryInstallPath.json

    Tolerates a missing file, "" or a non-string payload (returns None).
    """
    plat = platform or sys.platform
    env = environ if environ is not None else os.environ
    home = env.get("HOME") or env.get("USERPROFILE") or str(Path.home())
    P = _pure_path(plat)
    if plat == "darwin":
        cfg = P(home) / "Library" / "Application Support" / "UnityHub" / "secondaryInstallPath.json"
    elif plat.startswith("win"):
        appdata = env.get("APPDATA") or str(P(home) / "AppData" / "Roaming")
        cfg = P(appdata) / "UnityHub" / "secondaryInstallPath.json"
    else:
        xdg = env.get("XDG_CONFIG_HOME") or str(P(home) / ".config")
        cfg = P(xdg) / "UnityHub" / "secondaryInstallPath.json"

    reader = read_text or (lambda p: Path(p).read_text(encoding="utf-8"))
    try:
        raw = reader(str(cfg))
    except OSError:
        return None
    try:
        val = json.loads(raw)
    except ValueError:
        # The file may store a bare path string without JSON quoting.
        val = raw.strip()
    if isinstance(val, str) and val.strip():
        return val.strip()
    return None


def candidate_editor_paths(version: str,
                           explicit_editor: str | None = None,
                           platform: str | None = None,
                           environ: dict[str, str] | None = None,
                           read_text: Callable[[str], str] | None = None) -> list[str]:
    """Ordered candidate editor binary paths for a resolved version.

    Precedence:
      1. --editor (explicit_editor)
      2. $UNITY_EDITOR
      3. Per-OS Hub layout for <version>
      4. Hub secondaryInstallPath root, searched for <version>
    Nearest-patch fallback (precedence 5) is NOT enumerated here — it is handled
    by discover_editor(), which needs to inspect the filesystem.
    """
    plat = platform or sys.platform
    env = environ if environ is not None else os.environ
    relpath = editor_relpath(plat)
    P = _pure_path(plat)
    out: list[str] = []

    if explicit_editor:
        out.append(explicit_editor)

    env_editor = env.get("UNITY_EDITOR")
    if env_editor:
        out.append(env_editor)

    for root in hub_roots(plat, env):
        out.append(str(P(root) / version / relpath))

    sec = read_secondary_install_path(plat, env, read_text)
    if sec:
        out.append(str(P(sec) / version / relpath))

    return out


def _default_exists(path: str) -> bool:
    return os.path.exists(path)


def _default_is_exec(path: str) -> bool:
    # On Windows the +x bit is meaningless; existence is enough.
    if sys.platform.startswith("win"):
        return os.path.isfile(path)
    return os.path.isfile(path) and os.access(path, os.X_OK)


def discover_editor(version: str,
                    explicit_editor: str | None = None,
                    platform: str | None = None,
                    environ: dict[str, str] | None = None,
                    exists: Callable[[str], bool] | None = None,
                    is_exec: Callable[[str], bool] | None = None,
                    list_dir: Callable[[str], list[str]] | None = None,
                    read_text: Callable[[str], str] | None = None) -> EditorSpec:
    """Resolve a Unity editor binary for the requested version.

    First existing + executable candidate wins (precedence 1-4 from
    candidate_editor_paths). If none match, fall back to the nearest patch
    *restricted to the same major.minor*: enumerate installed <version> dirs
    under every Hub/secondary root, keep only those whose (major, minor) equals
    the target's, pick the max by (patch, suffix). Never cross major.minor.

    Filesystem access is injectable (exists / is_exec / list_dir / read_text)
    so the whole function is hermetically unit-testable.

    Raises EditorNotFound(searched=[...]) carrying every absolute path probed.
    """
    plat = platform or sys.platform
    env = environ if environ is not None else os.environ
    _exists = exists or _default_exists
    _is_exec = is_exec or _default_is_exec
    _listdir = list_dir or (lambda d: os.listdir(d) if os.path.isdir(d) else [])
    relpath = editor_relpath(plat)
    searched: list[str] = []

    # Precedence 1-4: direct candidates.
    for cand in candidate_editor_paths(version, explicit_editor, plat, env, read_text):
        searched.append(cand)
        if _exists(cand) and _is_exec(cand):
            return EditorSpec(binary=cand, version=version)

    # Precedence 5: nearest-patch fallback, same major.minor only.
    target = parse_version(version)
    roots = list(hub_roots(plat, env))
    sec = read_secondary_install_path(plat, env, read_text)
    if sec:
        roots.append(sec)

    best: tuple[tuple[int, str], str, str] | None = None  # ((patch, suffix), binary, dir_version)
    for root in roots:
        try:
            entries = _listdir(root)
        except OSError:
            continue
        for name in entries:
            pv = parse_version(name)
            if (pv[0], pv[1]) != (target[0], target[1]):
                continue
            binary = str(_pure_path(plat)(root) / name / relpath)
            searched.append(binary)
            if not (_exists(binary) and _is_exec(binary)):
                continue
            key = (pv[2], pv[3])
            if best is None or key > best[0]:
                best = (key, binary, name)

    if best is not None:
        return EditorSpec(binary=best[1], version=best[2])

    raise EditorNotFound(searched=searched)


# ===========================================================================
# Pure helpers: status-file discovery
# ===========================================================================
def instance_id_from_status(status_file: str | Path, data: dict[str, Any] | None = None) -> str:
    """Derive the <name>@<hash> instance id from a status file path + payload.

    hash = the filename segment between 'unity-mcp-status-' and '.json'
    (= sha1(Application.dataPath)[:8]). Use the matching file rather than
    recomputing the hash so the harness is robust to /Users vs /private/var
    symlink canonicalization. name = project root folder name, derived from the
    status payload's project_path (strip trailing /Assets) when available, else
    project_name, else "Unknown" — mirroring the C# project_name derivation.
    """
    fname = os.path.basename(str(status_file))
    h = fname
    if h.startswith("unity-mcp-status-"):
        h = h[len("unity-mcp-status-"):]
    if h.endswith(".json"):
        h = h[: -len(".json")]

    name = "Unknown"
    if data:
        project_path = data.get("project_path")
        if isinstance(project_path, str) and project_path:
            p = project_path.rstrip("/\\")
            if os.path.basename(p).lower() == "assets":
                p = p[:-6].rstrip("/\\")
            base = os.path.basename(p)
            if base:
                name = base
        if name == "Unknown":
            pn = data.get("project_name")
            if isinstance(pn, str) and pn:
                name = pn
    return f"{name}@{h}"


def port_from_status(data: dict[str, Any] | None) -> int | None:
    """Extract unity_port from a status payload, or None."""
    if not isinstance(data, dict):
        return None
    port = data.get("unity_port")
    return port if type(port) is int and 0 < port <= 65535 else None


# ===========================================================================
# Pure helpers: log classification + redaction
# ===========================================================================
_LICENSE_RE = re.compile(
    r"No valid Unity"
    r"|License is not active"
    r"|cannot load ULF"
    r"|Signature element not found"
    r"|Token not found"
    r"|0 entitlement"
    r"|Entitlement.*(failed|denied)"
    r"|License (activation|return|renewal).*(failed|expired|denied)",
    re.IGNORECASE,
)
_COMPILE_RE = re.compile(
    r"error CS\d|Scripts have compiler errors|Compilation failed",
    re.IGNORECASE,
)
_READY_RE = re.compile(
    r"(Bridge|MCP(For)?Unity|AutoConnect).*(listening|ready|started|port|bound)",
    re.IGNORECASE,
)
_REDACT_RE = re.compile(
    r"(?im)^.*\b(?:e-?mail|serial|license|licensing|password|token|username)\b.*$"
)
_EMAIL_RE = re.compile(r"[^\s@]+@[^\s@]+\.[^\s@]+")
_CS_ERROR_RE = re.compile(r"error CS\d")


def redact(text: str) -> str:
    """Omit credential-related lines, including values separated from their labels."""
    return _EMAIL_RE.sub("[REDACTED]", _REDACT_RE.sub("[REDACTED]", text or ""))


def classify_log(text: str, license_grace_elapsed: bool = True) -> str:
    """Classify an editor log tail.

    Returns one of: "license_fatal", "compile_fatal", "ready_ok", "none".
    Order: license > compile > ready > none. The license gate is suppressed
    until license_grace_elapsed is True (the caller passes whether
    boot_start + LICENSE_GRACE_S has passed) to tolerate transient
    Licensing::... chatter during warm-up.
    """
    if not text:
        return "none"
    if license_grace_elapsed and _LICENSE_RE.search(text):
        return "license_fatal"
    if _COMPILE_RE.search(text):
        return "compile_fatal"
    if _READY_RE.search(text):
        return "ready_ok"
    return "none"


# ===========================================================================
# Pure helpers: bridge_smoke-shaped response handling (mirrors bridge_smoke.py)
# ===========================================================================
def _ok(resp: Any) -> bool:
    """True when Unity reports success, tolerant of both response shapes."""
    if not isinstance(resp, dict):
        return False
    return resp.get("success") is True or resp.get("status") == "success"


def _result(resp: Any) -> dict:
    """Extract the payload dict from either response shape."""
    if isinstance(resp, dict):
        inner = resp.get("result")
        if isinstance(inner, dict):
            return inner
        if isinstance(inner, str):
            return {"message": inner}
        return resp
    return {}


def _message(resp: Any) -> str:
    """Best-effort human-readable message from a response."""
    if not isinstance(resp, dict):
        return repr(resp)
    return (
        str(resp.get("message"))
        if resp.get("message")
        else str(resp.get("error"))
        if resp.get("error")
        else str(_result(resp).get("message"))
        if _result(resp).get("message")
        else ""
    )


def _dig(resp: Any, key: str) -> Any:
    """Return the first value found for ``key`` anywhere in a nested response.

    Tolerates the transport wrapping the C# payload under result/data so contract
    checks depend on the field, not the exact envelope shape.
    """
    stack: list[Any] = [resp]
    while stack:
        cur = stack.pop()
        if isinstance(cur, dict):
            if key in cur:
                return cur[key]
            stack.extend(cur.values())
        elif isinstance(cur, list):
            stack.extend(cur)
    return None


# ===========================================================================
# Pure helpers: JUnit merge + exit aggregation
# ===========================================================================
def _xml_text(value: str) -> str:
    # ElementTree escapes markup but allows control characters forbidden by XML 1.0.
    return re.sub(r"[\x00-\x08\x0b\x0c\x0e-\x1f\ud800-\udfff\ufffe\uffff]", "\ufffd", value)


def merge_junit(suites: list[JUnitSuite]) -> ET.ElementTree:
    """Merge JUnitSuites into a single <testsuites> ElementTree."""
    root = ET.Element("testsuites")
    total_tests = total_failures = total_skipped = 0
    total_time = 0.0
    for suite in suites:
        if suite is None:
            continue
        s_failures = sum(1 for c in suite.cases if c.failure is not None)
        s_skipped = sum(1 for c in suite.cases if c.skipped)
        s_time = sum(c.time_s for c in suite.cases)
        total_tests += len(suite.cases)
        total_failures += s_failures
        total_skipped += s_skipped
        total_time += s_time
        suite_el = ET.SubElement(
            root,
            "testsuite",
            {
                "name": suite.name,
                "tests": str(len(suite.cases)),
                "failures": str(s_failures),
                "skipped": str(s_skipped),
                "time": f"{s_time:.3f}",
            },
        )
        for case in suite.cases:
            case_el = ET.SubElement(
                suite_el,
                "testcase",
                {"name": _xml_text(case.name), "classname": suite.name, "time": f"{case.time_s:.3f}"},
            )
            if case.skipped:
                ET.SubElement(case_el, "skipped")
            if case.failure is not None:
                failure = _xml_text(case.failure)
                fail_el = ET.SubElement(case_el, "failure", {"message": failure[:200]})
                fail_el.text = failure
    root.set("tests", str(total_tests))
    root.set("failures", str(total_failures))
    root.set("skipped", str(total_skipped))
    root.set("time", f"{total_time:.3f}")
    return ET.ElementTree(root)


def aggregate_exit(outcomes: list[LegOutcome]) -> int:
    """Top-level exit code = max-severity by precedence 5 > 4 > 3 > 2 > 1 > 0.

    Infrastructure errors always block and take precedence over test failures.
    Only a valid PlayMode test failure can be non-blocking.
    """
    code = 0
    precedence = {5: 5, 4: 4, 3: 3, 2: 2, 1: 1, 0: 0}
    best_rank = -1
    for o in outcomes:
        if o.status not in ("fail", "error"):
            continue
        if not o.blocking:
            continue
        c = o.exit_code if o.exit_code else 1
        rank = precedence.get(c, 0)
        if rank > best_rank:
            best_rank = rank
            code = c
    return code


# ===========================================================================
# Argument parser (pure, importable, Unity-free)
# ===========================================================================
def build_arg_parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(
        prog="local_harness.py",
        description="Run Unity bridge smoke, EditMode and PlayMode tests and write JUnit reports.",
        epilog=("Use a disposable project. Smoke creates and deletes objects.\n"
                "Only owned test-project runs with EditMode or PlayMode prepare a scratch scene."),
        formatter_class=argparse.RawDescriptionHelpFormatter,
    )
    p.add_argument(
        "--legs",
        default="smoke,editmode,playmode",
        help="Comma list of legs to run (subset of smoke,editmode,playmode).",
    )
    p.add_argument(
        "--project-path",
        default=DEFAULT_PROJECT_PATH,
        help="Project to launch or verify for --reuse (repo-relative or absolute). Default: TestProjects/UnityMCPTests.",
    )
    p.add_argument("--editor", default=None, help="Explicit Unity binary (discovery precedence 1).")
    p.add_argument("--unity-version", default=None, help="Override the resolved Unity version.")
    p.add_argument("--ci", action="store_true", help="Use DockerLauncher + repo .unity-mcp status dir; implies --no-warmup semantics.")
    p.add_argument("--status-dir", default=None, help="Bridge registry. Defaults to a new temporary directory, ~/.unity-mcp for --reuse, or .unity-mcp for --ci.")
    p.add_argument("--reuse", action="store_true", help="Attach to a verified stdio bridge for the selected project. Leave the editor running.")
    p.add_argument("--keep-alive", action="store_true", help="Leave the editor running and print the registry directory for --reuse.")
    p.add_argument("--no-warmup", action="store_true", help="Skip the warm-up phase.")
    p.add_argument("--strict-playmode", action="store_true", help="Promote a PlayMode failure to a blocking failure (exit 1).")
    p.add_argument(
        "--junit",
        default="reports/junit-e2e-bridge.xml",
        help="Smoke JUnit path, relative to the repository root or absolute. Default: reports/junit-e2e-bridge.xml.",
    )
    p.add_argument("--reports", default=None, help="Directory for merged JUnit, Unity test reports and diagnostics. Defaults to the parent of --junit.")
    p.add_argument("--boot-timeout", type=int, default=900, help="Warm-up import timeout in seconds.")
    p.add_argument("--bridge-wait", type=int, default=600, help="Bridge-ready budget (s).")
    p.add_argument(
        "--playmode-init-timeout",
        type=int,
        default=DEFAULT_PLAYMODE_INIT_TIMEOUT_MS,
        help="initTimeout (ms) passed verbatim to PlayMode run_tests.",
    )
    p.add_argument("--overall-timeout", type=int, default=2400, help="Wall-clock watchdog (s); on expiry kill owned PID, exit 2.")
    p.add_argument("--max-retries", type=int, default=8, help="Reload retries per wire command.")
    p.add_argument("--retry-ms", type=int, default=250, help="Reload retry delay (ms).")
    p.add_argument("--editor-arg", action="append", default=[], dest="editor_args", help="Extra editor argument (repeatable). Use --editor-arg=-flag for a leading dash.")
    return p


# Task-prose aliases for the canonical pure helpers (design spec §13 uses
# discover_editor / resolve_version / classify_log / aggregate_exit; the harness
# task wording uses these descriptive names). Both are importable + Unity-free.
resolve_editor_binary = discover_editor
resolve_unity_version = resolve_version
classify_editor_log = classify_log
aggregate_exit_code = aggregate_exit


ALLOWED_LEGS = ("smoke", "editmode", "playmode")


def parse_legs(legs: str) -> list[str]:
    """Normalize the --legs CSV into an ordered, de-duplicated list.

    Lenient by design -- unknown values are dropped (see test_drops_unknown_legs).
    The CLI entry point (main) validates raw input against ALLOWED_LEGS and
    rejects unknown values before calling this; keep this a pure normalizer.
    """
    seen: set[str] = set()
    out: list[str] = []
    for part in (legs or "").split(","):
        leg = part.strip().lower()
        if leg and leg in ALLOWED_LEGS and leg not in seen:
            seen.add(leg)
            out.append(leg)
    return out


# ===========================================================================
# Launcher seam (local vs docker). Inlined here so the harness is a single,
# self-contained, runnable file. Arg-builders are pure string assemblers.
# ===========================================================================
@dataclass
class Handle:
    """A live editor handle. Exactly one of (proc, container) is meaningful."""

    proc: Any = None  # subprocess.Popen for LocalLauncher
    container: str | None = None  # container name for DockerLauncher
    log_path: str | None = None
    pid: int | None = None


class LocalLauncher:
    """Boots a native Hub editor via detached Popen; PID-based liveness."""

    def __init__(self, args: argparse.Namespace):
        self.args = args

    def resolve_editor(self, project_path: Path) -> EditorSpec:
        version = self.args.unity_version or resolve_version(project_path)
        if not version:
            raise EditorNotFound(searched=[])
        return discover_editor(version, explicit_editor=self.args.editor)

    @staticmethod
    def warmup_argv(editor: str, project_path: Path, log_path: Path) -> list[str]:
        return [
            editor, "-batchmode", "-nographics", "-quit",
            "-projectPath", str(project_path),
            "-logFile", str(log_path),
        ]

    @staticmethod
    def resident_argv(editor: str, project_path: Path, log_path: Path,
                      extra_editor_args: list[str]) -> list[str]:
        return [
            editor, "-batchmode", "-nographics",
            "-projectPath", str(project_path),
            "-logFile", str(log_path),
            *list(extra_editor_args or []),
            "-executeMethod", BOOT_METHOD,
        ]

    @staticmethod
    def resident_env(base_env: dict[str, str], status_dir: Path) -> dict[str, str]:
        env = dict(base_env)
        env["UNITY_MCP_ALLOW_BATCH"] = "1"
        env["UNITY_MCP_STATUS_DIR"] = str(status_dir)
        return env

    def warmup(self, editor: str, project_path: Path, log_path: Path, timeout_s: int) -> int:
        argv = self.warmup_argv(editor, project_path, log_path)
        proc = subprocess.Popen(argv)
        try:
            return proc.wait(timeout=timeout_s)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait()
            return -1

    def launch(self, editor: str, project_path: Path, status_dir: Path, log_path: Path,
               extra_editor_args: list[str]) -> Handle:
        argv = self.resident_argv(editor, project_path, log_path, extra_editor_args)
        env = self.resident_env(os.environ, status_dir)
        kwargs: dict[str, Any] = {"env": env}
        if hasattr(os, "setsid"):
            kwargs["start_new_session"] = True
        elif sys.platform.startswith("win"):
            kwargs["creationflags"] = getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0)
        proc = subprocess.Popen(argv, **kwargs)
        return Handle(proc=proc, log_path=str(log_path), pid=proc.pid)

    def is_alive(self, handle: Handle) -> bool:
        if handle.proc is not None:
            return handle.proc.poll() is None
        if handle.pid is None:
            return False
        try:
            os.kill(handle.pid, 0)
            return True
        except OSError:
            return False

    def tail_log(self, handle: Handle, n: int) -> str:
        if not handle.log_path:
            return ""
        try:
            with open(handle.log_path, "r", encoding="utf-8", errors="replace") as f:
                return "".join(f.readlines()[-n:])
        except OSError:
            return ""

    def teardown(self, handle: Handle, grace_s: float = 10.0) -> None:
        proc = handle.proc
        pid = handle.pid
        try:
            if proc is not None:
                proc.terminate()
                try:
                    proc.wait(timeout=grace_s)
                    return
                except subprocess.TimeoutExpired:
                    proc.kill()
                    proc.wait()
                    return
            if pid is not None:
                os.kill(pid, signal.SIGTERM)
                deadline = time.time() + grace_s
                while time.time() < deadline:
                    try:
                        os.kill(pid, 0)
                    except ProcessLookupError:
                        return
                    time.sleep(0.2)
                os.kill(pid, signal.SIGKILL)
        except ProcessLookupError:
            pass


class DockerLauncher:
    """Reproduces e2e-bridge.yml's docker run exactly; docker-based liveness."""

    def __init__(self, args: argparse.Namespace):
        self.args = args
        self.container = f"unity-mcp-{uuid.uuid4().hex}"

    def resolve_editor(self, project_path: Path) -> EditorSpec:
        # CI short-circuits to the fixed image entrypoint; never touches Hub.
        return EditorSpec(binary="/opt/unity/Editor/Unity", version=self.args.unity_version or "docker")

    @staticmethod
    def docker_run_argv(image: str, workspace: Path, project_path: Path, status_dir: Path,
                        log_path: str, extra_editor_args: list[str],
                        container: str = "unity-mcp",
                        runner_temp: str | None = None) -> list[str]:
        # When RUNNER_TEMP is present (GitHub Actions), mount the same license /
        # config / cache volumes the warm-up + activation steps populated so the
        # resident bridge container sees the staged ULF/EBL seat. Locally these
        # mounts are simply omitted.
        license_mounts: list[str] = []
        if runner_temp:
            rt = str(runner_temp)
            license_mounts = [
                "-v", f"{rt}/unity-config:/root/.config/unity3d",
                "-v", f"{rt}/unity-local:/root/.local/share/unity3d",
                "-v", f"{rt}/unity-cache:/root/.cache/unity3d",
                "-v", f"{rt}/unity-machine-id:/etc/machine-id:ro",
            ]
        return [
            "docker", "run", "-d", "--name", container, "--network", "host",
            "-e", "HOME=/root",
            "-e", "UNITY_MCP_ALLOW_BATCH=1",
            "-e", f"UNITY_MCP_STATUS_DIR={status_dir}",
            "-e", "UNITY_MCP_BIND_HOST=127.0.0.1",
            "-v", f"{workspace}:{workspace}", "-w", str(workspace),
            *license_mounts,
            image,
            "/opt/unity/Editor/Unity", "-batchmode", "-nographics",
            "-logFile", log_path,
            "-projectPath", str(project_path),
            *list(extra_editor_args or []),
            "-executeMethod", BOOT_METHOD,
        ]

    def warmup(self, editor: str, project_path: Path, log_path: Path, timeout_s: int) -> int:
        return 0  # no-op in CI (YAML already warmed up)

    def launch(self, editor: str, project_path: Path, status_dir: Path, log_path: Path,
               extra_editor_args: list[str]) -> Handle:
        image = os.environ.get("UNITY_IMAGE", "")
        workspace = Path(os.environ.get("GITHUB_WORKSPACE", str(REPO_ROOT)))
        runner_temp = os.environ.get("RUNNER_TEMP")
        container_log = "/root/.config/unity3d/Editor.log"
        argv = self.docker_run_argv(image, workspace, project_path, status_dir,
                                     container_log, extra_editor_args, self.container,
                                     runner_temp)
        subprocess.run(argv, check=True)
        return Handle(container=self.container, log_path=container_log)

    def is_alive(self, handle: Handle) -> bool:
        try:
            out = subprocess.run(
                ["docker", "inspect", "-f", "{{.State.Status}}", handle.container],
                capture_output=True, text=True, check=False,
            )
            return out.stdout.strip() == "running"
        except OSError:
            return False

    def tail_log(self, handle: Handle, n: int) -> str:
        container = handle.container or self.container
        try:
            # Unity uses -logFile, so its diagnostics are not on Docker stdout.
            if handle.log_path:
                file_log = subprocess.run(
                    ["docker", "exec", container, "tail", "-n", str(n), handle.log_path],
                    capture_output=True, text=True, encoding="utf-8", errors="replace",
                    check=False, timeout=10,
                )
                if file_log.returncode == 0:
                    return file_log.stdout or ""
            out = subprocess.run(
                ["docker", "logs", "--tail", str(n), container],
                capture_output=True, text=True, encoding="utf-8", errors="replace",
                check=False, timeout=10,
            )
            return (out.stdout or "") + (out.stderr or "")
        except (OSError, subprocess.TimeoutExpired):
            return ""

    def teardown(self, handle: Handle, grace_s: float = 10.0) -> bool:
        if handle.container != self.container:
            return False
        removed = subprocess.run(["docker", "rm", "-f", handle.container],
                                 stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                                 check=False, timeout=grace_s)
        return removed.returncode == 0


def make_launcher(args: argparse.Namespace):
    return DockerLauncher(args) if args.ci else LocalLauncher(args)


# ===========================================================================
# Live functions (Unity-touching; guarded under main()).
# ===========================================================================
def _ensure_src_on_path() -> None:
    """Prepend <repo>/Server/src to sys.path (mirrors bridge_smoke.py)."""
    src = str(SERVER_SRC)
    if SERVER_SRC.is_dir() and src not in sys.path:
        sys.path.insert(0, src)


def _read_status(status_file: str) -> dict[str, Any] | None:
    try:
        with open(status_file, "r", encoding="utf-8") as f:
            return json.load(f)
    except (OSError, ValueError):
        return None


def _live_project_matches(port: int, project_path: Path, status_file: Path) -> bool:
    """An old status file may point at a port now owned by a different editor."""
    _ensure_src_on_path()
    from transport.legacy.unity_connection import UnityConnection

    # Probe the advertised port directly, without falling back to another instance.
    conn = UnityConnection(host="127.0.0.1", port=port, status_file=status_file)
    try:
        response = conn.send_command("get_project_info", {}, max_attempts=0,
                                     deadline=time.monotonic() + 3)
        root = _dig(response, "projectRoot")
        return _ok(response) and isinstance(root, str) and bool(root) and Path(root).resolve() == project_path
    except (OSError, ValueError, RuntimeError):
        return False
    finally:
        conn.disconnect()


def _ready_for_project(status_dir: Path, project_path: Path, launched_at: float = 0) -> ReadyInfo | None:
    """Select a recent ready heartbeat for this project, then verify the live owner."""
    project_path = project_path.resolve()
    now = time.time()
    for path in status_dir.glob("unity-mcp-status-*.json"):
        data = _read_status(str(path))
        port = port_from_status(data)
        if not port or data.get("reason") != "ready" or data.get("reloading") is not False:
            continue
        assets = data.get("project_path")
        stamp = data.get("last_heartbeat")
        if not isinstance(assets, str) or not isinstance(stamp, str):
            continue
        try:
            if Path(assets).resolve() != project_path / "Assets":
                continue
            # C# round-trip timestamps have seven fractional digits. Python 3.10
            # fromisoformat only accepts three or six, and needs an explicit offset.
            stamp = re.sub(r"(\.\d{6})\d+", r"\1", stamp)
            heartbeat = datetime.fromisoformat(stamp.replace("Z", "+00:00"))
            if heartbeat.tzinfo is None:
                continue
            updated = heartbeat.timestamp()
        except (OSError, ValueError, OverflowError, RuntimeError):
            continue
        if updated < max(launched_at, now - HEARTBEAT_MAX_AGE_S) or updated > now + HEARTBEAT_MAX_AGE_S:
            continue
        if _live_project_matches(port, project_path, path):
            return ReadyInfo(port, instance_id_from_status(path, data), str(path))
    return None


def wait_for_ready(launcher, handle: Handle, status_dir: Path, bridge_wait_s: int,
                   boot_start: float, deadline: float, project_path: Path) -> ReadyInfo:
    """Poll for a verified project heartbeat up to bridge_wait_s.

    Liveness (launcher.is_alive) is the authoritative death signal: a slow-but-
    healthy cold boot may show zero discoverable instances for a while, which is
    tolerated. On editor death, classify the log tail -> raise SystemExit with
    the mapped exit code (4 license / 3 compile / else 2). On overall watchdog
    expiry -> SystemExit(2).
    """
    wait_deadline = time.time() + bridge_wait_s
    while True:
        now = time.time()
        if now > deadline:
            _redacted_tail(launcher, handle)
            raise SystemExit(2)
        if now > wait_deadline:
            print("::error:: bridge not ready before --bridge-wait deadline")
            _redacted_tail(launcher, handle)
            raise SystemExit(2)

        if not launcher.is_alive(handle):
            grace_elapsed = (now - boot_start) >= LICENSE_GRACE_S
            tail = launcher.tail_log(handle, 200)
            kind = classify_log(tail, license_grace_elapsed=grace_elapsed)
            print("::error:: editor process died during bridge wait")
            print(redact(tail))
            if kind == "license_fatal":
                raise SystemExit(4)
            if kind == "compile_fatal":
                raise SystemExit(3)
            raise SystemExit(2)

        ready = _ready_for_project(status_dir, project_path, boot_start)
        if ready:
            return ready

        time.sleep(2)


def _redacted_tail(launcher, handle: Handle, n: int = 200) -> None:
    tail = launcher.tail_log(handle, n)
    if tail:
        print(redact(tail))


def preserve_editor_diagnostics(launcher, handle: Handle, reports_dir: Path, stage: str) -> None:
    """Keep a sanitized snapshot before a retry or teardown removes the Editor log."""
    tail = redact(launcher.tail_log(handle, 200))
    if not tail:
        return
    print(f"== Unity Editor diagnostics: {stage} ==", flush=True)
    print(tail, flush=True)
    try:
        reports_dir.mkdir(parents=True, exist_ok=True)
        (reports_dir / f"unity-editor-{stage}.log").write_text(tail, encoding="utf-8")
    except OSError:
        print("::warning::Unable to save the Unity Editor diagnostic snapshot.", flush=True)


def _console_entries(resp: Any) -> list[Any]:
    """Pull read_console log entries out of either envelope shape.

    Non-paging read_console returns the entries as a BARE LIST under "data"
    (ReadConsole.HandleCommand -> SuccessResponse(message, entries)); paging
    returns them under data.items. Either may sit under a top-level "result".
    """
    body = _dig(resp, "data")
    if isinstance(body, list):
        return body
    if isinstance(body, dict) and isinstance(body.get("items"), list):
        return body["items"]
    dug = _dig(resp, "items")
    if isinstance(dug, list):
        return dug
    raw = resp.get("result") if isinstance(resp, dict) else None
    if isinstance(raw, list):
        return raw
    return []


def compile_probe(instance_id: str, max_retries: int, retry_ms: int, send=None) -> bool:
    """Run a read-only read_console probe before any UTF leg.

    Returns True if the project compiles (no `error CS\\d`), False if a compile
    error is detected. Driving raw run_tests bypasses the Python preflight()
    that would otherwise hang on a non-compiling project, so this probe guards
    the UTF legs explicitly. ``send`` is an injection seam for tests; in
    production it defaults to the real bridge wire.
    """
    if send is None:
        _ensure_src_on_path()
        from transport.legacy.unity_connection import send_command_with_retry as send

    try:
        resp = send(
            "read_console",
            {"action": "get", "types": ["error"], "count": "200", "include_stacktrace": False},
            instance_id=instance_id,
            max_retries=max_retries,
            retry_ms=retry_ms,
            retry_on_reload=True,
        )
    except Exception:
        # A timed-out / errored probe is inconclusive; do not block the UTF legs.
        return True
    if not _ok(resp):
        # An errored probe is inconclusive; do not block on it.
        return True

    entries = _console_entries(resp)
    for e in entries:
        if isinstance(e, dict):
            msg = str(e.get("message") or "")
        elif isinstance(e, str):
            msg = e
        else:
            msg = ""
        if _CS_ERROR_RE.search(msg):
            return False
    return True


def _failed_leg(name: str, case: str, detail: str, code: int) -> LegOutcome:
    suite = JUnitSuite(name, [JUnitCase(f"{name}.{case}", failure=detail)])
    return LegOutcome(name, "fail" if code == 1 else "error", True, detail, code, suite)


def run_smoke_leg(instance_id: str, junit_path: Path, max_retries: int, retry_ms: int,
                  deadline: float | None = None, python_exe: str | None = None) -> LegOutcome:
    """Run bridge_smoke.py as a subprocess; honor its 0/1/2 exit contract.

    Bounded by the overall deadline so a wedged smoke run cannot outlive the
    --overall-timeout budget (the watchdog is the hard backstop; passing a
    timeout here reaps the child cleanly first). retry_ms is threaded through so
    all three legs share the configured reload-retry delay.
    """
    smoke = REPO_ROOT / "Server" / "tests" / "e2e" / "bridge_smoke.py"
    py = python_exe or sys.executable
    # Always use a new file. A crashed smoke process may leave no report, or
    # the previous run's passing report could mask a failure on this run.
    with tempfile.TemporaryDirectory(prefix="unity-mcp-smoke-") as tmp:
        report = Path(tmp) / junit_path.name
        argv = [py, str(smoke), "--instance", instance_id, "--junit", str(report),
                "--max-retries", str(max_retries), "--retry-ms", str(retry_ms)]
        # Leave time for subprocess.run to kill and reap the child before os._exit.
        timeout = deadline - time.time() - SMOKE_REAP_GRACE_S if deadline is not None else None
        if timeout is not None and timeout <= 0:
            return _failed_leg("smoke", "timeout", "bridge smoke timed out (overall budget)", 2)
        try:
            rc = subprocess.run(argv, check=False, timeout=timeout).returncode
        except subprocess.TimeoutExpired:
            return _failed_leg("smoke", "timeout", "bridge smoke timed out (overall budget)", 2)
        if rc not in (0, 1):
            return _failed_leg("smoke", "bridge", f"bridge smoke unavailable (exit {rc})", 2)

        suite = JUnitSuite("smoke")
        try:
            root = ET.parse(report).getroot()
            if root.tag not in {"testsuite", "testsuites"}:
                raise ValueError("invalid smoke report root")
            for group in root.iter():
                if group.tag != "testsuite" and group.find("testcase") is not None:
                    raise ValueError("smoke case outside a test suite")
                if group.tag != "testcase" and any(
                    child.tag in {"failure", "error", "skipped"} for child in group
                ):
                    raise ValueError("smoke outcome outside a test case")
                if group.tag not in {"testsuite", "testsuites"}:
                    continue
                if not 0 <= float(group.get("time", "0")) < float("inf"):
                    raise ValueError("invalid smoke suite duration")
                for attr, tag in (("tests", "testcase"), ("failures", "failure"),
                                  ("errors", "error"), ("skipped", "skipped")):
                    if attr in group.attrib and int(group.attrib[attr]) != sum(1 for _ in group.iter(tag)):
                        raise ValueError("inconsistent smoke report totals")
            for row in root.iter("testcase"):
                if any(key in row.attrib for key in ("skipped", "failure", "error", "status", "result")):
                    raise ValueError("smoke outcomes must be child elements")
                failure = row.find("failure")
                if failure is None:
                    failure = row.find("error")
                message = None if failure is None else (failure.text or failure.get("message") or "failed")
                seconds = float(row.get("time", "0"))
                if not 0 <= seconds < float("inf"):
                    raise ValueError("invalid smoke duration")
                suite.cases.append(JUnitCase(row.attrib["name"], seconds, message,
                                            row.find("skipped") is not None))
        except (OSError, ET.ParseError, LookupError, ValueError):
            return _failed_leg("smoke", "results", f"missing or invalid smoke JUnit (exit {rc})", 2)
    if not any(not case.skipped for case in suite.cases):
        return _failed_leg("smoke", "results", "no smoke cases executed", 2)
    failed = any(case.failure is not None for case in suite.cases)
    if rc == 1 and not failed:
        suite.cases.append(JUnitCase("smoke.exit", failure="smoke exited with code 1"))
    if rc or failed:
        return LegOutcome("smoke", "fail", True, "bridge smoke assertion regression", 1, suite)
    return LegOutcome("smoke", "pass", True, "bridge smoke passed", 0, suite)


def prepare_harness_scene(args: argparse.Namespace, instance_id: str,
                          scratch_scenes: list[Path], *, send=None) -> bool:
    """Create a named scratch scene only in our disposable test project."""
    project = (REPO_ROOT / args.project_path).resolve()
    if args.reuse or args.keep_alive or project != (REPO_ROOT / DEFAULT_PROJECT_PATH).resolve():
        return True
    if send is None:
        _ensure_src_on_path()
        from transport.legacy.unity_connection import send_command_with_retry as send

    options = dict(instance_id=instance_id, max_retries=args.max_retries,
                   retry_ms=args.retry_ms, retry_on_reload=True)
    try:
        current = send("manage_scene", {"action": "get_loaded_scenes"}, **options)
        scenes = _dig(current, "scenes")
        if (not _ok(current) or not isinstance(scenes, list) or not scenes
                or any(not isinstance(scene, dict) or scene.get("isDirty") is not False for scene in scenes)):
            print("::error:: Cannot verify all open scenes are clean. UTF tests were not started.")
            return False
        name = f"__MCPHarness_{uuid.uuid4().hex}"
        scene = project / "Assets" / "Scenes" / f"{name}.unity"
        if os.path.lexists(scene) or os.path.lexists(scene.with_suffix(".unity.meta")):
            print("::error:: Disposable scene path is already in use. UTF tests were not started.")
            return False
        # Unity may save both files before the bridge loses its reply.
        scratch_scenes.append(scene)
        response = send("manage_scene", {"action": "create", "path": "Assets/Scenes", "name": name},
                        **options)
        if _ok(response):
            return True
    except Exception:
        pass
    print("::error:: Could not create the disposable test scene. UTF tests were not started.")
    return False


def _start_utf(send, mode: str, instance_id: str, init_timeout_ms: int | None,
               max_retries: int, retry_ms: int) -> tuple[str | None, dict[str, Any] | Any]:
    """Issue run_tests; return (job_id, raw_start_response). Gates on result.success."""
    params: dict[str, Any] = {"mode": mode, "includeFailedTests": True}
    if init_timeout_ms is not None:
        params["initTimeout"] = init_timeout_ms
    # tests_running back-off: a "tests already running" reply is an ErrorResponse
    # (success:false), so it must be detected BEFORE the _ok() gate, not after.
    for attempt in range(5):
        try:
            start = send("run_tests", params, instance_id=instance_id,
                         max_retries=max_retries, retry_ms=retry_ms, retry_on_reload=True)
        except Exception as exc:
            # A lost reply may mean the job has already started. Do not submit
            # the same write a second time when the transport cannot tell.
            detail = redact(f"{type(exc).__name__}: {exc}")
            if attempt == 4 or "outcome unknown" in detail.lower():
                return None, {"error": detail}
            time.sleep(min(float(retry_ms) / 1000.0 * 2, 2.0))
            continue
        err = None
        if isinstance(start, dict):
            err = start.get("error") or start.get("code") or _dig(start, "error")
        if err == "tests_running":
            back = _dig(start, "retry_after_ms")
            try:
                delay = float(back) if not isinstance(back, bool) else 0
            except (TypeError, ValueError, OverflowError):
                delay = 0
            time.sleep(min(delay / 1000.0, 5.0) if 0 < delay < float("inf") else 1.0)
            continue
        if not _ok(start):
            return None, start
        job_id = _dig(start, "job_id")
        if type(job_id) is int or (isinstance(job_id, str) and job_id.strip()):
            return str(job_id), start
        return None, start
    return None, {"error": "tests_running (exhausted)"}


def _poll_utf(send, job_id: str, instance_id: str, deadline: float,
              max_retries: int, retry_ms: int) -> dict[str, Any] | Any:
    """Poll get_test_job until terminal {succeeded, failed} or deadline.

    Retry reloads and transient disconnects. Return an explicit lookup error
    immediately, or a wedge marker if the deadline expires.
    """
    while time.time() < deadline:
        try:
            # Running jobs have no result payload. Request complete rows for the terminal
            # response so JUnit represents passes as well as failures and ignored tests.
            poll = send("get_test_job", {"job_id": job_id, "includeDetails": True},
                        instance_id=instance_id, max_retries=max_retries, retry_ms=retry_ms,
                        retry_on_reload=True)
        except Exception:
            # Unity blocks its main thread while running tests, so get_test_job can
            # time out mid-run. That is NOT terminal -- keep polling until the editor
            # frees up or the deadline expires (rather than crashing the harness).
            time.sleep(2)
            continue
        # The transport returns MCPResponse for both wire errors and reloads.
        if hasattr(poll, "model_dump"):
            poll = poll.model_dump(exclude_none=True)
        if not isinstance(poll, dict):
            time.sleep(2)
            continue
        reason = _dig(poll, "reason")
        hint = _dig(poll, "hint")
        if reason == "reloading" or hint == "retry":
            time.sleep(2)
            continue
        if poll.get("success") is False or _dig(poll, "status") in ("succeeded", "failed"):
            return poll
        time.sleep(2)
    return {"_wedge": True}


def _outcome_from_terminal(name: str, mode: str, terminal: dict[str, Any] | Any,
                           blocking: bool) -> LegOutcome:
    """Map a terminal get_test_job response into a LegOutcome + JUnit suite."""
    status = _dig(terminal, "status")
    suite = JUnitSuite(name=name)

    # A lookup error is not a test result, even if the envelope carries stale job data.
    if isinstance(terminal, dict) and terminal.get("success") is False:
        return _failed_leg(name, "poll", redact(_message(terminal) or "get_test_job failed"), 2)
    if isinstance(terminal, dict) and terminal.get("_wedge"):
        suite.cases.append(JUnitCase(name=f"{mode}.wedge", failure="no terminal status within budget"))
        return LegOutcome(name, "error", True, "wedge (no terminal status)", 2, suite, "wedge")

    result = _dig(terminal, "result")
    if status in ("succeeded", "failed") and isinstance(result, dict):
        summary = result.get("summary") or {}

        def reject_results(detail: str, *, suite_failure: bool = False) -> LegOutcome:
            suite.cases.append(JUnitCase(name=f"{mode}.results", failure=detail))
            if suite_failure:
                return LegOutcome(name, "fail", blocking, detail, 1, suite)
            return LegOutcome(name, "error", True, detail, 2, suite)

        def duration(payload: dict[str, Any]) -> float:
            seconds = payload.get("durationSeconds", 0.0)
            if type(seconds) not in (int, float) or not 0 <= seconds < float("inf"):
                raise ValueError("invalid Unity test duration")
            return float(seconds)

        try:
            counts = [summary.get(key) for key in ("total", "passed", "failed", "skipped")]
            if any(type(count) is not int for count in counts):
                return reject_results("Unity test summary counts must be integers")
            total, passed, failed, skipped = counts
            if min(total, passed, failed, skipped) < 0 or total != passed + failed + skipped:
                return reject_results("inconsistent Unity test summary counts")
            duration(summary)
            rows = result.get("results")
            if not isinstance(rows, list) or len(rows) != total:
                return reject_results("Unity test result rows do not match the complete summary")
            recorded = {"passed": 0, "failed": 0, "skipped": 0}
            for r in rows:
                if not isinstance(r, dict):
                    return reject_results("invalid Unity test result row")
                rname = str(r.get("fullName") or r.get("name") or f"{mode}.test")
                rtime = duration(r)
                # NUnit ResultState can include a label/site, e.g. Skipped:Ignored.
                state = str(r.get("state") or "").lower().split(":", 1)[0].split("(", 1)[0]
                if state in ("failed", "error"):
                    recorded["failed"] += 1
                    fmsg = str(r.get("message") or "") + "\n" + str(r.get("stackTrace") or "")
                    suite.cases.append(JUnitCase(name=rname, time_s=rtime, failure=fmsg.strip() or "test failed"))
                elif state in ("skipped", "ignored"):
                    recorded["skipped"] += 1
                    suite.cases.append(JUnitCase(name=rname, time_s=rtime, skipped=True))
                elif state == "passed":
                    recorded["passed"] += 1
                    suite.cases.append(JUnitCase(name=rname, time_s=rtime))
                else:
                    return reject_results(f"unsupported Unity test state for {rname}: {state or '<missing>'}")
        except (AttributeError, TypeError, ValueError, OverflowError):
            return reject_results("invalid Unity test summary or duration")

        if recorded != {"passed": passed, "failed": failed, "skipped": skipped}:
            return reject_results("Unity test result states disagree with the summary counts")
        if failed > 0:
            return LegOutcome(name, "fail", blocking=blocking,
                              detail=f"{failed}/{total} {mode} tests failed", exit_code=1,
                              junit_suite=suite)
        if status == "failed":
            return reject_results(redact(str(_dig(terminal, "error") or "test job failed")))
        # TestRunResult.Create uses Unknown when only per-test callbacks survived.
        suite_state = str(summary.get("resultState", "Unknown"))
        # Unity 2021.3 can propagate an ignored child's label to a successful
        # mixed suite. Both counts must already agree with the complete rows.
        mixed_ignored = suite_state.lower() == "skipped:ignored" and passed > 0 and skipped > 0
        state = suite_state.lower().split(":", 1)[0].split("(", 1)[0]
        if not mixed_ignored and state not in ("passed", "unknown"):
            return reject_results(f"Unity test suite did not pass: {suite_state}", suite_failure=True)
        if passed == 0:
            return reject_results("Unity did not execute any passing tests", suite_failure=True)
        return LegOutcome(name, "pass", blocking=blocking,
                          detail=f"{passed}/{total} {mode} tests passed", exit_code=0,
                          junit_suite=suite)

    # Initialization/runtime failures may have no result: surface error + capped failures.
    error = _dig(terminal, "error") or "test job returned no result"
    failures = _dig(terminal, "failures_so_far") or []
    detail = redact(str(error))
    fail_text = detail
    if isinstance(failures, list) and failures:
        for fr in failures:
            if isinstance(fr, dict):
                fail_text += "\n  - " + str(fr.get("full_name") or "") + ": " + str(fr.get("message") or "")
    suite.cases.append(JUnitCase(name=f"{mode}.job", failure=fail_text))
    outcome = LegOutcome(name, "error", True, detail, 2, suite)
    if status == "failed" and "failed to initialize" in detail.lower():
        outcome.retry_reason = "initialization"
    return outcome


def run_utf_leg(mode: str, instance_id: str, blocking: bool, deadline: float,
                max_retries: int, retry_ms: int, init_timeout_ms: int | None = None) -> LegOutcome:
    """Drive one EditMode/PlayMode leg over the raw run_tests/get_test_job wire."""
    _ensure_src_on_path()
    from transport.legacy.unity_connection import send_command_with_retry as send

    name = "editmode" if mode == "EditMode" else "playmode"
    job_id, start = _start_utf(send, mode, instance_id, init_timeout_ms, max_retries, retry_ms)
    if job_id is None:
        return _failed_leg(name, "start", redact(_message(start) or "run_tests start failed"), 2)
    terminal = _poll_utf(send, job_id, instance_id, deadline, max_retries, retry_ms)
    return _outcome_from_terminal(name, mode, terminal, blocking)


def _ensure_clean_editmode(send, instance_id: str, max_retries: int, retry_ms: int,
                           deadline: float) -> bool:
    """Require an idle test runner in EditMode before starting PlayMode."""
    end = min(time.time() + 30, deadline)
    while time.time() < end:
        try:
            resp = send("get_editor_state", {}, instance_id=instance_id,
                        max_retries=max_retries, retry_ms=retry_ms, retry_on_reload=True)
        except Exception:
            # Editor busy/unresponsive; best-effort wait, treat as still settling.
            time.sleep(2)
            continue
        tests = _dig(resp, "tests")
        play = _dig(resp, "play_mode")
        if (_ok(resp) and isinstance(tests, dict) and tests.get("is_running") is False
                and isinstance(play, dict) and play.get("is_playing") is False
                and play.get("is_changing") is False):
            return True
        time.sleep(2)
    return False


def run_playmode_with_retry(instance_id: str, deadline: float, max_retries: int, retry_ms: int,
                            init_timeout_ms: int, strict: bool,
                            relaunch: Callable[[], str] | None = None,
                            before_retry: Callable[[], None] | None = None) -> LegOutcome:
    """PlayMode state machine: start, poll, classify-can-rerun, retry ONCE.

    Test failures are non-blocking by default. Infrastructure failures always block.
    On a "can rerun" failure (error contains 'failed to initialize') or a wedge,
    re-establish clean EditMode and repeat once. A wedge may relaunch the editor
    (honoring the socket-release delay) before the single retry.
    """
    _ensure_src_on_path()
    from transport.legacy.unity_connection import send_command_with_retry as send

    blocking = bool(strict)

    def attempt(inst: str, until: float) -> LegOutcome:
        if not _ensure_clean_editmode(send, inst, max_retries, retry_ms, until):
            return _failed_leg("playmode", "ready", "could not confirm idle EditMode before PlayMode", 2)
        return run_utf_leg("PlayMode", inst, blocking, until, max_retries, retry_ms, init_timeout_ms)

    # A wedged first poll must leave time to restart the owned editor and retry.
    now = time.time()
    first_deadline = now + (deadline - now) / 2 if relaunch is not None else deadline
    first = attempt(instance_id, first_deadline)
    if first.retry_reason is None or time.time() >= deadline:
        return first

    if before_retry is not None:
        before_retry()

    # A wedge may need the editor relaunched (respecting the socket-release delay).
    inst = instance_id
    if first.retry_reason == "wedge" and relaunch is not None:
        inst = relaunch()

    second = attempt(inst, deadline)
    second.detail = f"retry-once: {second.detail}"
    return second


def _write_aggregate(reports_dir: Path, outcomes: list[LegOutcome],
                     cancelled: threading.Event | None = None, pending: Path | None = None) -> None:
    suites = [o.junit_suite for o in outcomes if o.junit_suite is not None]
    if not suites:
        return
    reports_dir.mkdir(parents=True, exist_ok=True)
    # A timeout may interrupt a normal checkpoint. Never expose a partial XML file.
    target = reports_dir / "junit-all.xml"
    temporary = pending or reports_dir / f".junit-all-{uuid.uuid4().hex}.tmp"
    try:
        merge_junit(suites).write(str(temporary), encoding="utf-8", xml_declaration=True)
        if cancelled is None or not cancelled.is_set():
            try:
                temporary.replace(target)
            except FileNotFoundError:
                # The watchdog can revoke this source between the check and rename.
                if cancelled is None or not cancelled.is_set():
                    raise
    finally:
        temporary.unlink(missing_ok=True)


def write_reports(junit_path: Path, reports_dir: Path, outcomes: list[LegOutcome],
                  cancelled: threading.Event | None = None, pending: Path | None = None) -> None:
    """Write merged + per-leg JUnit files: smoke -> --junit, others alongside."""
    reports_dir.mkdir(parents=True, exist_ok=True)
    per_leg_file = {
        "smoke": junit_path,
        "editmode": reports_dir / "junit-editmode.xml",
        "playmode": reports_dir / "junit-playmode.xml",
    }
    for o in outcomes:
        if o.junit_suite is None:
            continue
        target = per_leg_file.get(o.name, reports_dir / f"junit-{o.name}.xml")
        target.parent.mkdir(parents=True, exist_ok=True)
        merge_junit([o.junit_suite]).write(str(target), encoding="utf-8", xml_declaration=True)
    _write_aggregate(reports_dir, outcomes, cancelled, pending)


def _print_summary(outcomes: list[LegOutcome], exit_code: int) -> None:
    print("== local harness summary ==")
    for o in outcomes:
        tag = {"pass": "PASS", "fail": "FAIL", "skip": "SKIP", "error": "ERROR"}.get(o.status, o.status.upper())
        block = "blocking" if o.blocking else "non-blocking"
        print(f"  [{tag}] {o.name} ({block}) -- {o.detail}")
    print(f"== exit {exit_code} ==")


def main(argv: list[str] | None = None) -> int:
    args = build_arg_parser().parse_args(argv)

    requested_legs = [p.strip().lower() for p in (args.legs or "").split(",") if p.strip()]
    invalid_legs = [leg for leg in requested_legs if leg not in ALLOWED_LEGS]
    if invalid_legs:
        print(f"::error:: --legs included invalid value(s): {', '.join(invalid_legs)} "
              f"(allowed: {', '.join(ALLOWED_LEGS)})")
        return 2
    legs = parse_legs(args.legs)
    if not legs:
        print(f"::error:: --legs did not include any valid values (allowed: {', '.join(ALLOWED_LEGS)})")
        return 2
    if args.ci:
        args.no_warmup = True
        if not os.environ.get("UNITY_IMAGE"):
            print("::error:: --ci requires the UNITY_IMAGE environment variable "
                  "(the unityci/editor image to run the headless Editor in)")
            return 2

    # Resolve project path (repo-relative or absolute).
    project_path = Path(args.project_path)
    if not project_path.is_absolute():
        project_path = (REPO_ROOT / project_path).resolve()

    # Reports / JUnit geometry.
    junit_path = Path(args.junit)
    if not junit_path.is_absolute():
        junit_path = (REPO_ROOT / junit_path).resolve()
    reports_dir = Path(args.reports).resolve() if args.reports else junit_path.parent

    # Status-dir + isolation. Default local: fresh tmp dir; --ci / --status-dir override.
    owns_status_dir = False
    if args.status_dir:
        sd = Path(args.status_dir)
        status_dir = sd if sd.is_absolute() else (REPO_ROOT / sd).resolve()
        status_dir.mkdir(parents=True, exist_ok=True)
    elif args.ci:
        status_dir = (REPO_ROOT / ".unity-mcp").resolve()
        status_dir.mkdir(parents=True, exist_ok=True)
    elif args.reuse:
        status_dir = Path.home() / ".unity-mcp"
    else:
        status_dir = Path(tempfile.mkdtemp(prefix="unity-mcp-harness-"))
        owns_status_dir = True

    launcher = make_launcher(args)
    boot_start = time.time()
    deadline = boot_start + args.overall_timeout

    handle: Handle | None = None
    owns_editor = not (args.reuse or args.keep_alive)
    outcomes: list[LegOutcome] = []
    scratch_scenes: list[Path] = []

    def capture_diagnostics(stage: str) -> None:
        if handle is not None:
            preserve_editor_diagnostics(launcher, handle, reports_dir, stage)

    # The main thread must not hold this lock during file or bridge I/O.
    state_lock = threading.Lock()
    timed_out = threading.Event()
    # Only the main thread writes normal checkpoints, one at a time.
    pending = reports_dir / f".junit-all-{uuid.uuid4().hex}.tmp"
    main_owns_teardown = False
    teardown_done = threading.Event()

    def checkpoint(outcome: LegOutcome) -> list[LegOutcome]:
        if outcome.name == "setup":
            completed = {previous.name for previous in outcomes}
            for leg in legs:
                if leg not in completed:
                    suite = JUnitSuite(leg, [JUnitCase(f"{leg}.skipped", skipped=True)])
                    outcomes.append(LegOutcome(leg, "skip", False, outcome.detail, junit_suite=suite))
        outcomes.append(outcome)
        return list(outcomes)

    def record_outcome(outcome: LegOutcome, *, diagnostics: bool = True) -> None:
        with state_lock:
            snapshot = checkpoint(outcome)
        write_reports(junit_path, reports_dir, snapshot, timed_out, pending)
        if timed_out.is_set():
            raise SystemExit(2)
        if diagnostics and outcome.status in ("fail", "error"):
            capture_diagnostics(outcome.name)

    def setup_failure(stage: str, detail: str, code: int = 2) -> int:
        print(f"::error:: {detail}", flush=True)
        record_outcome(_failed_leg("setup", stage, detail, code), diagnostics=stage not in {"timeout", "teardown"})
        return code

    def stop_owned_editor() -> bool:
        nonlocal handle
        if handle is None or not owns_editor:
            return True
        try:
            if launcher.teardown(handle) is not False:
                handle = None
                return True
        except Exception:
            pass
        print("::warning:: Could not confirm editor shutdown. Preserving scratch scenes and registry.")
        return False

    def do_teardown() -> bool:
        if not stop_owned_editor():
            return False
        # Never remove an existing project asset or an entire directory.
        for scene in scratch_scenes:
            try:
                scene.unlink(missing_ok=True)
                scene.with_suffix(".unity.meta").unlink(missing_ok=True)
            except OSError:
                print(f"::warning:: Could not remove disposable scene {scene}")
        if owns_status_dir and (not args.keep_alive or handle is None):
            shutil.rmtree(status_dir, ignore_errors=True)
        return True

    def _signal_handler(signum, frame):  # pragma: no cover - signal path
        do_teardown()
        raise SystemExit(2)

    for sig in (signal.SIGINT, signal.SIGTERM):
        try:
            signal.signal(sig, _signal_handler)
        except (ValueError, OSError):
            pass

    # Hard wall-clock watchdog: the polled deadlines inside the wait/poll loops do
    # not cover blocking subprocess/socket calls (smoke subprocess, compile probe),
    # so a background daemon enforces --overall-timeout across ALL phases.
    _watchdog_stop = threading.Event()

    def write_timeout_report(snapshot: list[LegOutcome]) -> None:
        # Revoke any approved but unfinished rename before publishing the timeout.
        # A still-open writer (e.g. on Windows) checks timed_out after closing.
        try:
            pending.unlink(missing_ok=True)
        except OSError:
            pass
        # Invalidate the previous pass even if serializing the failure also hangs.
        try:
            (reports_dir / "junit-all.xml").unlink(missing_ok=True)
            _write_aggregate(reports_dir, snapshot)
        except OSError:
            pass  # Teardown and the exit status must not depend on report I/O.

    def final_teardown() -> bool:
        try:
            return do_teardown()
        finally:
            teardown_done.set()

    def _watchdog() -> None:  # pragma: no cover - timing/daemon path
        remaining = deadline - time.time()
        if remaining > 0:
            _watchdog_stop.wait(remaining)
        with state_lock:
            if _watchdog_stop.is_set():
                return
            timed_out.set()
            detail = f"overall watchdog timed out after {args.overall_timeout}s"
            snapshot = checkpoint(_failed_leg("setup", "timeout", detail, 2))

            # The normal writer might be wedged. Attempt only a final aggregate
            # on a separate daemon and bound the wait even if that write stalls.
            reporter = threading.Thread(target=write_timeout_report, args=(snapshot,),
                                        name="harness-timeout-report", daemon=True)
            try:
                reporter.start()
                reporter.join(timeout=0.5)
            finally:
                try:
                    # Never stop the same editor twice or remove an unconfirmed
                    # run's files. Allow the launcher's 10s shutdown grace period.
                    if not main_owns_teardown:
                        threading.Thread(target=final_teardown, name="harness-timeout-teardown",
                                         daemon=True).start()
                    teardown_done.wait(timeout=11)
                finally:
                    os._exit(2)

    threading.Thread(target=_watchdog, name="harness-watchdog", daemon=True).start()

    try:
        # --- Reuse path: attach to a resident bridge via ~/.unity-mcp ---
        if args.reuse:
            ready = _ready_for_project(status_dir, project_path)
            if ready is None:
                return setup_failure("reuse", f"--reuse: no verified ready bridge for {project_path} under {status_dir}")
            os.environ["UNITY_MCP_STATUS_DIR"] = str(status_dir)
            instance_id = ready.instance_id
        else:
            # --- Boot path ---
            try:
                spec = launcher.resolve_editor(project_path)
            except EditorNotFound as e:
                searched = e.searched if e.searched else ["<no candidate paths>"]
                print("::error:: no matching Unity editor found")
                for s in searched:
                    print(f"  searched: {s}")
                want = args.unity_version or resolve_version(project_path) or "<unknown>"
                maj_min = ".".join(str(x) for x in parse_version(want)[:2])
                print(f"  install a matching {maj_min}.x editor or pass --editor (wanted {want})")
                return setup_failure("editor", "no matching Unity editor found", 5)

            os.environ["UNITY_MCP_STATUS_DIR"] = str(status_dir)

            # Phase 1 -- warm-up (skip with --no-warmup / --ci).
            if not args.no_warmup:
                warmup_log = status_dir / "warmup.log"
                rc = launcher.warmup(spec.binary, project_path, warmup_log, args.boot_timeout)
                if rc not in (0,):
                    tail = launcher.tail_log(Handle(log_path=str(warmup_log)), 200)
                    kind = classify_log(tail, license_grace_elapsed=(time.time() - boot_start) >= LICENSE_GRACE_S)
                    if kind == "license_fatal":
                        print(redact(tail))
                        return setup_failure("license", "no Unity license during warm-up", 4)
                    if kind == "compile_fatal":
                        print(redact(tail))
                        return setup_failure("compile", "project does not compile", 3)
                    # Non-zero warm-up without a clear signal: continue to resident boot.

            # Phase 2 -- resident (NO -quit).
            editor_log = status_dir / "editor.log"
            launched_at = time.time()
            handle = launcher.launch(spec.binary, project_path, status_dir, editor_log, args.editor_args)
            ready = wait_for_ready(launcher, handle, status_dir, args.bridge_wait,
                                   launched_at, deadline, project_path)
            instance_id = ready.instance_id

        # Pin the instance so smoke + UTF target our own editor.
        os.environ["UNITY_MCP_DEFAULT_INSTANCE"] = instance_id
        print(f"== bridge ready: instance={instance_id} port={ready.port} ==")
        if args.keep_alive:
            print(f'== reuse this editor with --reuse --status-dir "{status_dir}" ==')

        # Compilation is a setup prerequisite independent of PlayMode strictness.
        if not compile_probe(instance_id, args.max_retries, args.retry_ms):
            return setup_failure("compile", "project does not compile", 3)

        # Creating and deleting smoke objects leaves an untitled scene dirty. UTF
        # cancels its save dialog in batch mode without firing test callbacks.
        wants_utf = "editmode" in legs or "playmode" in legs
        if wants_utf and not prepare_harness_scene(args, instance_id, scratch_scenes):
            return setup_failure("scene", "could not prepare disposable test scene")

        # --- Smoke leg ---
        if "smoke" in legs:
            smoke = run_smoke_leg(instance_id, junit_path, args.max_retries,
                                  args.retry_ms, deadline=deadline)
            record_outcome(smoke)
            if smoke.exit_code == 2 and time.time() >= deadline - SMOKE_REAP_GRACE_S:
                return setup_failure("timeout", "overall budget exhausted during bridge smoke")

        # --- EditMode leg ---
        if "editmode" in legs:
            record_outcome(run_utf_leg("EditMode", instance_id, blocking=True,
                                        deadline=deadline, max_retries=args.max_retries,
                                        retry_ms=args.retry_ms))

        # --- PlayMode leg (assertion failures block only with --strict-playmode) ---
        if "playmode" in legs:
            def _relaunch() -> str:
                nonlocal handle, ready, instance_id
                if not stop_owned_editor():
                    raise SystemExit(setup_failure("teardown", "could not stop editor before retry"))
                time.sleep(SOCKET_RELEASE_MS / 1000.0)
                editor_log = status_dir / "editor.log"
                launched_at = time.time()
                handle = launcher.launch(spec.binary, project_path, status_dir, editor_log, args.editor_args)
                ready = wait_for_ready(launcher, handle, status_dir, args.bridge_wait,
                                       launched_at, deadline, project_path)
                instance_id = ready.instance_id
                os.environ["UNITY_MCP_DEFAULT_INSTANCE"] = instance_id
                if not prepare_harness_scene(args, instance_id, scratch_scenes):
                    raise SystemExit(setup_failure("scene", "could not prepare disposable test scene"))
                return instance_id

            relaunch = _relaunch if owns_editor else None
            record_outcome(run_playmode_with_retry(
                instance_id, deadline, args.max_retries, args.retry_ms,
                args.playmode_init_timeout, bool(args.strict_playmode), relaunch=relaunch,
                before_retry=lambda: capture_diagnostics("playmode-before-retry")))

    except SystemExit as e:
        code = int(e.code) if isinstance(e.code, int) else 2
        if any(o.name == "setup" for o in outcomes):
            return code
        detail = {3: "project does not compile", 4: "no Unity license"}.get(code, "editor bridge unavailable")
        return setup_failure("boot", detail, code)
    finally:
        with state_lock:
            # Decide ownership once. The watchdog can fire as soon as we unlock.
            main_owns_teardown = not timed_out.is_set()
        try:
            stopped = not main_owns_teardown or final_teardown()
            if not stopped and not any(o.name == "setup" for o in outcomes):
                setup_failure("teardown", "could not confirm editor shutdown")
        finally:
            # The final failure report can block just like an ordinary checkpoint.
            with state_lock:
                _watchdog_stop.set()

    if not stopped:
        return 2
    exit_code = aggregate_exit(outcomes)
    _print_summary(outcomes, exit_code)
    return exit_code


if __name__ == "__main__":
    raise SystemExit(main())
